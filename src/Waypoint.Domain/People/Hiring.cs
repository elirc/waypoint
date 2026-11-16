using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Workforce;

namespace Waypoint.Domain.People;

/// <summary>The negotiable terms of an agreement. Employees: all three numbers. Contractors: notice and scope only.</summary>
public sealed record ContractTerms(int ProbationDays, int NoticePeriodDays, int PaidLeaveDays, string? ScopeOfWork);

public sealed record TermsProblem(string Field, string Message);

/// <summary>
/// Checks agreement terms against the country's statutory floor and ceiling. Pure, so the same rule runs in the
/// hire wizard, the API, contract amendments and the unit tests.
/// </summary>
public static class ContractTermsPolicy
{
    public const int MaxNoticeDays = 180;
    public const int MaxLeaveDays = 60;
    public const int MaxContractorNoticeDays = 90;

    public static ContractTerms Defaults(WorkerType type, CountryProfile? country) => type == WorkerType.EorEmployee && country is not null
        ? new ContractTerms(Math.Min(90, country.MaxProbationDays), country.NoticePeriodDays, country.StatutoryAnnualLeaveDays, null)
        : new ContractTerms(0, 14, 0, null);

    public static IReadOnlyList<TermsProblem> Validate(WorkerType type, CountryProfile? country, ContractTerms terms)
    {
        var problems = new List<TermsProblem>();
        if (type == WorkerType.Contractor)
        {
            // A contractor with probation or paid leave looks like an employee to a labour court (misclassification risk).
            Check(terms.ProbationDays == 0, "probationDays", "Contractors do not have a probation period.");
            Check(terms.PaidLeaveDays == 0, "paidLeaveDays", "Contractors do not accrue paid leave.");
            Check(terms.NoticePeriodDays is >= 0 and <= MaxContractorNoticeDays, "noticePeriodDays", $"Notice for contractors must be between 0 and {MaxContractorNoticeDays} days.");
            Check(!string.IsNullOrWhiteSpace(terms.ScopeOfWork), "scopeOfWork", "Describe the services the contractor will deliver.");
            Check(terms.ScopeOfWork is null || terms.ScopeOfWork.Length <= 2000, "scopeOfWork", "Scope of work must be 2000 characters or fewer.");
            return problems;
        }

        if (country is null)
        {
            problems.Add(new("countryCode", "Choose a supported country."));
            return problems;
        }

        Check(terms.ProbationDays >= 0, "probationDays", "Probation cannot be negative.");
        Check(terms.ProbationDays <= country.MaxProbationDays, "probationDays", $"{country.Name} allows a probation period of at most {country.MaxProbationDays} days.");
        Check(terms.NoticePeriodDays >= country.NoticePeriodDays, "noticePeriodDays", $"{country.Name} requires at least {country.NoticePeriodDays} days of notice.");
        Check(terms.NoticePeriodDays <= MaxNoticeDays, "noticePeriodDays", $"Notice periods longer than {MaxNoticeDays} days are not supported.");
        Check(terms.PaidLeaveDays >= country.StatutoryAnnualLeaveDays, "paidLeaveDays", $"{country.Name} requires at least {country.StatutoryAnnualLeaveDays} days of paid leave a year.");
        Check(terms.PaidLeaveDays <= MaxLeaveDays, "paidLeaveDays", $"Paid leave above {MaxLeaveDays} days a year is not supported.");
        return problems;

        void Check(bool ok, string field, string message)
        {
            if (!ok)
            {
                problems.Add(new(field, message));
            }
        }
    }
}

public enum HireDraftStatus
{
    InProgress,
    Completed,
    Discarded,
}

/// <summary>
/// The saved state of the guided hire flow. Everything is nullable because a draft is, by definition, incomplete:
/// each wizard step fills in a few fields and the user can leave and come back. Nothing here is trusted —
/// the whole set is validated again when the draft is turned into a <see cref="Worker"/>.
/// </summary>
public sealed class HireDraft : TenantEntity
{
    public const int LastStep = 5;

    private HireDraft()
    {
    }

    public HireDraftStatus Status { get; private set; }

    /// <summary>The furthest step the user may open (1–5). Steps before it have been saved at least once.</summary>
    public int ReachedStep { get; private set; } = 1;

    public WorkerType? Type { get; private set; }

    public string? CountryCode { get; private set; }

    public string? FirstName { get; private set; }

    public string? LastName { get; private set; }

    public string? Email { get; private set; }

    public string? JobTitle { get; private set; }

    public string? Department { get; private set; }

    public Guid? ManagerWorkerId { get; private set; }

    /// <summary>Plain decimal + code instead of Money: a draft may have an amount before it has a currency (rule 5: no <c>Money?</c>).</summary>
    public decimal? CompensationAmount { get; private set; }

    public string? CompensationCurrency { get; private set; }

    public PayBasis? PayBasis { get; private set; }

    public DateOnly? StartDate { get; private set; }

    public int? ProbationDays { get; private set; }

    public int? NoticePeriodDays { get; private set; }

    public int? PaidLeaveDays { get; private set; }

    public string? ScopeOfWork { get; private set; }

    /// <summary>The saved quote this hire started from, if any.</summary>
    public Guid? QuoteId { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public string CreatedByName { get; private set; } = "";

    /// <summary>The worker created when the draft was completed.</summary>
    public Guid? WorkerId { get; private set; }

    public static HireDraft Start(Guid organizationId, Guid createdByUserId, string createdByName) => new()
    {
        OrganizationId = organizationId,
        Status = HireDraftStatus.InProgress,
        CreatedByUserId = createdByUserId,
        CreatedByName = createdByName.Length > 160 ? createdByName[..160] : createdByName,
    };

    /// <summary>Pre-fills a draft from a saved quote: country and salary are known, so the user starts at step 2.</summary>
    public void PrefillFromQuote(Quote quote)
    {
        EnsureInProgress();
        QuoteId = quote.Id;
        SetBasics(WorkerType.EorEmployee, quote.CountryCode);
        CompensationAmount = quote.AnnualGross.Amount;
        CompensationCurrency = quote.AnnualGross.Currency;
        PayBasis = Workforce.PayBasis.Annual;
    }

    public void SetBasics(WorkerType type, string countryCode)
    {
        EnsureInProgress();
        var code = countryCode.Trim().ToUpperInvariant();
        if (Type != type || CountryCode != code)
        {
            // Currency, pay basis and statutory terms all depend on type + country: stale values would be wrong, not just old.
            var defaults = ContractTermsPolicy.Defaults(type, CountryCatalog.Find(code));
            CompensationAmount = null;
            CompensationCurrency = type == WorkerType.EorEmployee ? CountryCatalog.Find(code)?.Currency : null;
            PayBasis = type == WorkerType.EorEmployee ? Workforce.PayBasis.Annual : null;
            ProbationDays = defaults.ProbationDays;
            NoticePeriodDays = defaults.NoticePeriodDays;
            PaidLeaveDays = defaults.PaidLeaveDays;
            ReachedStep = 1;
        }

        Type = type;
        CountryCode = code;
        Reach(2);
    }

    public void SetPerson(string firstName, string lastName, string email, string jobTitle, string? department, Guid? managerWorkerId)
    {
        EnsureInProgress();
        FirstName = firstName.Trim();
        LastName = lastName.Trim();
        Email = email.Trim().ToLowerInvariant();
        JobTitle = jobTitle.Trim();
        Department = string.IsNullOrWhiteSpace(department) ? null : department.Trim();
        ManagerWorkerId = managerWorkerId;
        Reach(3);
    }

    public void SetCompensation(decimal amount, string currency, PayBasis payBasis, DateOnly startDate)
    {
        EnsureInProgress();
        CompensationAmount = amount;
        CompensationCurrency = Currencies.Normalize(currency);
        PayBasis = payBasis;
        StartDate = startDate;
        Reach(4);
    }

    public void SetTerms(ContractTerms terms)
    {
        EnsureInProgress();
        ProbationDays = terms.ProbationDays;
        NoticePeriodDays = terms.NoticePeriodDays;
        PaidLeaveDays = terms.PaidLeaveDays;
        ScopeOfWork = string.IsNullOrWhiteSpace(terms.ScopeOfWork) ? null : terms.ScopeOfWork.Trim();
        Reach(LastStep);
    }

    public void MarkCompleted(Guid workerId)
    {
        EnsureInProgress();
        Status = HireDraftStatus.Completed;
        WorkerId = workerId;
    }

    public void Discard()
    {
        EnsureInProgress();
        Status = HireDraftStatus.Discarded;
    }

    private void Reach(int step) => ReachedStep = Math.Max(ReachedStep, step);

    private void EnsureInProgress() =>
        Guard.Against(Status != HireDraftStatus.InProgress, "draft_closed", $"This hire draft is already {Status.ToString().ToLowerInvariant()}.");
}
