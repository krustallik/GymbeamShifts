using System.Globalization;
using System.Reflection;
using GymBeamShiftsControllerX.Models;
using GymBeamShiftsControllerX.Services;
using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using Xunit;

namespace GymBeamShiftsControllerX.Tests;

[Collection("Selenium")]
public sealed class ShiftCheckerWorkflowTests : IDisposable
{
    private readonly string _temporaryDirectory;
    private readonly ChromeDriver _driver;
    private readonly StaticPageServer _pages;

    public ShiftCheckerWorkflowTests()
    {
        _temporaryDirectory = Path.Combine(
            Path.GetTempPath(),
            $"gymbeam-shift-checker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_temporaryDirectory);
        _pages = new StaticPageServer(_temporaryDirectory);

        var options = new ChromeOptions();
        options.AddArgument("--headless=new");
        options.AddArgument("--no-sandbox");
        options.AddArgument("--disable-dev-shm-usage");
        options.AddArgument("--disable-gpu");
        options.AddArgument("--window-size=1280,900");

        var service = ChromeDriverService.CreateDefaultService();
        service.HideCommandPromptWindow = true;
        _driver = new ChromeDriver(service, options);
        _botLogOffset = BotLogLength();
    }

    [Theory]
    [InlineData(true, "lunch_yes")]
    [InlineData(false, "lunch_no")]
    public void CheckForShifts_ClicksConfiguredLunchRadioAndConfirms(
        bool takeLunch,
        string expectedRadioId)
    {
        DateTime shiftDate = GetFutureSaturday();
        string rows = CreateShiftRow(shiftDate, "23:00", "Test User");
        NavigateToScenario(CreateScenarioHtml(rows));
        var checker = CreateChecker(takeLunch);

        checker.CheckForShifts();

        Assert.Equal(
            $"#completed-{expectedRadioId}-Test%20User",
            new Uri(_driver.Url).Fragment);
    }

    [Fact]
    public void CheckForShifts_ClicksPreferredTypeFirstForSameDate()
    {
        DateTime shiftDate = GetFutureSaturday();
        string rows =
            CreateShiftRow(shiftDate, "22:00", "Other User") +
            CreateShiftRow(shiftDate, "23:00", "Favorite User");
        NavigateToScenario(CreateScenarioHtml(rows));
        var checker = CreateChecker(
            takeLunch: false,
            preferredTypes: new List<string> { "Favorite User" });

        checker.CheckForShifts();

        Assert.Equal(
            "#completed-lunch_no-Favorite%20User",
            new Uri(_driver.Url).Fragment);
    }

    [Fact]
    public void CheckForShifts_SkipsNewWorkersShiftAndRegistersNextEligibleShift()
    {
        DateTime shiftDate = GetFutureSaturday();
        string rows =
            CreateShiftRow(shiftDate, "22:00", "Noví brigádnici - ranná") +
            CreateShiftRow(shiftDate, "23:00", "Eligible User");
        NavigateToScenario(CreateScenarioHtml(rows));
        var checker = CreateChecker(takeLunch: false);

        checker.CheckForShifts();

        Assert.Equal(
            "#completed-lunch_no-Eligible%20User",
            new Uri(_driver.Url).Fragment);
    }

    [Fact]
    public void CheckForShifts_RemembersSkippedNewWorkersShiftAcrossScans()
    {
        DateTime shiftDate = GetFutureSaturday();
        string rows = CreateShiftRow(
            shiftDate,
            "22:00",
            "Noví brigádnici - ranná",
            "20777755");
        NavigateToScenario(CreateScenarioHtml(rows));
        var checker = CreateChecker(takeLunch: false);

        checker.CheckForShifts();
        checker.CheckForShifts();

        Assert.Equal(
            "1",
            _driver.ExecuteScript("return localStorage.getItem('subscribeClicks');"));
    }

    [Fact]
    public void CheckForShifts_SkipsMalformedExcludedAndUnavailableRows()
    {
        DateTime saturday = GetFutureSaturday();
        DateTime plainWeekday = GetFuturePlainWeekday();
        string saturdayText = saturday.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        string rows = $$"""
            <tr><td>too few cells</td></tr>
            <tr><td>not-a-date</td><td>23:00 - 23:30</td><td>Rastislavova</td><td>Bad date</td><td><button class='subscribe_shift'>Join</button></td></tr>
            {{CreateShiftRow(saturday, "21:45", "Skipped time")}}
            {{CreateShiftRow(saturday, "22:00", "Excluded date")}}
            {{CreateShiftRow(plainWeekday, "23:00", "Plain weekday")}}
            <tr><td>{{saturdayText}}</td><td>23:00 - 23:30</td><td>Rastislavova</td><td>No button</td><td></td></tr>
            """;
        NavigateToScenario(CreateScenarioHtml(rows));
        var checker = CreateChecker(
            takeLunch: false,
            startTimesToSkip: new List<string> { "21:45" },
            excludedDates: new List<string> { saturday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            includedWeekdays: new List<string>());

        checker.CheckForShifts();

        Assert.Equal(string.Empty, new Uri(_driver.Url).Fragment);
    }

    [Fact]
    public void CheckForShifts_UsesHolidayRulesForWeekdayShift()
    {
        DateTime weekday = GetFuturePlainWeekday();
        string rows = CreateShiftRow(weekday, "23:00", "Holiday User");
        NavigateToScenario(CreateScenarioHtml(rows));
        var checker = CreateChecker(
            takeLunch: true,
            holidays: new List<string> { weekday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            includedWeekdays: new List<string>());

        checker.CheckForShifts();

        Assert.Equal(
            "#completed-lunch_yes-Holiday%20User",
            new Uri(_driver.Url).Fragment);
    }

    [Fact]
    public void CheckForShifts_SkipsFirstIrrelevantShiftAndRegistersNextEligibleShift()
    {
        DateTime firstSaturday = GetFutureSaturday();
        DateTime secondSaturday = firstSaturday.AddDays(7);
        string rows =
            CreateShiftRow(firstSaturday, "21:45", "Skipped User") +
            CreateShiftRow(secondSaturday, "23:00", "Eligible User");
        NavigateToScenario(CreateScenarioHtml(rows));
        var checker = CreateChecker(
            takeLunch: false,
            excludedDates: new List<string>
            {
                firstSaturday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            });

        checker.CheckForShifts();

        Assert.Equal(
            "#completed-lunch_no-Eligible%20User",
            new Uri(_driver.Url).Fragment);
    }

    [Fact]
    public void CheckForShifts_ProcessesSequentialShiftsWithoutRecursiveCall()
    {
        DateTime firstSaturday = GetFutureSaturday();
        DateTime secondSaturday = firstSaturday.AddDays(7);
        NavigateToScenario(CreateSequentialScenarioHtml(firstSaturday, secondSaturday));
        var checker = CreateChecker(takeLunch: true);

        checker.CheckForShifts();

        Assert.Equal(
            "#completed-lunch_yes-Second%20User",
            new Uri(_driver.Url).Fragment);
        Assert.Equal(
            "true",
            _driver.ExecuteScript("return localStorage.getItem('refreshedAfterFirstConfirmation');"));
        Assert.Equal(
            "100",
            _driver.ExecuteScript("return document.querySelector(\"select[name='invitations_table_length']\").value;"));
    }

    [Fact]
    public void CheckForShifts_CollectsFirstFivePagesAndUsesCombinedPriorities()
    {
        DateTime shiftDate = GetFutureSaturday();
        var pages = new List<string>
        {
            CreateShiftRow(shiftDate, "22:00", "Page 1 User"),
            CreateShiftRow(shiftDate, "22:10", "Page 2 User"),
            CreateShiftRow(shiftDate, "22:20", "Page 3 User"),
            CreateShiftRow(shiftDate, "22:30", "Page 4 User"),
            CreateShiftRow(shiftDate, "23:00", "Page 5 Favorite"),
            CreateShiftRow(shiftDate, "23:10", "Page 6 Ignored")
        };
        NavigateToScenario(CreatePaginatedScenarioHtml(pages));
        var checker = CreateChecker(
            takeLunch: false,
            preferredTypes: new List<string> { "Page 5 Favorite", "Page 6 Ignored" });

        checker.CheckForShifts();

        Assert.Equal(
            "#completed-lunch_no-Page%205%20Favorite",
            new Uri(_driver.Url).Fragment);
        Assert.Equal(
            "5",
            _driver.ExecuteScript("return localStorage.getItem('maxVisitedPage');"));
    }

    [Fact]
    public void CheckForShifts_StopsAtLastAvailablePaginationPage()
    {
        DateTime shiftDate = GetFutureSaturday();
        var pages = new List<string>
        {
            CreateShiftRow(shiftDate, "22:00", "Page 1 User"),
            CreateShiftRow(shiftDate, "23:00", "Page 2 Favorite")
        };
        NavigateToScenario(CreatePaginatedScenarioHtml(pages));
        var checker = CreateChecker(
            takeLunch: true,
            preferredTypes: new List<string> { "Page 2 Favorite" });

        checker.CheckForShifts();

        Assert.Equal(
            "#completed-lunch_yes-Page%202%20Favorite",
            new Uri(_driver.Url).Fragment);
        Assert.Equal(
            "2",
            _driver.ExecuteScript("return localStorage.getItem('maxVisitedPage');"));
    }

    [Fact]
    public void CheckForShifts_NotifiesOncePerIterationWhenTargetShiftHasNoButton()
    {
        DateTime shiftDate = GetFutureSaturday();
        string dateText = shiftDate.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        string rows =
            $"<tr><td>{dateText}</td><td>08:00 - 16:00</td><td>Rastislavova</td><td>Target User</td><td></td></tr>" +
            $"<tr><td>{dateText}</td><td>09:30 - 17:30</td><td>Rastislavova</td><td>Second Target</td><td></td></tr>";
        string scenario = CreateScenarioHtml(rows);
        var messages = new List<string>();
        NavigateToScenario(scenario);
        var checker = CreateChecker(
            takeLunch: false,
            targetShiftDateTimes: new List<string>
            {
                $"{shiftDate:yyyy-MM-dd}T08:00",
                $"{shiftDate:yyyy-MM-dd}T09:30"
            },
            sendTelegramMessage: messages.Add);

        checker.CheckForShifts();
        NavigateToScenario(scenario);
        checker.CheckForShifts();

        Assert.Equal(4, messages.Count);
        Assert.All(messages, message =>
        {
            Assert.Contains("Знайдено вибрану зміну", message);
            Assert.Contains($"Дата: {shiftDate:dd.MM.yyyy}", message);
            Assert.Contains("немає кнопки «Prihlásiť»", message);
        });
        Assert.Equal(2, messages.Count(message => message.Contains("Час: 08:00-16:00")));
        Assert.Equal(2, messages.Count(message => message.Contains("Час: 09:30-17:30")));
    }

    [Fact]
    public void CheckForShifts_DoesNotSendUnavailableMessageWhenTargetShiftHasButton()
    {
        DateTime shiftDate = GetFutureSaturday();
        string rows = CreateShiftRow(shiftDate, "08:00", "Target User");
        var messages = new List<string>();
        NavigateToScenario(CreateScenarioHtml(rows));
        var checker = CreateChecker(
            takeLunch: false,
            targetShiftDateTimes: new List<string> { $"{shiftDate:yyyy-MM-dd}T08:00" },
            sendTelegramMessage: messages.Add);

        checker.CheckForShifts();

        Assert.Empty(messages);
    }

    [Fact]
    public void CheckForShifts_DoesNotNotifyWhenTargetDateTimeDoesNotMatch()
    {
        DateTime shiftDate = GetFutureSaturday();
        string dateText = shiftDate.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        string rows = $"<tr><td>{dateText}</td><td>08:00 - 16:00</td><td>Rastislavova</td><td>Other shift</td><td></td></tr>";
        var messages = new List<string>();
        NavigateToScenario(CreateScenarioHtml(rows));
        var checker = CreateChecker(
            takeLunch: false,
            targetShiftDateTimes: new List<string> { $"{shiftDate:yyyy-MM-dd}T09:00" },
            sendTelegramMessage: messages.Add);

        checker.CheckForShifts();

        Assert.Empty(messages);
    }

    [Fact]
    public void CheckForShifts_ClosesCookieOverlayBeforeClickingTheTable()
    {
        string rows = CreateShiftRow(GetFutureSaturday(), "23:00", "Cookie Overlay User");
        string scenario = CreateScenarioHtml(rows).Replace(
            "<button id='cookies-consent-essential' onclick='this.remove()'>Accept cookies</button>",
            """
            <script>
              if (!localStorage.getItem('cookieAccepted')) {
                const overlay = document.createElement('div');
                overlay.id = 'cookie-overlay';
                overlay.style.cssText = 'position:fixed;inset:0;z-index:9999;background:white';
                document.body.append(overlay);
                setTimeout(() => {
                  overlay.innerHTML = '<button id="cookies-consent-essential">Accept cookies</button>';
                  overlay.firstChild.onclick = () => {
                    localStorage.setItem('cookieAccepted', 'true');
                    overlay.remove();
                  };
                }, 6500);
              }
            </script>
            """);
        NavigateToScenario(scenario);

        CreateChecker(takeLunch: false).CheckForShifts();

        int overlays = _driver.FindElements(By.Id("cookie-overlay")).Count;
        if (overlays != 0)
        {
            Assert.Fail($"cookie-overlay count = {overlays}{BotDiagnostics()}");
        }
        Assert.Equal("#completed-lunch_no-Cookie%20Overlay%20User", new Uri(_driver.Url).Fragment);
    }

    [Fact]
    public async Task CheckForShifts_SendsUkrainianSuccessfulShiftMessage()
    {
        DateTime shiftDate = GetFutureSaturday();
        string rows = CreateShiftRow(shiftDate, "23:00", "Successful User");
        var messageReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        NavigateToScenario(CreateScenarioHtml(rows));
        var checker = CreateChecker(
            takeLunch: false,
            importantShiftNotificationCount: 1,
            sendTelegramMessage: message => messageReceived.TrySetResult(message));

        checker.CheckForShifts();

        string message = await messageReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Зміну знайдено та успішно обрано", message);
        Assert.Contains($"Дата: {shiftDate:dd.MM.yyyy}", message);
        Assert.Contains("Час: 23:00-23:30", message);
        Assert.Contains("Тип зміни: Successful User", message);
        Assert.DoesNotContain("Shift found:", message);
    }

    [Fact]
    public void ParseCurrentPage_ReadsAllNewColumnsAndEveryProvidedTimeRange()
    {
        DateTime date = GetFutureSaturday();
        string[] ranges = { "06:00 - 14:00", "06:00 - 14:01", "06:00 - 14:15", "08:00 - 16:00",
            "10:00 - 18:00", "14:00 - 22:00", "14:01 - 22:00", "14:02 - 22:00", "16:00 - 22:00", "22:00 - 06:00" };
        string rows = string.Join("", ranges.Select((range, index) =>
        {
            var parts = range.Split(" - ");
            return CreateShiftRow(date, parts[0], "CTP2 Export", $"range-{index}", "CTP2 - whs - letisko", parts[1]);
        }));
        rows += $"<tr><td>{date:dd.MM.yyyy}</td><td>25:00 - 06:00</td><td>Rastislavova</td><td>Invalid</td><td></td></tr>";
        NavigateToScenario(CreateScenarioHtml(rows));
        var parsed = (List<ShiftEntry>)ReflectionTestHelper.GetStaticMethod(typeof(ShiftChecker), "ParseCurrentPage")
            .Invoke(null, new object[] { _driver, 3 })!;
        Assert.Equal(ranges.Length, parsed.Count);
        for (int index = 0; index < ranges.Length; index++)
        {
            var parts = ranges[index].Split(" - ");
            Assert.Equal(parts[0], parsed[index].TimeFrom);
            Assert.Equal(parts[1], parsed[index].TimeTo);
            Assert.Equal("CTP2 - whs - letisko", parsed[index].Location);
            Assert.Equal("CTP2 Export", parsed[index].ShiftType);
            Assert.Equal($"range-{index}", parsed[index].ShiftIdentifier);
            Assert.Equal(3, parsed[index].PageNumber);
        }
    }

    [Fact]
    public void CheckForShifts_ExclusionsOverrideBothPreferences()
    {
        DateTime date = GetFutureSaturday();
        string rows = CreateShiftRow(date, "14:00", "CTP2 Export", "blocked-type")
            + CreateShiftRow(date, "14:01", "RAS Výroba", "blocked-place", "CTP2 - whs - letisko")
            + CreateShiftRow(date, "14:02", "RAS Výroba", "allowed");
        NavigateToScenario(CreateScenarioHtml(rows));
        CreateChecker(false,
            preferredTypes: new() { "CTP2 Export", "RAS Výroba" },
            preferredLocations: new() { "CTP2 - whs - letisko", "Rastislavova" },
            excludedTypes: new() { " ctp2  EXPORT " },
            excludedLocations: new() { "CTP2 - whs - letisko" }).CheckForShifts();
        Assert.Equal("allowed", _driver.ExecuteScript("return localStorage.getItem('selectedShift')"));
    }

    [Fact]
    public void CheckForShifts_LocationBreaksTiesWithinSameType()
    {
        DateTime date = GetFutureSaturday();
        string rows = CreateShiftRow(date, "14:00", "CTP2 Export", "other-place", "CTP2 - whs - letisko")
            + CreateShiftRow(date, "14:01", "CTP2 Export", "preferred-place");
        NavigateToScenario(CreateScenarioHtml(rows));
        CreateChecker(false, preferredTypes: new() { "CTP2 Export" },
            preferredLocations: new() { "Rastislavova" }).CheckForShifts();
        string? selected = (string?)_driver.ExecuteScript("return localStorage.getItem('selectedShift')");
        if (selected != "preferred-place")
        {
            Assert.Fail($"selectedShift = {selected ?? "null"}{BotDiagnostics()}");
        }
    }

    [Fact]
    public void CheckForShifts_TimeSkipCoversThirtyMinuteWindowOnParsedRange()
    {
        DateTime date = GetFutureSaturday();
        string rows = CreateShiftRow(date, "14:00", "CTP2 Export", "blocked-start", timeTo: "22:00")
            + CreateShiftRow(date, "14:01", "CTP2 Export", "blocked-minute", timeTo: "22:00")
            + CreateShiftRow(date, "14:30", "CTP2 Export", "blocked-boundary", timeTo: "22:00")
            + CreateShiftRow(date, "14:31", "CTP2 Export", "allowed-minute", timeTo: "22:00");
        NavigateToScenario(CreateScenarioHtml(rows));
        CreateChecker(false, startTimesToSkip: new() { "14:00" }, weekendStartTimes: new() { "14:00" })
            .CheckForShifts();
        Assert.Equal("allowed-minute", _driver.ExecuteScript("return localStorage.getItem('selectedShift')"));
    }

    [Fact]
    public void VisiblePortalModal_RejectsMismatchedRecordBeforeConfirmation()
    {
        NavigateToScenario("<div id='modal_subscribe'><input name='record_id' value='other'><p>Visible modal</p></div>");
        var error = Assert.Throws<TargetInvocationException>(() =>
            ReflectionTestHelper.GetStaticMethod(typeof(ShiftChecker), "WaitForPortalModal").Invoke(null,
                new object[] { _driver, new OpenQA.Selenium.Support.UI.WebDriverWait(_driver, TimeSpan.FromSeconds(2)),
                    "modal_subscribe", "expected-record" }));
        Assert.IsType<InvalidOperationException>(error.InnerException);
    }

    [Theory]
    [InlineData(false, false, "allowed-next")]
    [InlineData(true, false, "custom-blocked")]
    [InlineData(false, true, "custom-blocked")]
    public void CheckForShifts_UsesOwnWeekdayTimesExceptOnHoliday(bool emptyOverride, bool holiday, string expected)
    {
        DateTime date = GetFutureSaturday().AddDays(2);
        string rows = CreateShiftRow(date, "14:01", "CTP2 Export", "custom-blocked")
            + CreateShiftRow(date, "22:00", "CTP2 Export", "base-blocked")
            + CreateShiftRow(date, "08:00", "CTP2 Export", "allowed-next");
        NavigateToScenario(CreateScenarioHtml(rows));
        CreateChecker(false, weekdayTimes: new() { ["Monday"] = emptyOverride ? new() : new() { "14:00", "22:00" } },
            startTimesToSkip: new() { "14:00", "22:00" },
            weekendStartTimes: new() { "22:00" }, includedWeekdays: new() { "Monday" },
            holidays: holiday ? new() { date.ToString("yyyy-MM-dd") } : null,
            sendTelegramMessage: _ => { }).CheckForShifts();
        string? selected = (string?)_driver.ExecuteScript("return localStorage.getItem('selectedShift')");
        if (selected != expected)
        {
            Assert.Fail($"selectedShift = {selected ?? "null"}, expected {expected}{BotDiagnostics()}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckForShifts_CustomEmptyTimesCannotBypassSharedDateOrAllowedWeekdays(bool excludeDate)
    {
        DateTime date = GetFutureSaturday().AddDays(2);
        NavigateToScenario(CreateScenarioHtml(CreateShiftRow(date, "14:00", "CTP2 Export", "must-skip")));
        CreateChecker(false, weekdayTimes: new() { ["Monday"] = new() },
            includedWeekdays: excludeDate ? new() { "Monday" } : new() { "Friday" },
            excludedDates: excludeDate ? new() { date.ToString("yyyy-MM-dd") } : null,
            sendTelegramMessage: _ => throw new InvalidOperationException("Must not register")).CheckForShifts();
        Assert.Null(_driver.ExecuteScript("return localStorage.getItem('selectedShift')"));
    }

    [Fact]
    public void CheckForShifts_SendsSuccessMessageOnlyAfterShiftAppearsInPlannedListOnSecondCheck()
    {
        DateTime shiftDate = GetFutureSaturday();
        var messages = new List<string>();
        NavigateToScenario(
            CreateScenarioHtml(CreateShiftRow(shiftDate, "23:00", "Delayed User")),
            bookingVisibleAfterReloads: 2);
        var checker = CreateChecker(
            takeLunch: false,
            importantShiftNotificationCount: 1,
            sendTelegramMessage: messages.Add);

        checker.CheckForShifts();

        Assert.Single(messages);
        Assert.Contains("Тип зміни: Delayed User", messages[0]);
        Assert.Equal("1", _driver.ExecuteScript("return localStorage.getItem('subscribeClicks')")?.ToString());
    }

    [Fact]
    public void CheckForShifts_ReportsNothingWhenShiftIsMissingAfterTwoChecksAndDoesNotRebook()
    {
        DateTime shiftDate = GetFutureSaturday();
        var messages = new List<string>();
        NavigateToScenario(
            CreateScenarioHtml(CreateShiftRow(shiftDate, "23:00", "Lost User")),
            bookingVisibleAfterReloads: 3);
        var checker = CreateChecker(takeLunch: false, sendTelegramMessage: messages.Add);

        checker.CheckForShifts();

        Assert.Empty(messages);
        Assert.Equal("1", _driver.ExecuteScript("return localStorage.getItem('subscribeClicks')")?.ToString());
    }

    [Fact]
    public void ReadScheduledShifts_ParsesPlannedShiftsFromPortalMarkup()
    {
        string fixturePath = Path.Combine(
            TestPathHelper.GetWorkspaceRoot(),
            "GymBeamShiftsControllerX.Tests",
            "Fixtures",
            "scheduled-shifts.html");
        _driver.Navigate().GoToUrl(new Uri(fixturePath).AbsoluteUri);

        var shifts = (List<ShiftEntry>?)ReflectionTestHelper.GetStaticMethod(typeof(ShiftChecker), "ReadScheduledShifts")
            .Invoke(null, new object[] { _driver, new OpenQA.Selenium.Support.UI.WebDriverWait(_driver, TimeSpan.FromSeconds(5)) });

        Assert.NotNull(shifts);
        Assert.Equal(10, shifts!.Count);
        Assert.Equal(new DateTime(2026, 12, 28), shifts[1].Date);
        Assert.Equal("08:30", shifts[1].TimeFrom);
        Assert.Equal("16:30", shifts[1].TimeTo);
        Assert.Contains("B2B", shifts[1].ShiftType);
        Assert.Contains("CTP2", shifts[1].Location);
    }

    private ShiftChecker CreateChecker(
        bool takeLunch,
        Dictionary<string, List<string>>? weekdayTimes = null,
        List<string>? preferredTypes = null,
        List<string>? preferredLocations = null,
        List<string>? excludedTypes = null,
        List<string>? excludedLocations = null,
        List<string>? startTimesToSkip = null,
        List<string>? weekendStartTimes = null,
        List<string>? excludedDates = null,
        List<string>? holidays = null,
        List<string>? includedWeekdays = null,
        List<string>? targetShiftDateTimes = null,
        int importantShiftNotificationCount = 0,
        Action<string>? sendTelegramMessage = null)
    {
        var config = new AppConfig
        {
            Telegram = new TelegramSettings { BotToken = "unused", ChatId = "unused" },
            Timing = new TimingSettings
            {
                ShiftMinHoursAhead = 1,
                WeekendOrHolidayMinHoursAhead = 1,
                ImportantShiftNotificationCount = importantShiftNotificationCount,
                ImportantShiftNotificationDelayMilliseconds = 0,
                TelegramDelayMilliseconds = 0
            },
            ShiftRules = new ShiftRulesSettings
            {
                TakeLunch = takeLunch,
                WeekdayStartTimesToSkip = weekdayTimes ?? new(),
                PreferredShiftTypes = preferredTypes ?? new List<string>(),
                PreferredLocations = preferredLocations ?? new List<string>(),
                ExcludedShiftTypes = excludedTypes ?? new List<string>(),
                ExcludedLocations = excludedLocations ?? new List<string>(),
                StartTimesToSkip = startTimesToSkip ?? new List<string>(),
                StartTimesToSkipOnWeekendsAndHolidays = weekendStartTimes ?? new List<string>(),
                ExcludedDates = excludedDates ?? new List<string>(),
                Holidays = holidays ?? new List<string>(),
                IncludedWeekdays = includedWeekdays ?? new List<string>(),
                TargetShiftDateTimes = targetShiftDateTimes ?? new List<string>()
            }
        };

        var browserSession = new BrowserSession(config);
        var driverField = typeof(BrowserSession).GetField(
            "<Driver>k__BackingField",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BrowserSession.Driver backing field was not found.");
        driverField.SetValue(browserSession, _driver);

        return new ShiftChecker(
            browserSession,
            config,
            new ShiftRulesStore(config.ShiftRules),
            sendTelegramMessage ?? (_ => { }),
            (message, important) =>
            {
                if (!important || importantShiftNotificationCount > 0)
                    sendTelegramMessage?.Invoke(message);
            },
            confirmationRecheckDelay: TimeSpan.Zero);
    }

    private void NavigateToScenario(string html, int bookingVisibleAfterReloads = 1)
    {
        html = html.Replace("</body>", BuildBookingFragment(bookingVisibleAfterReloads) + "</body>");
        string path = Path.Combine(_temporaryDirectory, $"scenario-{Guid.NewGuid():N}.html");
        File.WriteAllText(path, html);
        _driver.Navigate().GoToUrl(_pages.UrlOf(path));
    }

    /// <summary>
    /// Adds the «Moje naplánované zmeny» table. A shift confirmed in the scenario shows up there
    /// after <paramref name="bookingVisibleAfterReloads"/> page loads, which models the portal's delay.
    /// </summary>
    private static string BuildBookingFragment(int bookingVisibleAfterReloads) => $$"""
            <select name='scheduled_shifts_table_length'><option value='10'>10</option><option value='100'>100</option></select>
            <table id='scheduled_shifts_table'>
              <thead><tr><th>Dátum</th><th>Čas</th><th>Miesto</th><th>Typ zmeny</th><th>Obed</th><th></th></tr></thead>
              <tbody id='scheduledRows'><tr><td colspan='6' class='dataTables_empty'>No data available in table</td></tr></tbody>
            </table>
            <script>
              let selectedRowCells = [];
              const bookingVisibleAfterReloads = {{bookingVisibleAfterReloads}};
              document.addEventListener('click', event => {
                const shiftButton = event.target.closest('button.subscribe_shift');
                if (shiftButton) {
                  selectedRowCells = [...shiftButton.closest('tr').cells].slice(0, 4).map(cell => cell.textContent.trim());
                }
                if (event.target.id === 'subscribe_submit') {
                  const booked = JSON.parse(localStorage.getItem('bookedRows') || '[]');
                  const cells = selectedRowCells.map(text => `<td>${text}</td>`).join('');
                  booked.push(`<tr>${cells}<td></td><td></td></tr>`);
                  localStorage.setItem('bookedRows', JSON.stringify(booked));
                  localStorage.setItem('reloadsAfterBooking', '0');
                }
              }, true);
              const bookedRows = JSON.parse(localStorage.getItem('bookedRows') || '[]');
              if (bookedRows.length > 0) {
                const reloads = Number(localStorage.getItem('reloadsAfterBooking') || '0') + 1;
                localStorage.setItem('reloadsAfterBooking', String(reloads));
                if (reloads >= bookingVisibleAfterReloads) {
                  document.getElementById('scheduledRows').innerHTML = bookedRows.join('');
                }
              }
            </script>
            """;

    private static string CreateScenarioHtml(string initialRows)
    {
        return $$"""
            <!doctype html>
            <html>
            <head><meta charset='utf-8'><title>Shift scenario</title></head>
            <body>
              <button id='cookies-consent-essential' onclick='this.remove()'>Accept cookies</button>
              <select name='invitations_table_length'><option value='100'>100</option></select>
              <table id='invitations_table'>
                <thead><tr><th>Dátum</th><th>Čas</th><th>Miesto</th><th>Typ zmeny</th><th></th></tr></thead>
                <tbody id='shiftRows'>{{initialRows}}</tbody>
              </table>
              <div id='modal_subscribe' style='display:none'>
                <button class='btn-close' onclick='closeSubscription()'>Close</button>
                <h4 id='shiftTitle'></h4>
                <label><input id='lunch_yes' name='lunch' type='radio'> Yes</label>
                <label><input id='lunch_no' name='lunch' type='radio'> No</label>
                <button id='subscribe_submit' onclick='completeSubscription()'>Confirm</button>
              </div>
              <script>
                let selectedUser = '';
                function subscribe(user) {
                  const clickCount = Number(localStorage.getItem('subscribeClicks') || '0');
                  localStorage.setItem('subscribeClicks', String(clickCount + 1));
                  selectedUser = user;
                  document.getElementById('shiftTitle').textContent = user;
                  document.getElementById('modal_subscribe').style.display = 'block';
                }
                function closeSubscription() {
                  document.getElementById('modal_subscribe').style.display = 'none';
                }
                function completeSubscription() {
                  const selectedLunch = document.querySelector("input[name='lunch']:checked").id;
                  history.replaceState(null, '', '#completed-' + selectedLunch + '-' + encodeURIComponent(selectedUser));
                  document.getElementById('modal_subscribe').style.display = 'none';
                }
                if (location.hash.startsWith('#completed-')) {
                  document.getElementById('shiftRows').innerHTML = '<tr><td>completed</td></tr>';
                }
              </script>
            </body>
            </html>
            """;
    }

    private static string CreatePaginatedScenarioHtml(IReadOnlyList<string> pageRows)
    {
        string pagesJson = System.Text.Json.JsonSerializer.Serialize(pageRows);
        return $$"""
            <!doctype html>
            <html>
            <head><meta charset='utf-8'><title>Paginated shifts</title></head>
            <body>
              <button id='cookies-consent-essential' onclick='this.remove()'>Accept cookies</button>
              <select name='invitations_table_length' onchange='goToPage(1)'>
                <option value='100'>100</option>
              </select>
              <table id='invitations_table'>
                <thead><tr><th>Dátum</th><th>Čas</th><th>Miesto</th><th>Typ zmeny</th><th></th></tr></thead>
                <tbody id='shiftRows'></tbody>
              </table>
              <div id='invitations_table_paginate' class='dataTables_paginate paging_simple_numbers'>
                <ul id='pagination' class='pagination'></ul>
              </div>
              <div id='modal_subscribe' style='display:none'>
                <button class='btn-close' onclick='closeSubscription()'>Close</button>
                <h4 id='shiftTitle'></h4>
                <label><input id='lunch_yes' name='lunch' type='radio'> Yes</label>
                <label><input id='lunch_no' name='lunch' type='radio'> No</label>
                <button id='subscribe_submit' onclick='completeSubscription()'>Confirm</button>
              </div>
              <script>
                const pages = {{pagesJson}};
                let currentPage = 1;
                let selectedUser = '';

                function pageItem(id, label, targetPage, disabled, active) {
                  const disabledAttributes = disabled ? " aria-disabled='true' tabindex='-1'" : '';
                  return `<li${id ? ` id='${id}'` : ''} class='paginate_button page-item${disabled ? ' disabled' : ''}${active ? ' active' : ''}'>` +
                    `<a href='#' class='page-link'${disabledAttributes} onclick='goToPage(${targetPage}); return false'>${label}</a></li>`;
                }

                function render() {
                  document.getElementById('shiftRows').innerHTML = location.hash.startsWith('#completed-')
                    ? '<tr><td>completed</td></tr>'
                    : pages[currentPage - 1];

                  let pagination = pageItem(
                    'invitations_table_previous',
                    'Predchádzajúca',
                    currentPage - 1,
                    currentPage === 1,
                    false);
                  for (let page = 1; page <= pages.length; page++) {
                    pagination += pageItem('', String(page), page, false, page === currentPage);
                  }
                  pagination += pageItem(
                    'invitations_table_next',
                    'Nasledujúca',
                    currentPage + 1,
                    currentPage === pages.length,
                    false);
                  document.getElementById('pagination').innerHTML = pagination;
                }

                function goToPage(page) {
                  if (page < 1 || page > pages.length) return;
                  currentPage = page;
                  const maxVisited = Number(localStorage.getItem('maxVisitedPage') || '1');
                  localStorage.setItem('maxVisitedPage', String(Math.max(maxVisited, page)));
                  render();
                }

                function subscribe(user) {
                  selectedUser = user;
                  document.getElementById('shiftTitle').textContent = user;
                  document.getElementById('modal_subscribe').style.display = 'block';
                }

                function closeSubscription() {
                  document.getElementById('modal_subscribe').style.display = 'none';
                }

                function completeSubscription() {
                  const lunch = document.querySelector("input[name='lunch']:checked").id;
                  history.replaceState(null, '', '#completed-' + lunch + '-' + encodeURIComponent(selectedUser));
                  document.getElementById('modal_subscribe').style.display = 'none';
                  render();
                }

                render();
              </script>
            </body>
            </html>
            """;
    }

    private static string CreateSequentialScenarioHtml(DateTime firstDate, DateTime secondDate)
    {
        string firstRow = CreateShiftRow(firstDate, "22:00", "First User");
        string secondRow = CreateShiftRow(secondDate, "23:00", "Second User");
        return $$"""
            <!doctype html>
            <html>
            <head><meta charset='utf-8'><title>Sequential shifts</title></head>
            <body>
              <button id='cookies-consent-essential' onclick='this.remove()'>Accept cookies</button>
              <select name='invitations_table_length' onchange='trackPageSizeSelection(this)'>
                <option value='10'>10</option>
                <option value='100'>100</option>
              </select>
              <table id='invitations_table'>
                <thead><tr><th>Dátum</th><th>Čas</th><th>Miesto</th><th>Typ zmeny</th><th></th></tr></thead>
                <tbody id='shiftRows'>{{firstRow}}</tbody>
              </table>
              <div id='modal_subscribe' style='display:none'>
                <input id='lunch_yes' name='lunch' type='radio'>
                <input id='lunch_no' name='lunch' type='radio'>
                <button id='subscribe_submit' onclick='completeSubscription()'>Confirm</button>
              </div>
              <script>
                let selectedUser = '';
                let confirmedInThisDocument = false;
                function trackPageSizeSelection(select) {
                  if (confirmedInThisDocument && select.value === '100') {
                    localStorage.setItem('immediateReselect', 'true');
                  }
                }
                function subscribe(user) {
                  selectedUser = user;
                  document.getElementById('modal_subscribe').style.display = 'block';
                }
                function completeSubscription() {
                  const lunch = document.querySelector("input[name='lunch']:checked").id;
                  const prefix = selectedUser === 'First User' ? '#step-1-' : '#completed-';
                  history.replaceState(null, '', prefix + lunch + '-' + encodeURIComponent(selectedUser));
                  document.querySelector("select[name='invitations_table_length']").value = '10';
                  confirmedInThisDocument = true;
                  document.getElementById('modal_subscribe').style.display = 'none';
                }
                if (location.hash.startsWith('#step-1-')) {
                  localStorage.setItem('refreshedAfterFirstConfirmation', 'true');
                  document.getElementById('shiftRows').innerHTML = `{{secondRow}}`;
                } else if (location.hash.startsWith('#completed-')) {
                  document.getElementById('shiftRows').innerHTML = '<tr><td>completed</td></tr>';
                }
              </script>
            </body>
            </html>
            """;
    }

    private static string CreateShiftRow(
        DateTime date,
        string timeFrom,
        string user,
        string? shiftIdentifier = null,
        string location = "Rastislavova",
        string timeTo = "23:30")
    {
        string dateText = date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        shiftIdentifier ??= $"shift-{date:yyyyMMdd}-{timeFrom.Replace(':', '-')}-{Uri.EscapeDataString(user)}";
        return $$"""
            <tr>
              <td>{{dateText}}</td><td>{{timeFrom}} - {{timeTo}}</td><td>{{location}}</td><td>{{user}}</td>
              <td><button class='subscribe_shift' data-id='{{shiftIdentifier}}' onclick="localStorage.setItem('selectedShift','{{shiftIdentifier}}');subscribe('{{user}}')">Join</button></td>
            </tr>
            """;
    }

    private long _botLogOffset;

    /// <summary>
    /// Page state and the bot log lines written during this test. Shown only in failure messages.
    /// </summary>
    private string BotDiagnostics()
    {
        string pageState;
        try
        {
            pageState = (string)_driver.ExecuteScript(
                "return JSON.stringify({url: location.href, readyState: document.readyState, "
                + "invitationRows: document.querySelectorAll('#invitations_table tbody tr').length, "
                + "rowTexts: [...document.querySelectorAll('#invitations_table tbody tr')].slice(0, 5).map(r => r.innerText.trim()), "
                + "cookieButton: !!document.getElementById('cookies-consent-essential'), "
                + "overlay: !!document.getElementById('cookie-overlay'), "
                + "localStorage: Object.fromEntries(Object.keys(localStorage).map(k => [k, localStorage.getItem(k)]))})")!;
        }
        catch (Exception ex)
        {
            pageState = $"unavailable: {ex.GetType().Name}";
        }

        return $"{Environment.NewLine}page state: {pageState}{Environment.NewLine}bot log since test start:{Environment.NewLine}{ReadBotLogSinceStart()}";
    }

    private static long BotLogLength()
    {
        try
        {
            string path = Logger.GetLogFilePath();
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private string ReadBotLogSinceStart()
    {
        try
        {
            using var stream = new FileStream(
                Logger.GetLogFilePath(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Seek(Math.Min(_botLogOffset, stream.Length), SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            string text = reader.ReadToEnd();
            return text.Length > 6000 ? text[^6000..] : text;
        }
        catch (IOException ex)
        {
            return $"log unavailable: {ex.Message}";
        }
    }

    private static DateTime GetFutureSaturday()
    {
        DateTime candidate = UserTime.Now.Date.AddDays(2);
        while (candidate.DayOfWeek != DayOfWeek.Saturday)
        {
            candidate = candidate.AddDays(1);
        }

        return candidate;
    }

    private static DateTime GetFuturePlainWeekday()
    {
        DateTime candidate = UserTime.Now.Date.AddDays(3);
        while (candidate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            candidate = candidate.AddDays(1);
        }

        return candidate;
    }

    public void Dispose()
    {
        try
        {
            _driver.Quit();
        }
        catch
        {
        }

        _driver.Dispose();
        _pages.Dispose();
        if (Directory.Exists(_temporaryDirectory))
        {
            Directory.Delete(_temporaryDirectory, recursive: true);
        }
    }
}

[CollectionDefinition("Selenium", DisableParallelization = true)]
public sealed class SeleniumCollection
{
}
