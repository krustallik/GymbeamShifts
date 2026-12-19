using GymBeamShiftsControllerX.Models;
using GymBeamShiftsControllerX.Services;
using Xunit;

namespace GymBeamShiftsControllerX.Tests;

public sealed class ShiftReminderServiceTests : IDisposable
{
    private readonly string _directory;
    private readonly List<ShiftReminderService> _services = new();
    private readonly List<string> _sent = new();

    public ShiftReminderServiceTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"gymbeam-reminders-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [Theory]
    [InlineData("00:00", 2, 12)]
    [InlineData("05:59", 2, 12)]
    [InlineData("06:00", 2, 12)]
    [InlineData("13:59", 2, 12)]
    [InlineData("14:00", 1, 8)]
    [InlineData("23:59", 1, 8)]
    public void BuildPlan_UsesLunchTwoDaysAheadBeforeTwoPmAndMorningOfPreviousDayAfterwards(
        string timeFrom, int daysBefore, int hour)
    {
        ShiftReminderService service = CreateService(true);
        var shiftDate = new DateTime(2026, 12, 20);

        IReadOnlyList<ReminderPlan> plan = service.BuildPlan(CreateShift(shiftDate, timeFrom, "23:59", "CTP2 Export"));

        DateTime expectedFirst = shiftDate.AddDays(-daysBefore).AddHours(hour);
        Assert.Equal(2, plan.Count);
        Assert.Equal(expectedFirst, plan[0].LocalDueTime);
        Assert.Equal(expectedFirst.AddHours(2), plan[1].LocalDueTime);
    }

    [Fact]
    public void BuildPlan_MessageNamesShiftAndWhenItStarts()
    {
        ShiftReminderService service = CreateService(true);

        IReadOnlyList<ReminderPlan> plan = service.BuildPlan(
            CreateShift(new DateTime(2026, 12, 28), "08:30", "16:30", "B2B - CTP2"));

        Assert.Contains("Через 2 дні у вас зміна.", plan[0].Message);
        Assert.Contains("Дата: 28.12.2026", plan[0].Message);
        Assert.Contains("Час: 08:30-16:30", plan[0].Message);
        Assert.Contains("Тип зміни: B2B - CTP2", plan[0].Message);
        Assert.Equal(plan[0].Message, plan[1].Message);
    }

    [Fact]
    public async Task DispatchDueAsync_SendsBothRemindersOnceAtTheirTimes()
    {
        ShiftReminderService service = CreateService(true);
        ShiftEntry shift = CreateShift(new DateTime(2026, 12, 20), "06:00", "14:00", "CTP2 Export");
        IReadOnlyList<ReminderPlan> plan = service.BuildPlan(shift);
        service.Sync(new[] { shift }, ToUtc(plan[0].LocalDueTime).AddMinutes(-1));

        await service.DispatchDueAsync(ToUtc(plan[0].LocalDueTime).AddMinutes(-1));
        Assert.Empty(_sent);

        await service.DispatchDueAsync(ToUtc(plan[0].LocalDueTime));
        Assert.Single(_sent);

        await service.DispatchDueAsync(ToUtc(plan[1].LocalDueTime));
        Assert.Equal(2, _sent.Count);

        await service.DispatchDueAsync(ToUtc(plan[1].LocalDueTime).AddDays(3));
        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public async Task Sync_SkipsReminderWhoseTimeHasPassedButKeepsTheFollowUp()
    {
        ShiftReminderService service = CreateService(true);
        ShiftEntry shift = CreateShift(new DateTime(2026, 12, 20), "06:00", "14:00", "CTP2 Export");
        IReadOnlyList<ReminderPlan> plan = service.BuildPlan(shift);
        DateTimeOffset discoveredAt = ToUtc(plan[0].LocalDueTime).AddMinutes(30);

        service.Sync(new[] { shift }, discoveredAt);
        await service.DispatchDueAsync(discoveredAt);
        Assert.Empty(_sent);

        await service.DispatchDueAsync(ToUtc(plan[1].LocalDueTime));
        Assert.Single(_sent);
    }

    [Fact]
    public async Task Sync_CalledRepeatedlyDoesNotDuplicateReminders()
    {
        ShiftReminderService service = CreateService(true);
        ShiftEntry shift = CreateShift(new DateTime(2026, 12, 20), "06:00", "14:00", "CTP2 Export");
        IReadOnlyList<ReminderPlan> plan = service.BuildPlan(shift);
        DateTimeOffset earlier = ToUtc(plan[0].LocalDueTime).AddDays(-5);

        service.Sync(new[] { shift }, earlier);
        service.Sync(new[] { shift }, earlier.AddMinutes(1));
        service.Sync(new[] { shift }, earlier.AddMinutes(2));
        await service.DispatchDueAsync(ToUtc(plan[1].LocalDueTime));

        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public async Task Sync_RemovesPendingRemindersOfShiftsThatWereCancelled()
    {
        ShiftReminderService service = CreateService(true);
        ShiftEntry cancelled = CreateShift(new DateTime(2026, 12, 20), "06:00", "14:00", "Cancelled Type");
        ShiftEntry kept = CreateShift(new DateTime(2026, 12, 21), "06:00", "14:00", "Kept Type");
        DateTimeOffset now = ToUtc(new DateTime(2026, 12, 10));

        service.Sync(new[] { cancelled, kept }, now);
        service.Sync(new[] { kept }, now);
        await service.DispatchDueAsync(ToUtc(new DateTime(2026, 12, 31)));

        Assert.Equal(2, _sent.Count);
        Assert.All(_sent, message => Assert.Contains("Тип зміни: Kept Type", message));
    }

    [Fact]
    public async Task DispatchDueAsync_RetriesRejectedReminderAndGivesUpAfterThreeAttempts()
    {
        ShiftReminderService service = CreateService(false);
        ShiftEntry shift = CreateShift(new DateTime(2026, 12, 20), "06:00", "14:00", "CTP2 Export");
        IReadOnlyList<ReminderPlan> plan = service.BuildPlan(shift);
        DateTimeOffset due = ToUtc(plan[0].LocalDueTime).AddMinutes(1);
        service.Sync(new[] { shift }, due.AddDays(-5));

        for (int attempt = 0; attempt < 5; attempt++)
        {
            await service.DispatchDueAsync(due);
        }

        Assert.Equal(3, _sent.Count);
    }

    private ShiftReminderService CreateService(bool deliveryResult)
    {
        var service = new ShiftReminderService(
            Path.Combine(_directory, $"{Guid.NewGuid():N}.sqlite3"),
            message =>
            {
                _sent.Add(message);
                return Task.FromResult(deliveryResult);
            },
            new ReminderSettings());
        _services.Add(service);
        return service;
    }

    private static ShiftEntry CreateShift(DateTime date, string timeFrom, string timeTo, string shiftType) =>
        new()
        {
            Date = date,
            TimeFrom = timeFrom,
            TimeTo = timeTo,
            Location = "CTP2 - whs - letisko",
            ShiftType = shiftType
        };

    private static DateTimeOffset ToUtc(DateTime localTime)
    {
        DateTime utc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified),
            UserTime.TimeZone);
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    public void Dispose()
    {
        foreach (ShiftReminderService service in _services)
        {
            service.Dispose();
        }

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
