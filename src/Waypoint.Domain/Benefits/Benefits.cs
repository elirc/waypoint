using System.Security.Cryptography;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Workforce;

namespace Waypoint.Domain.Benefits;

public enum BenefitKind
{
    Health,
    Pension,
    Wellness,
    LifeInsurance,
    Other,
}

public enum BenefitEligibility
{
    EmployeesOnly,
    ContractorsOnly,
    Everyone,
}

public enum BenefitPlanStatus
{
    Active,
    Archived,
}

public enum EnrollmentStatus
{
    Enrolled,
    /// <summary>The worker looked at the plan and declined it. Kept so HR can tell "declined" from "has not answered".</summary>
    Waived,
    /// <summary>Was enrolled; cover stops at <see cref="BenefitEnrollment.EffectiveTo"/>.</summary>
    Ended,
}

public sealed record BenefitEnrolled(Guid EnrollmentId, Guid PlanId, Guid WorkerId, DateOnly EffectiveFrom) : IDomainEvent
{
    public string EventType => "benefit_enrollment.enrolled";
}

public sealed record BenefitEnrollmentEnded(Guid EnrollmentId, Guid PlanId, Guid WorkerId, DateOnly EffectiveTo) : IDomainEvent
{
    public string EventType => "benefit_enrollment.ended";
}

/// <summary>A benefit offered to workers in one country: what the employer pays and what comes out of the worker's pay each month.</summary>
public sealed class BenefitPlan : TenantEntity
{
    public const int DefaultNewHireWindowDays = 30;

    private BenefitPlan()
    {
    }

    public string Name { get; private set; } = "";

    public BenefitKind Kind { get; private set; }

    public string CountryCode { get; private set; } = "";

    public string? Provider { get; private set; }

    public string? Description { get; private set; }

    /// <summary>Per enrolled worker per month, in the country's currency.</summary>
    public Money EmployerMonthlyCost { get; private set; }

    /// <summary>Deducted from the worker's net pay each month they are enrolled. Same currency as the employer cost.</summary>
    public Money EmployeeMonthlyContribution { get; private set; }

    public BenefitEligibility Eligibility { get; private set; }

    /// <summary>The annual enrollment window (inclusive). Both null means "open all year".</summary>
    public DateOnly? EnrollmentOpensOn { get; private set; }

    public DateOnly? EnrollmentClosesOn { get; private set; }

    /// <summary>New starters may enroll for this many days after their start date even when the window is closed.</summary>
    public int NewHireWindowDays { get; private set; }

    public BenefitPlanStatus Status { get; private set; }

    public static BenefitPlan Create(Guid organizationId, string name, BenefitKind kind, string countryCode, string? provider, string? description,
        decimal employerMonthlyCost, decimal employeeMonthlyContribution, BenefitEligibility eligibility, DateOnly? opensOn, DateOnly? closesOn, int newHireWindowDays = DefaultNewHireWindowDays)
    {
        var plan = new BenefitPlan
        {
            OrganizationId = organizationId,
            CountryCode = CountryCatalog.Get(countryCode).Code,
            Status = BenefitPlanStatus.Active,
        };
        plan.Update(name, kind, provider, description, employerMonthlyCost, employeeMonthlyContribution, eligibility, opensOn, closesOn, newHireWindowDays);
        return plan;
    }

    /// <summary>Changes apply to future enrollments; existing ones keep the contribution they signed up for.</summary>
    public void Update(string name, BenefitKind kind, string? provider, string? description, decimal employerMonthlyCost, decimal employeeMonthlyContribution,
        BenefitEligibility eligibility, DateOnly? opensOn, DateOnly? closesOn, int newHireWindowDays)
    {
        Guard.Against(Status == BenefitPlanStatus.Archived, "plan_archived", "An archived plan cannot be changed.");
        var currency = CountryCatalog.Get(CountryCode).Currency;
        var employer = new Money(employerMonthlyCost, currency);
        var employee = new Money(employeeMonthlyContribution, currency);
        Guard.Against(employerMonthlyCost < 0m || employeeMonthlyContribution < 0m, "invalid_amount", "Costs cannot be negative.");
        Guard.Against(employer != employer.Rounded() || employee != employee.Rounded(), "invalid_amount", $"{currency} amounts have {Currencies.DecimalPlaces(currency)} decimal places.");
        Guard.Against((opensOn is null) != (closesOn is null), "invalid_window", "Give both an opening and a closing date, or neither.");
        Guard.Against(opensOn is { } o && closesOn is { } c && c < o, "invalid_window", "The enrollment window cannot close before it opens.");
        Guard.Against(newHireWindowDays is < 0 or > 365, "invalid_window", "The new-hire window must be between 0 and 365 days.");

        Name = Guard.NotBlank(name, "Plan name", 120);
        Kind = kind;
        Provider = string.IsNullOrWhiteSpace(provider) ? null : Guard.NotBlank(provider, "Provider", 120);
        Description = string.IsNullOrWhiteSpace(description) ? null : Guard.NotBlank(description, "Description", 1000);
        EmployerMonthlyCost = employer;
        EmployeeMonthlyContribution = employee;
        Eligibility = eligibility;
        EnrollmentOpensOn = opensOn;
        EnrollmentClosesOn = closesOn;
        NewHireWindowDays = newHireWindowDays;
    }

    public void Archive() => Status = BenefitPlanStatus.Archived;

    /// <summary>Null if <paramref name="worker"/> may be covered by this plan; otherwise the reason they may not.</summary>
    public string? IneligibilityReason(Worker worker)
    {
        if (Status != BenefitPlanStatus.Active)
        {
            return "This plan is no longer offered.";
        }

        if (worker.Status is not (WorkerStatus.Active or WorkerStatus.Offboarding))
        {
            return "Benefits are available once the engagement is active.";
        }

        if (!string.Equals(worker.CountryCode, CountryCode, StringComparison.Ordinal))
        {
            return $"This plan covers people working in {CountryCatalog.Get(CountryCode).Name}.";
        }

        var typeOk = Eligibility switch
        {
            BenefitEligibility.EmployeesOnly => worker.Type == WorkerType.EorEmployee,
            BenefitEligibility.ContractorsOnly => worker.Type == WorkerType.Contractor,
            _ => true,
        };
        if (!typeOk)
        {
            return Eligibility == BenefitEligibility.EmployeesOnly ? "This plan is for employees." : "This plan is for contractors.";
        }

        // The contribution is deducted from pay, so it must be in the currency the worker is paid in.
        if (!EmployeeMonthlyContribution.IsZero && worker.Compensation.Currency != EmployeeMonthlyContribution.Currency)
        {
            return $"Contributions are deducted in {EmployeeMonthlyContribution.Currency}, which is not this worker's pay currency.";
        }

        return null;
    }

    /// <summary>True inside the enrollment window, or within the new-hire window after <paramref name="workerStartDate"/>.</summary>
    public bool IsOpenFor(DateOnly today, DateOnly? workerStartDate)
    {
        if (EnrollmentOpensOn is not { } opens || EnrollmentClosesOn is not { } closes)
        {
            return true;
        }

        if (today >= opens && today <= closes)
        {
            return true;
        }

        return workerStartDate is { } start && today >= start && today <= start.AddDays(NewHireWindowDays);
    }
}

/// <summary>A worker's answer to a plan. Enrolled cover runs in whole calendar months.</summary>
public sealed class BenefitEnrollment : TenantEntity
{
    private BenefitEnrollment()
    {
    }

    public Guid PlanId { get; private set; }

    public Guid WorkerId { get; private set; }

    public EnrollmentStatus Status { get; private set; }

    /// <summary>First day of cover — always the first day of a month. Null for a waiver.</summary>
    public DateOnly? EffectiveFrom { get; private set; }

    /// <summary>Last day of cover — always the last day of a month. Null while cover is open-ended.</summary>
    public DateOnly? EffectiveTo { get; private set; }

    /// <summary>The contribution agreed at enrollment (a later change to the plan does not alter it).</summary>
    public Money EmployeeMonthlyContribution { get; private set; }

    public Money EmployerMonthlyCost { get; private set; }

    public DateTimeOffset DecidedAt { get; private set; }

    /// <summary>Cover starts on the first day of the month after enrollment, so no part-month contribution ever exists.</summary>
    public static BenefitEnrollment Enroll(BenefitPlan plan, Guid workerId, DateOnly today, DateTimeOffset now)
    {
        var enrollment = New(plan, workerId, EnrollmentStatus.Enrolled, now);
        enrollment.EffectiveFrom = FirstOfMonth(today).AddMonths(1);
        enrollment.Raise(new BenefitEnrolled(enrollment.Id, plan.Id, workerId, enrollment.EffectiveFrom.Value));
        return enrollment;
    }

    public static BenefitEnrollment Waive(BenefitPlan plan, Guid workerId, DateTimeOffset now) => New(plan, workerId, EnrollmentStatus.Waived, now);

    /// <summary>Stops cover at the end of the current month (or before it ever started, if it had not begun).</summary>
    public void End(DateOnly today, DateTimeOffset now)
    {
        Guard.Against(Status != EnrollmentStatus.Enrolled, "invalid_transition", "Only an active enrollment can be ended.");
        var endOfMonth = FirstOfMonth(today).AddMonths(1).AddDays(-1);
        EffectiveTo = EffectiveFrom is { } from && from > endOfMonth ? from.AddDays(-1) : endOfMonth;
        Status = EnrollmentStatus.Ended;
        DecidedAt = now;
        Raise(new BenefitEnrollmentEnded(Id, PlanId, WorkerId, EffectiveTo.Value));
    }

    /// <summary>The first day of every covered month up to and including the month of <paramref name="upTo"/>.</summary>
    public IEnumerable<DateOnly> CoveredMonths(DateOnly upTo)
    {
        if (Status == EnrollmentStatus.Waived || EffectiveFrom is not { } from)
        {
            yield break;
        }

        var last = EffectiveTo is { } to && to < upTo ? to : upTo;
        for (var month = from; month <= last; month = month.AddMonths(1))
        {
            yield return month;
        }
    }

    public static DateOnly FirstOfMonth(DateOnly date) => new(date.Year, date.Month, 1);

    private static BenefitEnrollment New(BenefitPlan plan, Guid workerId, EnrollmentStatus status, DateTimeOffset now) => new()
    {
        OrganizationId = plan.OrganizationId,
        PlanId = plan.Id,
        WorkerId = workerId,
        Status = status,
        EmployeeMonthlyContribution = plan.EmployeeMonthlyContribution,
        EmployerMonthlyCost = plan.EmployerMonthlyCost,
        DecidedAt = now,
    };
}

/// <summary>
/// Proof that one month's contribution for one enrollment was deducted by a payroll run.
/// The id is DERIVED from (enrollment, month), so the same month can never be recorded twice — the primary key
/// is the idempotency key — and payroll can be told about a contribution before any row for it exists.
/// </summary>
public sealed class BenefitContribution : TenantEntity
{
    private BenefitContribution()
    {
    }

    public Guid EnrollmentId { get; private set; }

    public Guid WorkerId { get; private set; }

    /// <summary>First day of the covered month.</summary>
    public DateOnly Month { get; private set; }

    public Money Amount { get; private set; }

    public Guid PayrollRunId { get; private set; }

    public DateTimeOffset IncludedAt { get; private set; }

    public static BenefitContribution Record(BenefitEnrollment enrollment, DateOnly month, Guid payrollRunId, DateTimeOffset now) => new()
    {
        Id = IdFor(enrollment.Id, month),
        OrganizationId = enrollment.OrganizationId,
        EnrollmentId = enrollment.Id,
        WorkerId = enrollment.WorkerId,
        Month = BenefitEnrollment.FirstOfMonth(month),
        Amount = enrollment.EmployeeMonthlyContribution,
        PayrollRunId = payrollRunId,
        IncludedAt = now,
    };

    /// <summary>Stable id for "enrollment E, month M": the first 16 bytes of SHA-256(E ‖ year ‖ month).</summary>
    public static Guid IdFor(Guid enrollmentId, DateOnly month)
    {
        Span<byte> input = stackalloc byte[24];
        enrollmentId.TryWriteBytes(input);
        BitConverter.TryWriteBytes(input[16..], month.Year);
        BitConverter.TryWriteBytes(input[20..], month.Month);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        return new Guid(hash[..16]);
    }
}
