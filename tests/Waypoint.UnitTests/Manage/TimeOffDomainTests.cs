using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.TimeOff;

namespace Waypoint.UnitTests.Manage;

public sealed class LeaveCalculatorTests
{
    [Fact]
    public void Working_days_skip_weekends_and_the_countrys_public_holidays()
    {
        // Mon 21 Dec 2026 – Mon 4 Jan 2027 in Germany: 25 Dec (Fri) and 1 Jan (Fri) are holidays, 26 Dec is a Saturday anyway.
        var days = LeaveCalculator.WorkingDays("DE", new DateOnly(2026, 12, 21), new DateOnly(2027, 1, 4));

        Assert.Equal(9, days.Count);
        Assert.DoesNotContain(days, d => d.Date == new DateOnly(2026, 12, 25) || d.Date == new DateOnly(2027, 1, 1));
        Assert.All(days, d => Assert.True(d.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)));
    }

    [Fact]
    public void The_same_dates_count_differently_in_another_country()
    {
        // 3 Oct 2025 (Friday) is German Unity Day; in the UK it is an ordinary working day.
        var friday = new DateOnly(2025, 10, 3);

        Assert.Empty(LeaveCalculator.WorkingDays("DE", friday, friday));
        Assert.Single(LeaveCalculator.WorkingDays("GB", friday, friday));
        Assert.Equal("Tag der Deutschen Einheit", HolidayCalendar.NameOf("DE", friday));
        Assert.Empty(HolidayCalendar.For("ZZ", 2026)); // an unknown country has no holidays rather than an error
    }

    [Theory]
    [InlineData(false, false, 3.0)]
    [InlineData(true, false, 2.5)]
    [InlineData(false, true, 2.5)]
    [InlineData(true, true, 2.0)]
    public void Half_days_take_half_off_the_first_or_last_day(bool startsAtMidday, bool endsAtMidday, double expected)
    {
        // Tue 10 – Thu 12 March 2026.
        var days = LeaveCalculator.WorkingDays("DE", new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 12), startsAtMidday, endsAtMidday);

        Assert.Equal((decimal)expected, days.Sum(d => d.Fraction));
    }

    [Theory]
    [InlineData("2025-06-01", 2026, 28.0)]  // started in an earlier year: the full entitlement
    [InlineData("2026-01-01", 2026, 28.0)]  // started on the first day: the full entitlement
    [InlineData("2026-07-01", 2026, 14.5)]  // 184 of 365 days left → 14.115… → rounded UP to the half day
    [InlineData("2026-12-31", 2026, 0.5)]   // one day left still earns the smallest unit, never zero
    [InlineData("2027-02-01", 2026, 0.0)]   // not employed in that year
    [InlineData("2024-07-01", 2024, 14.5)]  // leap year: 184 of 366 → 14.07… → 14.5
    public void Entitlement_is_prorated_from_the_start_date_and_rounded_up_to_a_half_day(string start, int year, double expected)
    {
        Assert.Equal((decimal)expected, LeaveCalculator.ProratedEntitlement(28m, DateOnly.Parse(start, System.Globalization.CultureInfo.InvariantCulture), year));
    }

    [Theory]
    [InlineData(12.0, 5.0, 5.0)]
    [InlineData(3.5, 5.0, 3.5)]
    [InlineData(-2.0, 5.0, 0.0)] // an overdrawn balance carries nothing over (and no debt either)
    [InlineData(8.0, 0.0, 0.0)]
    public void Carry_over_is_clamped_between_zero_and_the_cap(double remaining, double cap, double expected)
    {
        Assert.Equal((decimal)expected, LeaveCalculator.CarryOver((decimal)remaining, (decimal)cap));
    }
}

public sealed class LeavePolicyTests
{
    private static readonly Guid Org = Guid.NewGuid();

    [Fact]
    public void A_policy_can_be_more_generous_than_the_statutory_minimum_but_never_less()
    {
        var floor = CountryCatalog.Get("DE").StatutoryAnnualLeaveDays;

        var generous = LeavePolicy.Create(Org, "de", LeaveType.Annual, floor + 8, 5m);
        var error = Assert.Throws<DomainException>(() => LeavePolicy.Create(Org, "DE", LeaveType.Annual, floor - 0.5m, 0m));

        Assert.Equal(("DE", 28m), (generous.CountryCode, generous.AnnualDays));
        Assert.Equal("below_statutory_minimum", error.Code);
        Assert.Throws<DomainException>(() => generous.Change(floor - 1, 0m)); // the floor also guards later edits
    }

    [Fact]
    public void Defaults_follow_the_country_and_fall_back_to_a_market_norm_where_the_law_grants_nothing()
    {
        Assert.Equal(25m, LeaveDefaults.For(CountryCatalog.Get("FR"), LeaveType.Annual).AnnualDays);
        Assert.Equal(LeaveDefaults.AnnualWhereNoStatutoryMinimum, LeaveDefaults.For(CountryCatalog.Get("US"), LeaveType.Annual).AnnualDays);
        Assert.True(LeaveDefaults.For(CountryCatalog.Get("US"), LeaveType.Sick).IsDefault);
        // In the US the floor is zero, so a policy of zero paid annual leave is legal (if unkind).
        Assert.Equal(0m, LeavePolicy.Create(Org, "US", LeaveType.Annual, 0m, 0m).AnnualDays);
    }

    [Theory]
    [InlineData(20.25, 0.0)]  // quarter days do not exist
    [InlineData(25.0, 26.0)]  // cannot carry over more than a year's entitlement
    [InlineData(400.0, 0.0)]
    [InlineData(25.0, -1.0)]
    public void Nonsense_values_are_rejected(double days, double cap)
    {
        Assert.Throws<DomainException>(() => LeavePolicy.Create(Org, "GB", LeaveType.Sick, (decimal)days, (decimal)cap));
    }

    [Fact]
    public void Unpaid_leave_has_no_policy_and_unknown_countries_are_refused()
    {
        Assert.Equal("no_policy_for_unpaid", Assert.Throws<DomainException>(() => LeavePolicy.Create(Org, "DE", LeaveType.Unpaid, 10m, 0m)).Code);
        Assert.Equal("unsupported_country", Assert.Throws<DomainException>(() => LeavePolicy.Create(Org, "ZZ", LeaveType.Annual, 10m, 0m)).Code);
    }
}

public sealed class LeaveRequestTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid Worker = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 3, 2); // a Monday
    private static readonly DateTimeOffset Now = new(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);

    private static LeaveRequest Submit(DateOnly start, DateOnly end, LeaveType type = LeaveType.Annual, bool startsAtMidday = false, bool endsAtMidday = false, string country = "DE") =>
        LeaveRequest.Submit(Org, Worker, type, start, end, startsAtMidday, endsAtMidday, LeaveCalculator.WorkingDays(country, start, end, startsAtMidday, endsAtMidday), "note", Today, Now);

    [Fact]
    public void Submitting_counts_working_days_and_raises_an_event()
    {
        var request = Submit(new DateOnly(2026, 3, 12), new DateOnly(2026, 3, 17), endsAtMidday: true); // Thu–Tue across a weekend

        Assert.Equal((LeaveRequestStatus.Pending, 3.5m, 2026), (request.Status, request.Days, request.LeaveYear));
        var submitted = Assert.IsType<LeaveRequestSubmitted>(Assert.Single(request.DomainEvents));
        Assert.Equal(("leave_request.submitted", 3.5m), (submitted.EventType, submitted.Days));
    }

    [Theory]
    [InlineData("2026-03-14", "2026-03-15", "no_working_days")]      // a weekend
    [InlineData("2026-03-14", "2026-03-17", "non_working_boundary")] // starts on a Saturday
    [InlineData("2026-03-13", "2026-03-15", "non_working_boundary")] // ends on a Sunday
    [InlineData("2026-03-12", "2026-03-10", "invalid_dates")]
    [InlineData("2026-12-28", "2027-01-05", "spans_leave_years")]
    [InlineData("2026-02-27", "2026-02-27", "in_the_past")]
    public void Impossible_requests_are_refused_with_a_stable_code(string start, string end, string code)
    {
        var error = Assert.Throws<DomainException>(() => Submit(DateOnly.Parse(start, System.Globalization.CultureInfo.InvariantCulture), DateOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void A_single_day_cannot_be_both_a_morning_and_an_afternoon_half_day()
    {
        var thursday = new DateOnly(2026, 3, 12);

        Assert.Equal(0.5m, Submit(thursday, thursday, startsAtMidday: true).Days);
        Assert.Equal("invalid_half_day", Assert.Throws<DomainException>(() => Submit(thursday, thursday, startsAtMidday: true, endsAtMidday: true)).Code);
    }

    [Fact]
    public void Sick_and_unpaid_leave_can_be_recorded_up_to_thirty_days_back_but_holiday_cannot()
    {
        var threeWeeksAgo = new DateOnly(2026, 2, 9);
        var twoMonthsAgo = new DateOnly(2026, 1, 5);

        Assert.Equal(LeaveRequestStatus.Pending, Submit(threeWeeksAgo, threeWeeksAgo, LeaveType.Sick).Status);
        Assert.Equal(LeaveRequestStatus.Pending, Submit(threeWeeksAgo, threeWeeksAgo, LeaveType.Unpaid).Status);
        Assert.Equal("in_the_past", Assert.Throws<DomainException>(() => Submit(twoMonthsAgo, twoMonthsAgo, LeaveType.Sick)).Code);
        Assert.Equal("in_the_past", Assert.Throws<DomainException>(() => Submit(threeWeeksAgo, threeWeeksAgo, LeaveType.Parental)).Code);
    }

    [Fact]
    public void Only_a_pending_request_can_be_decided_and_a_rejection_needs_a_reason()
    {
        var request = Submit(new DateOnly(2026, 3, 12), new DateOnly(2026, 3, 13));
        Assert.Equal("required", Assert.Throws<DomainException>(() => request.Reject(null, "HR", "  ", Now)).Code);

        request.Approve(Guid.NewGuid(), "Hannah Reyes", Now);

        Assert.Equal((LeaveRequestStatus.Approved, "Hannah Reyes"), (request.Status, request.DecidedByName));
        Assert.Contains(request.DomainEvents, e => e.EventType == "leave_request.approved");
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => request.Approve(null, "Again", Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => request.Reject(null, "HR", "too late", Now)).Code);
    }

    [Fact]
    public void Cancelling_reports_whether_days_must_be_returned_and_is_blocked_once_leave_has_started()
    {
        var pending = Submit(new DateOnly(2026, 3, 12), new DateOnly(2026, 3, 13));
        var approved = Submit(new DateOnly(2026, 3, 12), new DateOnly(2026, 3, 13));
        var started = Submit(new DateOnly(2026, 3, 12), new DateOnly(2026, 3, 13));
        approved.Approve(null, "HR", Now);
        started.Approve(null, "HR", Now);

        Assert.False(pending.Cancel(Today, Now));  // nothing was taken from the ledger
        Assert.True(approved.Cancel(new DateOnly(2026, 3, 11), Now)); // the day before it starts: still allowed, days go back
        Assert.Equal("already_started", Assert.Throws<DomainException>(() => started.Cancel(new DateOnly(2026, 3, 12), Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => pending.Cancel(Today, Now)).Code); // cancelling twice
        Assert.Equal(LeaveRequestStatus.Approved, started.Status);
    }
}

public sealed class LeaveLedgerTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid Worker = Guid.NewGuid();
    private static readonly DateOnly Day = new(2026, 3, 2);

    private static LeaveRequest Request(LeaveType type = LeaveType.Annual)
    {
        var (start, end) = (new DateOnly(2026, 3, 12), new DateOnly(2026, 3, 13));
        return LeaveRequest.Submit(Org, Worker, type, start, end, false, false, LeaveCalculator.WorkingDays("DE", start, end), null, Day, DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public void Entries_are_signed_and_keyed_so_the_same_movement_cannot_be_written_twice()
    {
        var request = Request();

        var grant = LeaveLedgerEntry.Grant(Org, Worker, LeaveType.Annual, 2026, 28m, "2026 entitlement", Day);
        var taken = LeaveLedgerEntry.Taken(request, Day);
        var restored = LeaveLedgerEntry.Restored(request, Day);

        Assert.Equal(28m - 2m + 2m, new[] { grant, taken, restored }.Sum(e => e.Days));
        Assert.Equal((-2m, request.Id, LeaveLedgerKind.Taken), (taken.Days, taken.RequestId!.Value, taken.Kind));
        Assert.Equal(grant.IdempotencyKey, LeaveLedgerEntry.Grant(Org, Worker, LeaveType.Annual, 2026, 1m, "again", Day).IdempotencyKey); // same worker/type/year → same key
        Assert.Equal(taken.IdempotencyKey, LeaveLedgerEntry.Taken(request, Day.AddDays(3)).IdempotencyKey);
        Assert.NotEqual(grant.IdempotencyKey, LeaveLedgerEntry.Grant(Org, Worker, LeaveType.Sick, 2026, 1m, "sick", Day).IdempotencyKey);
        Assert.NotEqual(grant.IdempotencyKey, LeaveLedgerEntry.CarryOver(Org, Worker, LeaveType.Annual, 2026, 3m, Day).IdempotencyKey);
    }

    [Fact]
    public void Adjustments_need_a_reason_and_a_non_zero_half_day_amount_and_are_never_deduplicated()
    {
        var first = LeaveLedgerEntry.Adjustment(Org, Worker, LeaveType.Annual, 2026, -1.5m, "Correction after audit", Day);
        var second = LeaveLedgerEntry.Adjustment(Org, Worker, LeaveType.Annual, 2026, -1.5m, "Correction after audit", Day);

        Assert.NotEqual(first.IdempotencyKey, second.IdempotencyKey); // two identical corrections are two decisions
        Assert.Throws<DomainException>(() => LeaveLedgerEntry.Adjustment(Org, Worker, LeaveType.Annual, 2026, 0m, "nothing", Day));
        Assert.Throws<DomainException>(() => LeaveLedgerEntry.Adjustment(Org, Worker, LeaveType.Annual, 2026, 0.25m, "quarter", Day));
        Assert.Throws<DomainException>(() => LeaveLedgerEntry.Adjustment(Org, Worker, LeaveType.Annual, 2026, 1m, " ", Day));
    }

    [Fact]
    public void Unpaid_leave_never_touches_the_ledger_and_grants_cannot_be_negative()
    {
        Assert.Equal("no_balance", Assert.Throws<DomainException>(() => LeaveLedgerEntry.Taken(Request(LeaveType.Unpaid), Day)).Code);
        Assert.Throws<DomainException>(() => LeaveLedgerEntry.Grant(Org, Worker, LeaveType.Annual, 2026, -1m, "negative", Day));
    }

    [Fact]
    public void A_leave_day_is_included_in_payroll_once_and_a_second_run_is_refused()
    {
        var request = Request(LeaveType.Unpaid);
        var day = LeaveDay.Create(request, new LeaveDayPart(new DateOnly(2026, 3, 12), 0.5m));
        var run = Guid.NewGuid();

        day.MarkIncluded(run, DateTimeOffset.UnixEpoch);
        day.MarkIncluded(run, DateTimeOffset.UnixEpoch.AddHours(1)); // the same run again: fine, and the first timestamp stands

        Assert.Equal((run, DateTimeOffset.UnixEpoch, 0.5m), (day.PayrollRunId!.Value, day.IncludedAt!.Value, day.Fraction));
        Assert.Equal("already_included", Assert.Throws<DomainException>(() => day.MarkIncluded(Guid.NewGuid(), DateTimeOffset.UnixEpoch)).Code);
    }
}
