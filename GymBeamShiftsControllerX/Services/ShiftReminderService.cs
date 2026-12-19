using System.Globalization;
using GymBeamShiftsControllerX.Models;
using Microsoft.Data.Sqlite;

namespace GymBeamShiftsControllerX.Services;

/// <summary>
/// Plans two Telegram reminders for every shift in «Moje naplánované zmeny» and sends them when due.
/// Shifts starting before 14:00 get a reminder two days ahead at lunch time (and a follow-up).
/// Shifts starting at or after 14:00 get a reminder on the morning of the previous day (and a follow-up).
/// Reminders are stored in SQLite so that restarts neither duplicate nor lose them.
/// </summary>
public sealed class ShiftReminderService : IDisposable
{
    private const int MaximumDeliveryAttempts = 3;
    private static readonly TimeOnly EveningGroupStart = new(14, 0);
    private static readonly TimeOnly DefaultLunchTime = new(12, 0);
    private static readonly TimeOnly DefaultMorningTime = new(8, 0);

    private readonly object _gate = new();
    private readonly SqliteConnection _connection;
    private readonly Func<string, Task<bool>> _send;
    private readonly TimeOnly _lunchTime;
    private readonly TimeOnly _morningTime;
    private readonly TimeSpan _followUpDelay;
    private readonly HashSet<long> _inFlight = new();
    private bool _disposed;

    public ShiftReminderService(string databasePath, Func<string, Task<bool>> send, ReminderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(settings);

        _send = send;
        _lunchTime = ParseTime(settings.LunchTime, DefaultLunchTime, nameof(settings.LunchTime));
        _morningTime = ParseTime(settings.MorningTime, DefaultMorningTime, nameof(settings.MorningTime));
        _followUpDelay = TimeSpan.FromHours(Math.Max(0, settings.FollowUpHours));

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());
        _connection.Open();

        using var command = _connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS shift_reminders (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                shift_key TEXT NOT NULL,
                slot INTEGER NOT NULL,
                due_utc_ms INTEGER NOT NULL,
                message TEXT NOT NULL,
                status TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0,
                UNIQUE (shift_key, slot)
            )
            """;
        command.ExecuteNonQuery();
    }

    public static string GetShiftKey(ShiftEntry shift) =>
        $"{shift.Date:yyyy-MM-dd}|{shift.TimeFrom}|{shift.TimeTo}|{shift.Location}|{shift.ShiftType}";

    public IReadOnlyList<ReminderPlan> BuildPlan(ShiftEntry shift)
    {
        if (!TimeOnly.TryParseExact(shift.TimeFrom, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out TimeOnly start))
        {
            return Array.Empty<ReminderPlan>();
        }

        bool earlyShift = start < EveningGroupStart;
        DateTime first = earlyShift
            ? shift.Date.Date.AddDays(-2).Add(_lunchTime.ToTimeSpan())
            : shift.Date.Date.AddDays(-1).Add(_morningTime.ToTimeSpan());
        string when = earlyShift ? "Через 2 дні у вас зміна." : "Завтра у вас зміна.";
        string message = BuildMessage(shift, when);

        return new[]
        {
            new ReminderPlan(1, first, message),
            new ReminderPlan(2, first.Add(_followUpDelay), message)
        };
    }

    /// <summary>
    /// Adds reminders for the currently planned shifts and removes pending ones whose shift has disappeared.
    /// Call only after a successful read of the planned list, otherwise a read failure would drop reminders.
    /// </summary>
    public void Sync(IReadOnlyList<ShiftEntry> scheduledShifts, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(scheduledShifts);
        long nowMs = nowUtc.ToUnixTimeMilliseconds();
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            foreach (ShiftEntry shift in scheduledShifts)
            {
                string key = GetShiftKey(shift);
                activeKeys.Add(key);

                foreach (ReminderPlan plan in BuildPlan(shift))
                {
                    long dueMs = ToUnixMilliseconds(plan.LocalDueTime);
                    InsertReminder(key, plan.Slot, dueMs, plan.Message, dueMs <= nowMs ? "skipped" : "pending");
                }
            }

            RemoveCancelledReminders(activeKeys);
        }
    }

    /// <summary>Sends every pending reminder whose time has come. The returned task completes when all deliveries finish.</summary>
    public Task DispatchDueAsync(DateTimeOffset nowUtc)
    {
        List<(long Id, string Message)> due;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            due = ReadDue(nowUtc.ToUnixTimeMilliseconds());
            foreach (var item in due)
            {
                _inFlight.Add(item.Id);
            }
        }

        return Task.WhenAll(due.Select(item => DeliverAsync(item.Id, item.Message)));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _connection.Dispose();
        }
    }

    private async Task DeliverAsync(long id, string message)
    {
        bool sent;
        try
        {
            sent = await _send(message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Log($"Не вдалося надіслати нагадування про зміну ({ex.GetType().Name}).");
            sent = false;
        }

        lock (_gate)
        {
            _inFlight.Remove(id);
            if (_disposed)
            {
                return;
            }

            if (sent)
            {
                UpdateStatus(id, "sent");
            }
            else
            {
                RecordFailedAttempt(id);
            }
        }
    }

    private void InsertReminder(string key, int slot, long dueMs, string message, string status)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO shift_reminders (shift_key, slot, due_utc_ms, message, status)
            VALUES ($key, $slot, $due, $message, $status)
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$slot", slot);
        command.Parameters.AddWithValue("$due", dueMs);
        command.Parameters.AddWithValue("$message", message);
        command.Parameters.AddWithValue("$status", status);
        if (command.ExecuteNonQuery() > 0)
        {
            Logger.Log($"Додано нагадування про зміну {key} (слот {slot}, статус {status}).");
        }
    }

    private void RemoveCancelledReminders(HashSet<string> activeKeys)
    {
        var staleIds = new List<long>();
        using (var select = _connection.CreateCommand())
        {
            select.CommandText = "SELECT id, shift_key FROM shift_reminders WHERE status = 'pending'";
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                if (!activeKeys.Contains(reader.GetString(1)))
                {
                    staleIds.Add(reader.GetInt64(0));
                }
            }
        }

        foreach (long id in staleIds)
        {
            using var delete = _connection.CreateCommand();
            delete.CommandText = "DELETE FROM shift_reminders WHERE id = $id";
            delete.Parameters.AddWithValue("$id", id);
            delete.ExecuteNonQuery();
        }

        if (staleIds.Count > 0)
        {
            Logger.Log($"Скасовано нагадувань для змін, яких більше немає в списку: {staleIds.Count}.");
        }
    }

    private List<(long Id, string Message)> ReadDue(long nowMs)
    {
        var due = new List<(long Id, string Message)>();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT id, message FROM shift_reminders
            WHERE status = 'pending' AND due_utc_ms <= $now
            ORDER BY due_utc_ms, id
            """;
        command.Parameters.AddWithValue("$now", nowMs);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            long id = reader.GetInt64(0);
            if (!_inFlight.Contains(id))
            {
                due.Add((id, reader.GetString(1)));
            }
        }

        return due;
    }

    private void UpdateStatus(long id, string status)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "UPDATE shift_reminders SET status = $status WHERE id = $id";
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private void RecordFailedAttempt(long id)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            UPDATE shift_reminders
            SET attempts = attempts + 1,
                status = CASE WHEN attempts + 1 >= $maximum THEN 'failed' ELSE status END
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$maximum", MaximumDeliveryAttempts);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private static long ToUnixMilliseconds(DateTime localTime)
    {
        DateTime utc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified),
            UserTime.TimeZone);
        return new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();
    }

    private static TimeOnly ParseTime(string? value, TimeOnly fallback, string settingName)
    {
        if (TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out TimeOnly parsed))
        {
            return parsed;
        }

        Logger.Log($"Некоректне значення Reminders.{settingName}: «{value}». Використовується {fallback:HH:mm}.");
        return fallback;
    }

    private static string BuildMessage(ShiftEntry shift, string when) =>
        "🔔 Нагадування про зміну\n\n" +
        $"{when}\n" +
        $"Дата: {shift.Date:dd.MM.yyyy}\n" +
        $"Час: {shift.TimeFrom}-{shift.TimeTo}\n" +
        $"Місце: {shift.Location}\n" +
        $"Тип зміни: {shift.ShiftType}";
}

public sealed record ReminderPlan(int Slot, DateTime LocalDueTime, string Message);
