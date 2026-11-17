using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Workforce;

namespace Waypoint.UnitTests.Foundation;

public sealed class MoneyTests
{
    [Theory]
    [InlineData("USD", 10.005, 10.01)]
    [InlineData("USD", 10.004, 10.00)]
    [InlineData("JPY", 1500.5, 1501)]
    [InlineData("KWD", 1.0005, 1.001)]
    public void Rounds_to_the_currency_minor_unit(string currency, decimal amount, decimal expected) =>
        Assert.Equal(expected, new Money(amount, currency).Rounded().Amount);

    [Theory]
    [InlineData("USD", 12.34, 1234)]
    [InlineData("JPY", 1234, 1234)] // the bug class this guards: treating yen as if it had cents
    [InlineData("KWD", 1.234, 1234)]
    public void Minor_units_respect_the_currency_exponent(string currency, decimal amount, long minor)
    {
        Assert.Equal(minor, new Money(amount, currency).ToMinorUnits());
        Assert.Equal(new Money(amount, currency), Money.FromMinorUnits(minor, currency));
    }

    [Fact]
    public void Adding_different_currencies_is_an_error_not_a_silent_sum() =>
        Assert.Equal("currency_mismatch", Assert.Throws<DomainException>(() => new Money(1, "USD") + new Money(1, "EUR")).Code);

    [Fact]
    public void Conversion_rounds_into_the_target_currency()
    {
        var yen = new Money(100m, "USD").ConvertTo("JPY", 151.237m);

        Assert.Equal(new Money(15_124m, "JPY"), yen);
    }

    [Fact]
    public void Unknown_currencies_are_rejected() =>
        Assert.Throws<DomainException>(() => new Money(1, "XXX"));

    [Fact]
    public void Formatting_is_culture_invariant()
    {
        Assert.Equal("1,234.50 USD", new Money(1234.5m, "USD").ToString());
        Assert.Equal("9,200,000 JPY", new Money(9_200_000m, "JPY").ToString());
    }
}

public sealed class CountryCatalogTests
{
    public static TheoryData<string> Codes => new(CountryCatalog.All.Select(c => c.Code));

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_country_profile_is_internally_consistent(string code)
    {
        var country = CountryCatalog.Get(code);

        Assert.True(Currencies.IsKnown(country.Currency));
        Assert.NotEmpty(country.EmployerContributions);
        Assert.NotEmpty(country.IncomeTaxBrackets);
        Assert.Equal(decimal.MaxValue, country.IncomeTaxBrackets[^1].UpTo);
        Assert.Equal(country.IncomeTaxBrackets.Select(b => b.UpTo).Order(), country.IncomeTaxBrackets.Select(b => b.UpTo));
        Assert.All(country.EmployerContributions.Concat(country.EmployeeContributions), r => Assert.InRange(r.Rate, 0m, 0.5m));
        Assert.All(country.IncomeTaxBrackets, b => Assert.InRange(b.Rate, 0m, 0.6m));
        Assert.InRange(country.SalaryMonthsPerYear, 12, 14);
    }

    [Fact]
    public void Employer_cost_applies_caps_per_contribution()
    {
        var us = CountryCatalog.Get("US");

        var cost = StatutoryCalculator.EmployerCost(us, 200_000m);

        Assert.Equal(10_918.20m, cost.Contributions.Single(c => c.Code == "SS").Amount.Amount); // capped at 176,100
        Assert.Equal(2_900m, cost.Contributions.Single(c => c.Code == "MEDICARE").Amount.Amount); // uncapped
        Assert.Equal(cost.GrossSalary + cost.TotalContributions, cost.TotalCost);
    }

    [Fact]
    public void Income_tax_is_progressive_and_honours_the_allowance()
    {
        var gb = CountryCatalog.Get("GB");

        Assert.Equal(0m, StatutoryCalculator.IncomeTax(gb, 12_000m).Amount);
        // (50,270 - 12,570) = 37,700 taxable, all in the 20% band.
        Assert.Equal(7_540m, StatutoryCalculator.IncomeTax(gb, 50_270m).Amount);
        // 37,700 @ 20% + 10,000 @ 40%.
        Assert.Equal(11_540m, StatutoryCalculator.IncomeTax(gb, 60_270m).Amount);
    }

    [Fact]
    public void Yen_amounts_have_no_fraction()
    {
        var cost = StatutoryCalculator.EmployerCost(CountryCatalog.Get("JP"), 9_200_333m);

        Assert.All(cost.Contributions, c => Assert.Equal(decimal.Truncate(c.Amount.Amount), c.Amount.Amount));
    }
}

public sealed class WorkerTests
{
    private static readonly Guid Org = Guid.NewGuid();

    private static Worker Employee() =>
        Worker.Create(Org, WorkerType.EorEmployee, "Lukas", "Weber", "Lukas@Example.test ", "de", "Engineer", new Money(80_000m, "EUR"), PayBasis.Annual);

    [Fact]
    public void A_new_worker_is_a_normalised_draft_and_announces_itself()
    {
        var worker = Employee();

        Assert.Equal(WorkerStatus.Draft, worker.Status);
        Assert.Equal("lukas@example.test", worker.Email);
        Assert.Equal("DE", worker.CountryCode);
        Assert.IsType<WorkerCreated>(Assert.Single(worker.DomainEvents));
    }

    [Fact]
    public void Lifecycle_moves_only_forward_through_legal_transitions()
    {
        var worker = Employee();
        Assert.Throws<DomainException>(() => worker.Activate(new DateOnly(2026, 1, 5)));

        worker.StartOnboarding();
        worker.Activate(new DateOnly(2026, 1, 5));
        Assert.Throws<DomainException>(worker.StartOnboarding);
        Assert.Throws<DomainException>(() => worker.BeginOffboarding(new DateOnly(2025, 12, 31), "Before start"));

        worker.BeginOffboarding(new DateOnly(2026, 6, 30), "Resignation");
        worker.End();

        Assert.Equal(WorkerStatus.Ended, worker.Status);
        Assert.Throws<DomainException>(() => worker.ChangeCompensation(new Money(90_000m, "EUR"), PayBasis.Annual, new DateOnly(2026, 7, 1)));
    }

    [Fact]
    public void Employees_are_paid_annually_in_the_local_currency()
    {
        Assert.Equal("invalid_currency", Assert.Throws<DomainException>(() =>
            Worker.Create(Org, WorkerType.EorEmployee, "A", "B", "a@b.test", "DE", "T", new Money(1, "USD"), PayBasis.Annual)).Code);
        Assert.Equal("invalid_pay_basis", Assert.Throws<DomainException>(() =>
            Worker.Create(Org, WorkerType.EorEmployee, "A", "B", "a@b.test", "DE", "T", new Money(1, "EUR"), PayBasis.Hourly)).Code);
        Assert.Equal("unsupported_country", Assert.Throws<DomainException>(() =>
            Worker.Create(Org, WorkerType.EorEmployee, "A", "B", "a@b.test", "ZZ", "T", new Money(1, "EUR"), PayBasis.Annual)).Code);
    }

    [Fact]
    public void Contractors_can_be_anywhere_and_paid_in_any_known_currency()
    {
        var contractor = Worker.Create(Org, WorkerType.Contractor, "Ana", "Lopez", "ana@x.test", "AR", "Designer", new Money(45m, "USD"), PayBasis.Hourly);

        Assert.Equal("AR", contractor.CountryCode);
    }

    [Theory]
    [InlineData("2026-01-01", "2026-01-31", true)]  // started mid-period
    [InlineData("2025-12-01", "2025-12-31", false)] // before the start date
    [InlineData("2026-07-01", "2026-07-31", false)] // after the end date
    [InlineData("2026-06-01", "2026-06-30", true)]  // final month
    public void Payroll_eligibility_follows_start_and_end_dates(string from, string to, bool expected)
    {
        var worker = Employee();
        worker.StartOnboarding();
        worker.Activate(new DateOnly(2026, 1, 15));
        worker.BeginOffboarding(new DateOnly(2026, 6, 30), "Resignation");

        Assert.Equal(expected, worker.IsEngagedDuring(DateOnly.Parse(from), DateOnly.Parse(to)));
    }
}

public sealed class IdentityRuleTests
{
    [Fact]
    public void Lockout_starts_at_the_threshold_and_expires()
    {
        var now = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
        var user = User.Create("a@b.test", "A", "hash");
        for (var i = 0; i < User.MaxFailedLogins - 1; i++)
        {
            user.RecordFailedLogin(now);
        }

        Assert.False(user.IsLockedOut(now));
        user.RecordFailedLogin(now);

        Assert.True(user.IsLockedOut(now.AddMinutes(14)));
        Assert.False(user.IsLockedOut(now.AddMinutes(16)));
    }

    [Fact]
    public void Ownership_cannot_be_granted_or_taken_through_a_role_change()
    {
        var owner = Membership.Create(Guid.NewGuid(), Guid.NewGuid(), OrgRole.Owner);
        var admin = Membership.Create(Guid.NewGuid(), Guid.NewGuid(), OrgRole.Admin);

        Assert.Throws<DomainException>(() => owner.ChangeRole(OrgRole.Admin));
        Assert.Throws<DomainException>(() => admin.ChangeRole(OrgRole.Owner));
    }

    [Fact]
    public void A_role_change_rotates_the_security_stamp()
    {
        var membership = Membership.Create(Guid.NewGuid(), Guid.NewGuid(), OrgRole.HrManager);
        var before = membership.SecurityStamp;

        membership.ChangeRole(OrgRole.Admin);

        Assert.NotEqual(before, membership.SecurityStamp);
    }

    [Fact]
    public void Invitations_expire_and_are_single_use()
    {
        var now = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
        var invitation = Invitation.Create(Guid.NewGuid(), "A@B.test", "A", OrgRole.Admin, null, "hash", Guid.NewGuid(), now);

        Assert.True(invitation.IsPending(now.AddDays(6)));
        Assert.False(invitation.IsPending(now.AddDays(8)));
        invitation.Accept(now.AddDays(1));
        Assert.Throws<DomainException>(() => invitation.Accept(now.AddDays(2)));
    }

    [Fact]
    public void Permission_matrix_keeps_duties_separated()
    {
        Assert.All(Permissions.All.Except(Permissions.PlatformOperated), p => Assert.True(Permissions.Has(OrgRole.Owner, p)));
        // Billing writes belong to Waypoint's operators, never to a client role — not even the client's owner (review F2).
        Assert.All(Enum.GetValues<OrgRole>(), r => Assert.False(Permissions.Has(r, Permissions.BillingManage)));
        Assert.Empty(Permissions.For(OrgRole.Worker));
        Assert.False(Permissions.Has(OrgRole.HrManager, Permissions.PayrollApprove));
        Assert.False(Permissions.Has(OrgRole.FinanceManager, Permissions.WorkersManage));
        Assert.False(Permissions.Has(OrgRole.PeopleManager, Permissions.PayrollRead));
        Assert.All(Enum.GetValues<OrgRole>().Except([OrgRole.Owner, OrgRole.Admin]), r => Assert.False(Permissions.Has(r, Permissions.TeamManage)));
    }

    [Fact]
    public void Validator_collects_every_problem_before_throwing()
    {
        var validator = new Validator().Required("", "name", "Name").Email("nope", "email").Password("short", "password");

        var error = Assert.Throws<ValidationException>(validator.ThrowIfInvalid);

        Assert.Equal(["email", "name", "password"], error.Errors.Keys.Order());
    }

    [Fact]
    public void Tokens_are_unguessable_and_hash_deterministically()
    {
        var a = Tokens.NewToken();
        var b = Tokens.NewToken();

        Assert.NotEqual(a, b);
        Assert.True(a.Length >= 43);
        Assert.Equal(Tokens.Hash(a), Tokens.Hash(a));
        Assert.Equal(64, Tokens.Hash(a).Length);
    }
}
