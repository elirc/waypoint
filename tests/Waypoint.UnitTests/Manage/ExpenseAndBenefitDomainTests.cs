using Waypoint.Domain.Benefits;
using Waypoint.Domain.Common;
using Waypoint.Domain.Expenses;
using Waypoint.Domain.Workforce;

namespace Waypoint.UnitTests.Manage;

public sealed class ExpenseClaimTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid Worker = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 3, 2);
    private static readonly DateTimeOffset Now = new(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);

    private static ExpenseClaim Submit(decimal amount = 100m, string currency = "USD", decimal? limit = null, string? justification = null, DateOnly? date = null, Guid? receipt = null) =>
        ExpenseClaim.Submit(Org, Worker, ExpenseCategory.Travel, date ?? Today.AddDays(-3), new Money(amount, currency), "Taxi to the airport", receipt, limit, justification, Today, Now);

    [Fact]
    public void A_new_claim_is_submitted_with_nothing_to_reimburse_yet()
    {
        var claim = Submit();

        Assert.Equal((ExpenseClaimStatus.Submitted, 1, false, 0m), (claim.Status, claim.SubmissionCount, claim.OverLimit, claim.FxRate));
        Assert.True(claim.Reimbursement.IsZero);
        Assert.Equal("expense_claim.submitted", Assert.Single(claim.DomainEvents).EventType);
    }

    [Theory]
    [InlineData(0, "USD", "invalid_amount")]
    [InlineData(-5, "USD", "invalid_amount")]
    [InlineData(10.005, "USD", "invalid_amount")] // half a cent does not exist
    [InlineData(1200.5, "JPY", "invalid_amount")] // nor does half a yen
    public void Amounts_must_be_positive_and_fit_the_currencys_minor_unit(double amount, string currency, string code)
    {
        Assert.Equal(code, Assert.Throws<DomainException>(() => Submit((decimal)amount, currency)).Code);
    }

    [Fact]
    public void Three_decimal_currencies_keep_three_decimals()
    {
        Assert.Equal(new Money(12.345m, "KWD"), Submit(12.345m, "KWD").Amount);
    }

    [Fact]
    public void Expense_dates_cannot_be_in_the_future_or_older_than_ninety_days()
    {
        Assert.Equal("invalid_date", Assert.Throws<DomainException>(() => Submit(date: Today.AddDays(1))).Code);
        Assert.Equal("too_old", Assert.Throws<DomainException>(() => Submit(date: Today.AddDays(-91))).Code);
        Assert.Equal(Today.AddDays(-90), Submit(date: Today.AddDays(-90)).ExpenseDate); // exactly on the boundary is fine
        Assert.Equal(Today, Submit(date: Today).ExpenseDate);
    }

    [Fact]
    public void A_claim_above_its_limit_needs_a_justification_and_is_flagged()
    {
        Assert.Equal("justification_required", Assert.Throws<DomainException>(() => Submit(100.01m, limit: 100m)).Code);

        var atLimit = Submit(100m, limit: 100m);
        var justified = Submit(100.01m, limit: 100m, justification: "Last seat on the only flight");

        Assert.False(atLimit.OverLimit); // the limit itself is allowed
        Assert.True(justified.OverLimit);
        Assert.False(Submit(1_000_000m).OverLimit); // no limit for the category: anything goes
    }

    [Fact]
    public void Approval_converts_into_pay_currency_at_the_confirmed_rate_and_rounds_to_its_minor_unit()
    {
        var toYen = Submit(19.99m, "USD");
        var toEuro = Submit(100m, "USD");

        toYen.Approve(null, "Farid", "JPY", 150m, Today, Now);
        toEuro.Approve(Guid.NewGuid(), "Farid", "eur", 0.9235m, Today, Now);

        Assert.Equal(new Money(2999m, "JPY"), toYen.Reimbursement); // 2,998.5 → whole yen, half away from zero
        Assert.Equal(new Money(92.35m, "EUR"), toEuro.Reimbursement);
        Assert.Equal((ExpenseClaimStatus.Approved, 0.9235m, Today), (toEuro.Status, toEuro.FxRate, toEuro.ApprovedOn!.Value));
        Assert.Contains(toEuro.DomainEvents, e => e is ExpenseClaimApproved { ReimbursementAmount: 92.35m, ReimbursementCurrency: "EUR" });
    }

    [Fact]
    public void A_rate_is_only_meaningful_between_two_different_currencies()
    {
        Assert.Equal("invalid_fx_rate", Assert.Throws<DomainException>(() => Submit(50m, "EUR").Approve(null, "F", "EUR", 1.1m, Today, Now)).Code);
        Assert.Equal("invalid_fx_rate", Assert.Throws<DomainException>(() => Submit(50m, "USD").Approve(null, "F", "EUR", 0m, Today, Now)).Code);
        // A rate so small the reimbursement rounds to nothing is almost certainly inverted.
        Assert.Equal("invalid_fx_rate", Assert.Throws<DomainException>(() => Submit(1m, "JPY").Approve(null, "F", "USD", 0.001m, Today, Now)).Code);

        var same = Submit(50m, "EUR");
        same.Approve(null, "F", "EUR", 1m, Today, Now);
        Assert.Equal(new Money(50m, "EUR"), same.Reimbursement);
    }

    [Fact]
    public void The_state_machine_allows_only_the_documented_paths()
    {
        var rejected = Submit(receipt: Guid.NewGuid());
        var originalReceipt = rejected.ReceiptFileId;
        Assert.Throws<DomainException>(() => rejected.Resubmit(ExpenseCategory.Meals, Today, new Money(5m, "USD"), "x", null, null, null, Today, Now)); // not rejected yet
        rejected.Reject(null, "Farid", "Receipt is unreadable", Now);
        Assert.Throws<DomainException>(() => rejected.Approve(null, "F", "USD", 1m, Today, Now)); // a rejected claim cannot be approved as it stands

        rejected.Resubmit(ExpenseCategory.Meals, Today.AddDays(-1), new Money(80m, "USD"), "Dinner", null, null, null, Today, Now.AddDays(1));

        Assert.Equal((ExpenseClaimStatus.Submitted, 2, ExpenseCategory.Meals, originalReceipt), (rejected.Status, rejected.SubmissionCount, rejected.Category, rejected.ReceiptFileId)); // keeps the old receipt when no new one is given
        Assert.Null(rejected.DecidedByName);
        Assert.Contains(rejected.DomainEvents, e => e is ExpenseClaimSubmitted { Resubmission: true });

        rejected.Approve(null, "F", "USD", 1m, Today, Now);
        Assert.Throws<DomainException>(rejected.Withdraw); // approved money is on its way: too late to withdraw
        Assert.Throws<DomainException>(() => rejected.Reject(null, "F", "changed my mind", Now));

        var withdrawn = Submit();
        withdrawn.Withdraw();
        Assert.Equal(ExpenseClaimStatus.Withdrawn, withdrawn.Status);
        Assert.Throws<DomainException>(() => withdrawn.Approve(null, "F", "USD", 1m, Today, Now));
    }

    [Fact]
    public void Reimbursement_is_recorded_once_and_a_second_payroll_run_is_refused()
    {
        var claim = Submit();
        var run = Guid.NewGuid();
        Assert.Throws<DomainException>(() => claim.MarkReimbursed(run, Now)); // not approved yet
        claim.Approve(null, "F", "USD", 1m, Today, Now);

        claim.MarkReimbursed(run, Now);
        claim.MarkReimbursed(run, Now.AddHours(1)); // payroll retried the same run: nothing changes

        Assert.Equal((ExpenseClaimStatus.Reimbursed, run, Now), (claim.Status, claim.PayrollRunId!.Value, claim.ReimbursedAt!.Value));
        Assert.Single(claim.DomainEvents, e => e is ExpenseClaimReimbursed);
        var error = Assert.Throws<DomainException>(() => claim.MarkReimbursed(Guid.NewGuid(), Now));
        Assert.Contains("already reimbursed", error.Message);
    }

    [Fact]
    public void Indicative_rates_are_consistent_and_never_used_for_unknown_currencies()
    {
        Assert.Equal(1m, IndicativeRates.Rate("EUR", "EUR"));
        Assert.InRange(IndicativeRates.Rate("USD", "JPY") * IndicativeRates.Rate("JPY", "USD"), 0.9999m, 1.0001m);
        Assert.Equal(new Money(46.30m, "EUR"), IndicativeRates.Convert(new Money(50m, "USD"), "EUR"));
        Assert.Equal(0m, IndicativeRates.Convert(new Money(7_576m, "JPY"), "USD").Amount % 0.01m); // converted amounts are rounded for the target
        Assert.Throws<DomainException>(() => IndicativeRates.Rate("USD", "XXX"));
        Assert.All(Currencies.All, currency => Assert.True(IndicativeRates.Rate(currency, "USD") > 0m)); // every supported currency has a rate
    }

    [Fact]
    public void Limits_must_be_positive()
    {
        Assert.Equal(new Money(75m, "USD"), ExpenseLimit.Create(Org, ExpenseCategory.Meals, new Money(75m, "USD")).Limit);
        Assert.Throws<DomainException>(() => ExpenseLimit.Create(Org, ExpenseCategory.Meals, Money.Zero("USD")));
    }
}

public sealed class BenefitTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);

    private static BenefitPlan Plan(string country = "DE", decimal employee = 45m, BenefitEligibility eligibility = BenefitEligibility.EmployeesOnly, DateOnly? opens = null, DateOnly? closes = null) =>
        BenefitPlan.Create(Org, "Health top-up", BenefitKind.Health, country, "Provider", "Description", 180m, employee, eligibility, opens, closes);

    private static Worker Person(WorkerType type = WorkerType.EorEmployee, string country = "DE", string currency = "EUR", bool active = true, DateOnly? start = null)
    {
        var worker = Worker.Create(Org, type, "Lena", "Vogel", "lena@example.test", country, "Engineer", new Money(type == WorkerType.EorEmployee ? 60_000m : 5_000m, currency),
            type == WorkerType.EorEmployee ? PayBasis.Annual : PayBasis.Monthly, start ?? new DateOnly(2025, 1, 6));
        if (active)
        {
            worker.StartOnboarding();
            worker.Activate(start ?? new DateOnly(2025, 1, 6));
        }

        return worker;
    }

    [Fact]
    public void Plan_costs_are_in_the_countrys_currency_and_respect_its_decimals()
    {
        Assert.Equal((new Money(180m, "EUR"), new Money(45m, "EUR")), (Plan().EmployerMonthlyCost, Plan().EmployeeMonthlyContribution));
        Assert.Equal("JPY", BenefitPlan.Create(Org, "Wellness", BenefitKind.Wellness, "jp", null, null, 10_000m, 0m, BenefitEligibility.Everyone, null, null).EmployerMonthlyCost.Currency);
        Assert.Equal("invalid_amount", Assert.Throws<DomainException>(() => BenefitPlan.Create(Org, "Wellness", BenefitKind.Wellness, "JP", null, null, 10_000.5m, 0m, BenefitEligibility.Everyone, null, null)).Code);
        Assert.Equal("invalid_amount", Assert.Throws<DomainException>(() => Plan(employee: -1m)).Code);
        Assert.Equal("invalid_window", Assert.Throws<DomainException>(() => Plan(opens: new DateOnly(2026, 11, 1))).Code); // one date without the other
        Assert.Equal("invalid_window", Assert.Throws<DomainException>(() => Plan(opens: new DateOnly(2026, 11, 30), closes: new DateOnly(2026, 11, 1))).Code);
    }

    [Fact]
    public void Eligibility_depends_on_country_worker_type_status_and_pay_currency()
    {
        var plan = Plan();

        Assert.Null(plan.IneligibilityReason(Person()));
        Assert.Contains("Germany", plan.IneligibilityReason(Person(country: "FR")));
        Assert.Contains("for employees", plan.IneligibilityReason(Person(WorkerType.Contractor)));
        Assert.Contains("active", plan.IneligibilityReason(Person(active: false)));
        // A contractor paid in dollars cannot have a euro contribution deducted — but can join a plan that costs them nothing.
        var dollarContractor = Person(WorkerType.Contractor, currency: "USD");
        Assert.Contains("pay currency", Plan(eligibility: BenefitEligibility.Everyone).IneligibilityReason(dollarContractor));
        Assert.Null(Plan(employee: 0m, eligibility: BenefitEligibility.ContractorsOnly).IneligibilityReason(dollarContractor));

        plan.Archive();
        Assert.Contains("no longer offered", plan.IneligibilityReason(Person()));
        Assert.Equal("plan_archived", Assert.Throws<DomainException>(() => plan.Update("x", BenefitKind.Health, null, null, 1m, 1m, BenefitEligibility.Everyone, null, null, 30)).Code);
    }

    [Theory]
    [InlineData("2026-10-31", "2025-01-06", false)] // the day before the window opens
    [InlineData("2026-11-01", "2025-01-06", true)]
    [InlineData("2026-11-30", "2025-01-06", true)]
    [InlineData("2026-12-01", "2025-01-06", false)]
    [InlineData("2026-06-15", "2026-06-01", true)]  // window closed, but a new starter within 30 days
    [InlineData("2026-07-01", "2026-06-01", true)]  // day 30
    [InlineData("2026-07-02", "2026-06-01", false)] // day 31
    [InlineData("2026-05-20", "2026-06-01", false)] // not started yet
    public void Enrollment_is_open_inside_the_window_or_shortly_after_starting(string today, string start, bool expected)
    {
        var plan = Plan(opens: new DateOnly(2026, 11, 1), closes: new DateOnly(2026, 11, 30));

        Assert.Equal(expected, plan.IsOpenFor(Parse(today), Parse(start)));
        Assert.True(Plan().IsOpenFor(Parse(today), Parse(start))); // a plan without a window is always open
    }

    [Theory]
    [InlineData("2026-03-02", "2026-04-01")]
    [InlineData("2026-03-31", "2026-04-01")]
    [InlineData("2026-12-15", "2027-01-01")] // across the year end
    [InlineData("2024-02-29", "2024-03-01")]
    public void Cover_starts_on_the_first_day_of_the_month_after_enrollment(string enrolledOn, string effectiveFrom)
    {
        var enrollment = BenefitEnrollment.Enroll(Plan(), Guid.NewGuid(), Parse(enrolledOn), Now);

        Assert.Equal((EnrollmentStatus.Enrolled, Parse(effectiveFrom)), (enrollment.Status, enrollment.EffectiveFrom!.Value));
        Assert.Null(enrollment.EffectiveTo);
        Assert.Equal("benefit_enrollment.enrolled", Assert.Single(enrollment.DomainEvents).EventType);
    }

    [Fact]
    public void Covered_months_run_from_the_start_to_the_end_of_cover_inclusive()
    {
        var enrollment = BenefitEnrollment.Enroll(Plan(), Guid.NewGuid(), new DateOnly(2026, 1, 20), Now); // cover from 1 Feb

        Assert.Empty(enrollment.CoveredMonths(new DateOnly(2026, 1, 31)));
        Assert.Equal([new DateOnly(2026, 2, 1)], enrollment.CoveredMonths(new DateOnly(2026, 2, 1)));
        Assert.Equal(3, enrollment.CoveredMonths(new DateOnly(2026, 4, 15)).Count());

        enrollment.End(new DateOnly(2026, 3, 10), Now);

        Assert.Equal((EnrollmentStatus.Ended, new DateOnly(2026, 3, 31)), (enrollment.Status, enrollment.EffectiveTo!.Value)); // to the end of the month
        Assert.Equal([new DateOnly(2026, 2, 1), new DateOnly(2026, 3, 1)], enrollment.CoveredMonths(new DateOnly(2027, 6, 30)));
        Assert.Throws<DomainException>(() => enrollment.End(new DateOnly(2026, 3, 11), Now)); // already ended
    }

    [Fact]
    public void Opting_out_before_cover_begins_leaves_no_covered_month_and_a_waiver_never_has_one()
    {
        var plan = Plan();
        var neverStarted = BenefitEnrollment.Enroll(plan, Guid.NewGuid(), new DateOnly(2026, 3, 2), Now); // cover would start 1 April
        neverStarted.End(new DateOnly(2026, 3, 20), Now);
        var waiver = BenefitEnrollment.Waive(plan, Guid.NewGuid(), Now);

        Assert.Equal(new DateOnly(2026, 3, 31), neverStarted.EffectiveTo);
        Assert.Empty(neverStarted.CoveredMonths(new DateOnly(2030, 1, 1)));
        Assert.Empty(waiver.CoveredMonths(new DateOnly(2030, 1, 1)));
        Assert.Throws<DomainException>(() => waiver.End(new DateOnly(2026, 3, 20), Now));
    }

    [Fact]
    public void An_enrollment_keeps_the_contribution_it_was_made_with_when_the_plan_changes_later()
    {
        var plan = Plan();
        var enrollment = BenefitEnrollment.Enroll(plan, Guid.NewGuid(), new DateOnly(2026, 1, 20), Now);

        plan.Update(plan.Name, plan.Kind, plan.Provider, plan.Description, 200m, 60m, plan.Eligibility, null, null, 30);

        Assert.Equal(new Money(60m, "EUR"), plan.EmployeeMonthlyContribution);
        Assert.Equal(new Money(45m, "EUR"), enrollment.EmployeeMonthlyContribution);
        var contribution = BenefitContribution.Record(enrollment, new DateOnly(2026, 2, 17), Guid.NewGuid(), Now);
        Assert.Equal((new DateOnly(2026, 2, 1), new Money(45m, "EUR")), (contribution.Month, contribution.Amount));
    }

    [Fact]
    public void The_contribution_id_is_a_pure_function_of_enrollment_and_month()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());

        Assert.Equal(BenefitContribution.IdFor(a, new DateOnly(2026, 2, 1)), BenefitContribution.IdFor(a, new DateOnly(2026, 2, 28))); // any day of the month
        Assert.NotEqual(BenefitContribution.IdFor(a, new DateOnly(2026, 2, 1)), BenefitContribution.IdFor(a, new DateOnly(2026, 3, 1)));
        Assert.NotEqual(BenefitContribution.IdFor(a, new DateOnly(2026, 2, 1)), BenefitContribution.IdFor(a, new DateOnly(2027, 2, 1)));
        Assert.NotEqual(BenefitContribution.IdFor(a, new DateOnly(2026, 2, 1)), BenefitContribution.IdFor(b, new DateOnly(2026, 2, 1)));
        var enrollment = BenefitEnrollment.Enroll(Plan(), Guid.NewGuid(), new DateOnly(2026, 1, 20), Now);
        Assert.Equal(BenefitContribution.IdFor(enrollment.Id, new DateOnly(2026, 2, 1)), BenefitContribution.Record(enrollment, new DateOnly(2026, 2, 1), Guid.NewGuid(), Now).Id);
    }

    private static DateOnly Parse(string value) => DateOnly.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}
