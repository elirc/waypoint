using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;

namespace Waypoint.Domain.Workforce;

public enum WorkerType
{
    /// <summary>Employed by Waypoint's local entity on the client's behalf (Employer of Record).</summary>
    EorEmployee,
    /// <summary>An independent contractor who invoices the client.</summary>
    Contractor,
}

public enum WorkerStatus
{
    /// <summary>Being set up by the client; nothing sent to the worker yet.</summary>
    Draft,
    /// <summary>Invited; collecting details, documents and a signed agreement.</summary>
    Onboarding,
    Active,
    /// <summary>End date agreed; still working (and being paid) until then.</summary>
    Offboarding,
    Ended,
}

public enum PayBasis
{
    /// <summary>Annual gross salary (EOR employees).</summary>
    Annual,
    /// <summary>Fixed amount per month (contractors on retainer).</summary>
    Monthly,
    /// <summary>Rate per hour (contractors billing time).</summary>
    Hourly,
}

public sealed record WorkerCreated(Guid WorkerId, WorkerType Type, string CountryCode) : IDomainEvent
{
    public string EventType => "worker.created";
}

public sealed record WorkerOnboardingStarted(Guid WorkerId) : IDomainEvent
{
    public string EventType => "worker.onboarding_started";
}

public sealed record WorkerActivated(Guid WorkerId, DateOnly StartDate) : IDomainEvent
{
    public string EventType => "worker.activated";
}

public sealed record WorkerOffboardingStarted(Guid WorkerId, DateOnly EndDate) : IDomainEvent
{
    public string EventType => "worker.offboarding_started";
}

public sealed record WorkerEnded(Guid WorkerId, DateOnly EndDate) : IDomainEvent
{
    public string EventType => "worker.ended";
}

public sealed record WorkerCompensationChanged(Guid WorkerId, decimal Amount, string Currency, PayBasis Basis, DateOnly EffectiveFrom) : IDomainEvent
{
    public string EventType => "worker.compensation_changed";
}

/// <summary>
/// A person engaged by an organization: the hub every module hangs off (contracts, payroll, time off, expenses).
/// Owned by the foundation; the People module is its steward and may ADD members, never rename or remove them.
/// </summary>
public sealed class Worker : TenantEntity
{
    private Worker()
    {
    }

    public WorkerType Type { get; private set; }

    public WorkerStatus Status { get; private set; }

    public string FirstName { get; private set; } = "";

    public string LastName { get; private set; } = "";

    public string FullName => $"{FirstName} {LastName}";

    public string Email { get; private set; } = "";

    /// <summary>Country of work (ISO alpha-2). Drives statutory rules and, for employees, the pay currency.</summary>
    public string CountryCode { get; private set; } = "";

    public string JobTitle { get; private set; } = "";

    public string? Department { get; private set; }

    public Guid? ManagerWorkerId { get; private set; }

    /// <summary>The login linked to this worker once they accept their invitation.</summary>
    public Guid? UserId { get; private set; }

    public DateOnly? StartDate { get; private set; }

    public DateOnly? EndDate { get; private set; }

    public string? EndReason { get; private set; }

    /// <summary>Current compensation. EOR employees are always paid in the work country's currency.</summary>
    public Money Compensation { get; private set; }

    public PayBasis PayBasis { get; private set; }

    // ── Personal details (added by the People module; filled in by the worker during onboarding) ──

    public string? Phone { get; private set; }

    public DateOnly? DateOfBirth { get; private set; }

    /// <summary>Free text ("Japanese", "Dual: Irish / Canadian"). Not used for any rule, only shown to HR.</summary>
    public string? Nationality { get; private set; }

    /// <summary>Home address as the worker typed it (up to 500 characters, may span lines).</summary>
    public string? HomeAddress { get; private set; }

    public string? EmergencyContactName { get; private set; }

    public string? EmergencyContactPhone { get; private set; }

    public static Worker Create(
        Guid organizationId,
        WorkerType type,
        string firstName,
        string lastName,
        string email,
        string countryCode,
        string jobTitle,
        Money compensation,
        PayBasis payBasis,
        DateOnly? plannedStartDate = null,
        string? department = null,
        Guid? managerWorkerId = null)
    {
        var worker = new Worker
        {
            OrganizationId = organizationId,
            Type = type,
            Status = WorkerStatus.Draft,
            StartDate = plannedStartDate,
        };
        worker.UpdateProfile(firstName, lastName, email, jobTitle, department, managerWorkerId);
        worker.CountryCode = ValidateCountry(type, countryCode);
        worker.ApplyCompensation(compensation, payBasis);
        worker.Raise(new WorkerCreated(worker.Id, type, worker.CountryCode));
        return worker;
    }

    public void UpdateProfile(string firstName, string lastName, string email, string jobTitle, string? department, Guid? managerWorkerId)
    {
        FirstName = Guard.NotBlank(firstName, "First name", 80);
        LastName = Guard.NotBlank(lastName, "Last name", 80);
        var normalized = (email ?? "").Trim().ToLowerInvariant();
        Guard.Against(normalized.Length is < 3 or > 254 || !normalized.Contains('@'), "invalid_email", "Enter a valid email address.");
        Email = normalized;
        JobTitle = Guard.NotBlank(jobTitle, "Job title", 120);
        Department = string.IsNullOrWhiteSpace(department) ? null : department.Trim();
        Guard.Against(managerWorkerId == Id, "invalid_manager", "A worker cannot be their own manager.");
        ManagerWorkerId = managerWorkerId;
    }

    public void ChangeCompensation(Money compensation, PayBasis payBasis, DateOnly effectiveFrom)
    {
        Guard.Against(Status == WorkerStatus.Ended, "worker_ended", "Compensation cannot change after the engagement has ended.");
        ApplyCompensation(compensation, payBasis);
        Raise(new WorkerCompensationChanged(Id, Compensation.Amount, Compensation.Currency, PayBasis, effectiveFrom));
    }

    public void SetPlannedStartDate(DateOnly startDate)
    {
        Guard.Against(Status is not (WorkerStatus.Draft or WorkerStatus.Onboarding), "already_started", "The start date can only change before the worker is active.");
        StartDate = startDate;
    }

    public void StartOnboarding()
    {
        Guard.Against(Status != WorkerStatus.Draft, "invalid_transition", $"Cannot start onboarding from {Status}.");
        Status = WorkerStatus.Onboarding;
        Raise(new WorkerOnboardingStarted(Id));
    }

    public void Activate(DateOnly startDate)
    {
        Guard.Against(Status != WorkerStatus.Onboarding, "invalid_transition", $"Cannot activate a worker from {Status}.");
        Status = WorkerStatus.Active;
        StartDate = startDate;
        Raise(new WorkerActivated(Id, startDate));
    }

    public void BeginOffboarding(DateOnly endDate, string reason)
    {
        Guard.Against(Status != WorkerStatus.Active, "invalid_transition", $"Cannot offboard a worker from {Status}.");
        Guard.Against(StartDate is { } start && endDate < start, "invalid_end_date", "The end date cannot be before the start date.");
        Status = WorkerStatus.Offboarding;
        EndDate = endDate;
        EndReason = Guard.NotBlank(reason, "Reason", 500);
        Raise(new WorkerOffboardingStarted(Id, endDate));
    }

    public void CancelOffboarding()
    {
        Guard.Against(Status != WorkerStatus.Offboarding, "invalid_transition", $"Cannot cancel offboarding from {Status}.");
        Status = WorkerStatus.Active;
        EndDate = null;
        EndReason = null;
    }

    public void End()
    {
        Guard.Against(Status != WorkerStatus.Offboarding || EndDate is null, "invalid_transition", $"Cannot end a worker from {Status}.");
        Status = WorkerStatus.Ended;
        Raise(new WorkerEnded(Id, EndDate!.Value));
    }

    /// <summary>Links the worker's portal login. Once linked, the link can never be moved to a different login.</summary>
    public void LinkUser(Guid userId)
    {
        Guard.Against(UserId is { } existing && existing != userId, "worker_already_linked", "This worker already has a Waypoint login.");
        UserId = userId;
    }

    /// <summary>
    /// Self-service personal details. <paramref name="today"/> is an input (rule 6) and is only used to sanity-check the birth date.
    /// </summary>
    public void UpdatePersonalDetails(string phone, DateOnly dateOfBirth, string? nationality, string homeAddress, string? emergencyContactName, string? emergencyContactPhone, DateOnly today)
    {
        Guard.Against(dateOfBirth > today.AddYears(-16), "invalid_date_of_birth", "A worker must be at least 16 years old.");
        Guard.Against(dateOfBirth < today.AddYears(-100), "invalid_date_of_birth", "Check the year of the date of birth.");
        Phone = Guard.NotBlank(phone, "Phone", 40);
        DateOfBirth = dateOfBirth;
        Nationality = Optional(nationality, "Nationality", 80);
        HomeAddress = Guard.NotBlank(homeAddress, "Home address", 500);
        EmergencyContactName = Optional(emergencyContactName, "Emergency contact name", 120);
        EmergencyContactPhone = Optional(emergencyContactPhone, "Emergency contact phone", 40);
    }

    /// <summary>True once the details onboarding needs (phone, date of birth, home address) are present. A method, not a property, so EF never tries to map it.</summary>
    public bool HasPersonalDetails() => Phone is not null && DateOfBirth is not null && HomeAddress is not null;

    private static string? Optional(string? value, string name, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null : Guard.NotBlank(value, name, maxLength);

    /// <summary>True if the worker is (or was) engaged on any day of the inclusive period — the payroll eligibility test.</summary>
    public bool IsEngagedDuring(DateOnly periodStart, DateOnly periodEnd) =>
        Status is WorkerStatus.Active or WorkerStatus.Offboarding or WorkerStatus.Ended
        && StartDate is { } start && start <= periodEnd
        && (EndDate is not { } end || end >= periodStart);

    private void ApplyCompensation(Money compensation, PayBasis payBasis)
    {
        Guard.Against(compensation.Amount <= 0m, "invalid_compensation", "Compensation must be greater than zero.");
        if (Type == WorkerType.EorEmployee)
        {
            Guard.Against(payBasis != PayBasis.Annual, "invalid_pay_basis", "Employees are paid an annual salary.");
            var currency = CountryCatalog.Get(CountryCode).Currency;
            Guard.Against(compensation.Currency != currency, "invalid_currency", $"Employees in {CountryCode} are paid in {currency}.");
        }
        else
        {
            Guard.Against(payBasis == PayBasis.Annual, "invalid_pay_basis", "Contractors are paid a monthly or hourly rate.");
        }

        Compensation = compensation.Rounded();
        PayBasis = payBasis;
    }

    private static string ValidateCountry(WorkerType type, string countryCode)
    {
        var code = Guard.NotBlank(countryCode, "Country", 2).ToUpperInvariant();
        Guard.Against(code.Length != 2, "invalid_country", "Country must be a two-letter ISO code.");
        if (type == WorkerType.EorEmployee)
        {
            Guard.Against(CountryCatalog.Find(code) is not { EorSupported: true }, "unsupported_country", $"Employer of Record is not available in {code} yet.");
        }

        return code;
    }
}
