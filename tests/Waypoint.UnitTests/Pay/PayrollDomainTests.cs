using System.Reflection;
using Waypoint.Application.Pay;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.UnitTests.Pay;

public sealed class PayPeriodTests
{
    [Theory]
    [InlineData(2026, 10, 22)] // 1 Oct is a Thursday; the 31st a Saturday
    [InlineData(2026, 11, 21)]
    [InlineData(2026, 2, 20)]
    [InlineData(2028, 2, 21)] // leap year: Tuesday 29 Feb exists
    [InlineData(2026, 12, 23)]
    public void Working_days_are_monday_to_friday(int year, int month, int expected) =>
        Assert.Equal(expected, new PayPeriod(year, month).WorkingDays);

    [Fact]
    public void Working_days_between_handles_single_days_weekends_and_reversed_ranges()
    {
        Assert.Equal(1, PayrollCalendar.WorkingDaysBetween(new DateOnly(2026, 10, 9), new DateOnly(2026, 10, 9))); // a Friday
        Assert.Equal(0, PayrollCalendar.WorkingDaysBetween(new DateOnly(2026, 10, 10), new DateOnly(2026, 10, 11))); // a weekend
        Assert.Equal(0, PayrollCalendar.WorkingDaysBetween(new DateOnly(2026, 10, 12), new DateOnly(2026, 10, 9)));
        Assert.Equal(261, PayrollCalendar.WorkingDaysBetween(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)));
    }

    [Fact]
    public void Periods_roll_over_year_boundaries_and_know_their_dates()
    {
        var january = new PayPeriod(2027, 1);

        Assert.Equal(new PayPeriod(2026, 12), january.Previous);
        Assert.Equal(new PayPeriod(2027, 1), new PayPeriod(2026, 12).Next);
        Assert.Equal(1, january.Index - january.Previous.Index);
        Assert.Equal(new DateOnly(2028, 2, 29), new PayPeriod(2028, 2).End);
        Assert.Equal("January 2027", january.Label);
        Assert.Equal("2027-01", january.ToString());
        Assert.Equal(january, PayPeriod.Containing(new DateOnly(2027, 1, 31)));
    }

    [Theory]
    [InlineData(2026, 0)]
    [InlineData(2026, 13)]
    [InlineData(1999, 6)]
    public void Invalid_periods_are_rejected(int year, int month) =>
        Assert.Equal("invalid_period", Assert.Throws<DomainException>(() => new PayPeriod(year, month)).Code);

    [Fact]
    public void Cut_off_and_pay_day_move_back_to_friday_when_they_fall_on_a_weekend()
    {
        Assert.Equal(new DateOnly(2026, 11, 20), PayrollCalendar.CutOffDate(new PayPeriod(2026, 11))); // a Friday
        Assert.Equal(new DateOnly(2026, 12, 18), PayrollCalendar.CutOffDate(new PayPeriod(2026, 12))); // the 20th is a Sunday
        Assert.Equal(new DateOnly(2026, 10, 30), PayrollCalendar.PayDate(new PayPeriod(2026, 10))); // the 31st is a Saturday
        Assert.Equal(new DateOnly(2026, 11, 30), PayrollCalendar.PayDate(new PayPeriod(2026, 11)));
    }
}

public sealed class PayrollRunTests
{
    private static readonly Guid Preparer = Guid.NewGuid();
    private static readonly Guid Approver = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 10, 0, 0, TimeSpan.Zero);

    private static PayrollRun NewRun() => PayrollRun.Create(Guid.NewGuid(), CountryCatalog.Get("DE"), new PayPeriod(2026, 10));

    private static PayrollRun Calculated(int employees = 2)
    {
        var run = NewRun();
        run.RecordCalculation(employees, new Money(10_000m, "EUR"), new Money(6_500m, "EUR"), new Money(2_200m, "EUR"), new Money(12_200m, "EUR"), Now);
        return run;
    }

    private static PayrollRun Pending()
    {
        var run = Calculated();
        run.Submit(Preparer, anyNegativeNetPay: false, Now);
        return run;
    }

    [Fact]
    public void A_new_run_is_a_draft_in_the_country_currency_with_the_period_dates()
    {
        var run = NewRun();

        Assert.Equal(PayrollRunStatus.Draft, run.Status);
        Assert.Equal("EUR", run.Currency);
        Assert.Equal(new DateOnly(2026, 10, 1), run.PeriodStart);
        Assert.Equal(new DateOnly(2026, 10, 31), run.PeriodEnd);
        Assert.Equal(new DateOnly(2026, 10, 30), run.PayDate);
        Assert.True(run.TotalCost.IsZero);
    }

    [Fact]
    public void The_happy_path_is_draft_calculated_pending_approved_paid_and_raises_an_event_at_each_decision()
    {
        var run = Calculated();
        Assert.Equal(PayrollRunStatus.Calculated, run.Status);

        run.Submit(Preparer, false, Now);
        Assert.Equal(PayrollRunStatus.PendingApproval, run.Status);

        run.Approve(Approver, approverIsOwner: false, Now);
        Assert.Equal(PayrollRunStatus.Approved, run.Status);
        Assert.False(run.FourEyesOverridden);
        Assert.True(run.IsFinal);

        run.RequestPayout(Now);
        run.MarkPaid(Now);
        Assert.Equal(PayrollRunStatus.Paid, run.Status);

        Assert.Equal(
            new[] { "payroll_run.submitted", "payroll_run.approved", "payroll_run.payout_requested", "payroll_run.paid" },
            run.DomainEvents.Select(e => e.EventType));
    }

    [Fact]
    public void Four_eyes_the_person_who_submitted_cannot_approve()
    {
        var run = Pending();

        var exception = Assert.Throws<DomainException>(() => run.Approve(Preparer, approverIsOwner: false, Now));

        Assert.Equal("four_eyes", exception.Code);
        Assert.Equal(PayrollRunStatus.PendingApproval, run.Status);
    }

    [Fact]
    public void The_owner_may_approve_their_own_submission_and_the_override_is_recorded()
    {
        var run = Pending();

        run.Approve(Preparer, approverIsOwner: true, Now);

        Assert.Equal(PayrollRunStatus.Approved, run.Status);
        Assert.True(run.FourEyesOverridden);
    }

    [Fact]
    public void An_owner_approving_someone_elses_submission_is_not_an_override()
    {
        var run = Pending();

        run.Approve(Approver, approverIsOwner: true, Now);

        Assert.False(run.FourEyesOverridden);
    }

    [Fact]
    public void Rejecting_needs_a_reason_and_returns_the_run_to_draft()
    {
        var run = Pending();

        Assert.Equal("required", Assert.Throws<DomainException>(() => run.Reject("  ", Now)).Code);
        run.Reject("Bonus for Lukas is missing", Now);

        Assert.Equal(PayrollRunStatus.Draft, run.Status);
        Assert.Equal("Bonus for Lukas is missing", run.ReturnedReason);
        Assert.Null(run.SubmittedByUserId);
    }

    [Fact]
    public void A_draft_must_be_calculated_before_it_can_be_submitted()
    {
        var run = NewRun();

        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => run.Submit(Preparer, false, Now)).Code);
    }

    [Fact]
    public void An_empty_run_or_one_with_negative_net_pay_cannot_be_submitted()
    {
        Assert.Equal("empty_run", Assert.Throws<DomainException>(() => Calculated(employees: 0).Submit(Preparer, false, Now)).Code);
        Assert.Equal("negative_net_pay", Assert.Throws<DomainException>(() => Calculated().Submit(Preparer, anyNegativeNetPay: true, Now)).Code);
    }

    [Fact]
    public void Recalculating_a_submitted_run_takes_it_back_to_calculated_so_it_must_be_resubmitted()
    {
        var run = Pending();

        run.RecordCalculation(3, new Money(15_000m, "EUR"), new Money(9_000m, "EUR"), new Money(3_300m, "EUR"), new Money(18_300m, "EUR"), Now);

        Assert.Equal(PayrollRunStatus.Calculated, run.Status);
        Assert.Null(run.SubmittedByUserId);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => run.Approve(Approver, false, Now)).Code);
    }

    [Fact]
    public void An_approved_run_cannot_be_recalculated_invalidated_rejected_or_approved_again()
    {
        var run = Pending();
        run.Approve(Approver, false, Now);

        Assert.Equal("run_final", Assert.Throws<DomainException>(() => run.RecordCalculation(1, Money.Zero("EUR"), Money.Zero("EUR"), Money.Zero("EUR"), Money.Zero("EUR"), Now)).Code);
        Assert.Equal("run_final", Assert.Throws<DomainException>(() => run.Invalidate("worker left", Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => run.Reject("no", Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => run.Approve(Approver, false, Now)).Code);
        Assert.Equal("run_not_editable", Assert.Throws<DomainException>(run.EnsureInputsEditable).Code);
    }

    [Fact]
    public void Invalidating_an_open_run_sends_it_to_draft_with_the_reason()
    {
        var run = Pending();

        run.Invalidate("Lukas Weber's last working day is 9 Oct 2026.", Now);

        Assert.Equal(PayrollRunStatus.Draft, run.Status);
        Assert.Contains("Lukas", run.ReturnedReason);
    }

    [Fact]
    public void Submitting_again_clears_the_previous_rejection_reason()
    {
        var run = Pending();
        run.Reject("Fix it", Now);
        run.RecordCalculation(2, new Money(10_000m, "EUR"), new Money(6_500m, "EUR"), new Money(2_200m, "EUR"), new Money(12_200m, "EUR"), Now);

        run.Submit(Preparer, false, Now);

        Assert.Null(run.ReturnedReason);
    }

    [Fact]
    public void Totals_must_be_in_the_run_currency()
    {
        var run = NewRun();

        Assert.Equal("currency_mismatch", Assert.Throws<DomainException>(() => run.RecordCalculation(1, new Money(1m, "USD"), Money.Zero("EUR"), Money.Zero("EUR"), Money.Zero("EUR"), Now)).Code);
    }

    [Fact]
    public void Only_an_approved_run_can_be_paid_and_marking_paid_twice_is_harmless()
    {
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => Pending().RequestPayout(Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => Pending().MarkPaid(Now)).Code);

        var run = Pending();
        run.Approve(Approver, false, Now);
        run.MarkPaid(Now);
        run.MarkPaid(Now.AddMinutes(5)); // redelivered payout event

        Assert.Equal(Now, run.PaidAt);
        Assert.Single(run.DomainEvents, e => e.EventType == "payroll_run.paid");
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => run.RequestPayout(Now)).Code);
    }

    [Fact]
    public void Billing_is_captured_once_at_approval()
    {
        var run = Pending();
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => run.CaptureBilling(Guid.NewGuid(), "USD", 1.08m)).Code);

        run.Approve(Approver, false, Now);
        run.CaptureBilling(Guid.NewGuid(), "usd", 1.08m);

        Assert.Equal("USD", run.BillingCurrency);
        Assert.Equal(1.08m, run.BillingFxRate);
        Assert.Equal("already_billed", Assert.Throws<DomainException>(() => run.CaptureBilling(Guid.NewGuid(), "USD", 1.09m)).Code);
    }

    [Fact]
    public void Adjustments_must_be_positive_in_the_run_currency_and_fit_its_minor_unit()
    {
        var run = NewRun();
        var worker = Guid.NewGuid();

        Assert.Equal("currency_mismatch", Assert.Throws<DomainException>(() => PayrollAdjustment.Create(run, worker, PayrollAdjustmentKind.Bonus, new Money(10m, "USD"), "Bonus", null)).Code);
        Assert.Equal("invalid_amount", Assert.Throws<DomainException>(() => PayrollAdjustment.Create(run, worker, PayrollAdjustmentKind.Bonus, new Money(0m, "EUR"), "Bonus", null)).Code);
        Assert.Equal("invalid_amount", Assert.Throws<DomainException>(() => PayrollAdjustment.Create(run, worker, PayrollAdjustmentKind.Bonus, new Money(10.005m, "EUR"), "Bonus", null)).Code);

        var japan = PayrollRun.Create(Guid.NewGuid(), CountryCatalog.Get("JP"), new PayPeriod(2026, 10));
        Assert.Equal("invalid_amount", Assert.Throws<DomainException>(() => PayrollAdjustment.Create(japan, worker, PayrollAdjustmentKind.Bonus, new Money(1000.5m, "JPY"), "Bonus", null)).Code);
    }

    [Theory]
    [InlineData(PayrollAdjustmentKind.Bonus, PayItemKind.Earning)]
    [InlineData(PayrollAdjustmentKind.Allowance, PayItemKind.Earning)]
    [InlineData(PayrollAdjustmentKind.Deduction, PayItemKind.Deduction)]
    [InlineData(PayrollAdjustmentKind.Reimbursement, PayItemKind.Reimbursement)]
    public void An_adjustment_becomes_the_right_kind_of_pay_item(PayrollAdjustmentKind kind, PayItemKind expected)
    {
        var adjustment = PayrollAdjustment.Create(NewRun(), Guid.NewGuid(), kind, new Money(100m, "EUR"), "Something", null);

        var item = adjustment.ToPayItem();

        Assert.Equal(expected, item.Kind);
        Assert.Equal(PayrollAdjustment.SourceType, item.SourceType);
        Assert.Equal(adjustment.Id, item.SourceId);
    }

    [Fact]
    public void Adjustments_cannot_be_added_once_the_run_is_waiting_for_approval()
    {
        var exception = Assert.Throws<DomainException>(() => PayrollAdjustment.Create(Pending(), Guid.NewGuid(), PayrollAdjustmentKind.Bonus, new Money(100m, "EUR"), "Late bonus", null));

        Assert.Equal("run_not_editable", exception.Code);
        Assert.Contains("Reject it first", exception.Message);
    }
}

public sealed class PayslipTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 10, 0, 0, TimeSpan.Zero);

    internal static Worker Employee(string country = "DE", decimal salary = 60_000m, DateOnly? start = null)
    {
        var worker = Worker.Create(Guid.NewGuid(), WorkerType.EorEmployee, "Lukas", "Weber", "lukas@example.test", country, "Engineer",
            new Money(salary, CountryCatalog.Get(country).Currency), PayBasis.Annual, start ?? new DateOnly(2025, 1, 6), "Engineering");
        worker.StartOnboarding();
        worker.Activate(start ?? new DateOnly(2025, 1, 6));
        return worker;
    }

    private static (PayrollRun Run, Payslip Payslip, IReadOnlyList<PayslipLine> Lines) Build()
    {
        var worker = Employee();
        var run = PayrollRun.Create(worker.OrganizationId, CountryCatalog.Get("DE"), new PayPeriod(2026, 10));
        var result = GrossToNetCalculator.Calculate(new GrossToNetInput(CountryCatalog.Get("DE"), worker.Compensation.Amount, run.Period, worker.StartDate!.Value, null, []));
        var (payslip, lines) = Payslip.FromCalculation(run, worker, result);
        return (run, payslip, lines);
    }

    [Fact]
    public void A_payslip_copies_the_worker_and_the_calculation_so_later_changes_cannot_rewrite_it()
    {
        var (_, payslip, lines) = Build();

        Assert.Equal("Lukas Weber", payslip.WorkerName);
        Assert.Equal("Engineering", payslip.Department);
        Assert.Equal(new Money(60_000m, "EUR"), payslip.AnnualSalary);
        Assert.Equal(new Money(3_295.82m, "EUR"), payslip.Net);
        Assert.Equal(Enumerable.Range(1, lines.Count), lines.Select(l => l.Sequence));
        Assert.All(lines, l => Assert.Equal(payslip.Id, l.PayslipId));
        Assert.False(payslip.IsFinal);
    }

    [Fact]
    public void A_final_payslip_cannot_be_finalised_again_or_replaced()
    {
        var (_, payslip, _) = Build();
        payslip.EnsureReplaceable();

        payslip.FinalizeSnapshot(Now);

        Assert.True(payslip.IsFinal);
        Assert.Equal("payslip_final", Assert.Throws<DomainException>(() => payslip.FinalizeSnapshot(Now)).Code);
        Assert.Equal("payslip_final", Assert.Throws<DomainException>(payslip.EnsureReplaceable).Code);
    }

    [Fact]
    public void Payslips_and_their_lines_expose_no_public_way_to_change_an_amount()
    {
        // The immutability of an approved payslip is structural: there is simply no setter or mutator to call.
        foreach (var type in new[] { typeof(Payslip), typeof(PayslipLine) })
        {
            var publicSetters = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.SetMethod is { IsPublic: true }).Select(p => p.Name);
            Assert.Empty(publicSetters);
        }

        var mutators = typeof(Payslip).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName).Select(m => m.Name).Order();
        Assert.Equal(new[] { "EnsureReplaceable", "FinalizeSnapshot" }, mutators);
    }

    [Fact]
    public void Payslips_cannot_be_added_to_an_approved_run()
    {
        var (run, _, _) = Build();
        run.RecordCalculation(1, new Money(5_000m, "EUR"), new Money(3_295.82m, "EUR"), new Money(1_107.50m, "EUR"), new Money(6_107.50m, "EUR"), Now);
        run.Submit(Guid.NewGuid(), false, Now);
        run.Approve(Guid.NewGuid(), false, Now);
        var worker = Employee();
        var result = GrossToNetCalculator.Calculate(new GrossToNetInput(CountryCatalog.Get("DE"), 60_000m, run.Period, worker.StartDate!.Value, null, []));

        Assert.Equal("run_final", Assert.Throws<DomainException>(() => Payslip.FromCalculation(run, worker, result)).Code);
    }
}

public sealed class PayrollEligibilityTests
{
    private static readonly DateOnly PeriodStart = new(2026, 10, 1);
    private static readonly DateOnly PeriodEnd = new(2026, 10, 31);

    public static TheoryData<string, DateOnly, DateOnly?, bool> Cases() => new()
    {
        { "started long ago, still here", new DateOnly(2025, 1, 6), null, true },
        { "starts on the last day of the period", new DateOnly(2026, 10, 31), null, true },
        { "starts the day after the period", new DateOnly(2026, 11, 1), null, false },
        { "leaves on the first day of the period", new DateOnly(2025, 1, 6), new DateOnly(2026, 10, 1), true },
        { "left the day before the period", new DateOnly(2025, 1, 6), new DateOnly(2026, 9, 30), false },
        { "leaves mid-period", new DateOnly(2025, 1, 6), new DateOnly(2026, 10, 9), true },
        { "leaves after the period", new DateOnly(2025, 1, 6), new DateOnly(2026, 12, 15), true },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_sql_predicate_agrees_with_the_domain_rule(string scenario, DateOnly start, DateOnly? end, bool expected)
    {
        var predicate = PayrollEligibility.EmployeesOn("DE", PeriodStart, PeriodEnd).Compile();
        foreach (var ended in new[] { false, true })
        {
            var worker = PayslipTests.Employee(start: start);
            if (end is { } endDate)
            {
                worker.BeginOffboarding(endDate, "Resignation");
                if (ended)
                {
                    worker.End();
                }
            }

            Assert.True(expected == worker.IsEngagedDuring(PeriodStart, PeriodEnd), scenario);
            Assert.True(expected == predicate(worker), scenario);
        }
    }

    [Fact]
    public void People_who_are_not_active_employees_of_the_country_are_never_on_the_run()
    {
        var predicate = PayrollEligibility.EmployeesOn("DE", PeriodStart, PeriodEnd).Compile();

        var draft = Worker.Create(Guid.NewGuid(), WorkerType.EorEmployee, "A", "B", "a@example.test", "DE", "Engineer", new Money(60_000m, "EUR"), PayBasis.Annual, new DateOnly(2025, 1, 6));
        var onboarding = Worker.Create(Guid.NewGuid(), WorkerType.EorEmployee, "A", "B", "a@example.test", "DE", "Engineer", new Money(60_000m, "EUR"), PayBasis.Annual, new DateOnly(2025, 1, 6));
        onboarding.StartOnboarding();
        var contractor = Worker.Create(Guid.NewGuid(), WorkerType.Contractor, "A", "B", "a@example.test", "DE", "Designer", new Money(4_000m, "EUR"), PayBasis.Monthly, new DateOnly(2025, 1, 6));
        contractor.StartOnboarding();
        contractor.Activate(new DateOnly(2025, 1, 6));
        var french = PayslipTests.Employee("FR");

        Assert.False(predicate(draft));
        Assert.False(draft.IsEngagedDuring(PeriodStart, PeriodEnd));
        Assert.False(predicate(onboarding));
        Assert.False(predicate(contractor)); // engaged, but paid through invoices
        Assert.False(predicate(french));
        Assert.True(PayrollEligibility.EmployeesEngaged(PeriodStart, PeriodEnd).Compile()(french));
    }
}
