using Waypoint.Domain.Common;
using Waypoint.Domain.Workforce;

namespace Waypoint.Domain.People;

public enum CompensationChangeStatus
{
    /// <summary>Effective in the future; <see cref="Worker.Compensation"/> still shows the old amount.</summary>
    Scheduled,
    Applied,
    Cancelled,
}

/// <summary>
/// One entry of a worker's compensation history: who changed pay, when, from what, to what, effective when.
/// Rows are never edited after they are applied; a correction is a new row.
/// </summary>
public sealed class CompensationChange : TenantEntity
{
    private CompensationChange()
    {
    }

    public Guid WorkerId { get; private set; }

    public DateOnly EffectiveFrom { get; private set; }

    /// <summary>True for the row written at hire: there is no "previous" amount (<see cref="Previous"/> is zero in the new currency).</summary>
    public bool IsInitial { get; private set; }

    public Money Previous { get; private set; }

    public PayBasis PreviousBasis { get; private set; }

    public Money New { get; private set; }

    public PayBasis NewBasis { get; private set; }

    public string Reason { get; private set; } = "";

    public CompensationChangeStatus Status { get; private set; }

    public Guid? ChangedByUserId { get; private set; }

    public string ChangedByName { get; private set; } = "";

    public DateTimeOffset RecordedAt { get; private set; }

    public DateTimeOffset? AppliedAt { get; private set; }

    /// <summary>The contract version issued for this change, when the worker had a contract to amend.</summary>
    public int? ContractVersion { get; private set; }

    public static CompensationChange Initial(Worker worker, DateOnly effectiveFrom, Guid? byUserId, string byName, DateTimeOffset now) => new()
    {
        OrganizationId = worker.OrganizationId,
        WorkerId = worker.Id,
        EffectiveFrom = effectiveFrom,
        IsInitial = true,
        Previous = Money.Zero(worker.Compensation.Currency),
        PreviousBasis = worker.PayBasis,
        New = worker.Compensation,
        NewBasis = worker.PayBasis,
        Reason = "Starting compensation",
        Status = CompensationChangeStatus.Applied,
        ChangedByUserId = byUserId,
        ChangedByName = Trim(byName),
        RecordedAt = now,
        AppliedAt = now,
    };

    /// <summary>Records a change. It starts <see cref="CompensationChangeStatus.Scheduled"/>; call <see cref="Apply"/> when its date has come.</summary>
    public static CompensationChange Record(Worker worker, Money newAmount, PayBasis newBasis, DateOnly effectiveFrom, string reason, Guid? byUserId, string byName, DateTimeOffset now)
    {
        Guard.Against(worker.Status == WorkerStatus.Ended, "worker_ended", "Compensation cannot change after the engagement has ended.");
        Guard.Against(newAmount.Amount <= 0m, "invalid_compensation", "Compensation must be greater than zero.");
        Guard.Against(newAmount.Rounded() == worker.Compensation && newBasis == worker.PayBasis, "no_change", "The new compensation is the same as the current one.");
        return new CompensationChange
        {
            OrganizationId = worker.OrganizationId,
            WorkerId = worker.Id,
            EffectiveFrom = effectiveFrom,
            Previous = worker.Compensation,
            PreviousBasis = worker.PayBasis,
            New = newAmount.Rounded(),
            NewBasis = newBasis,
            Reason = Guard.NotBlank(reason, "Reason", 300),
            Status = CompensationChangeStatus.Scheduled,
            ChangedByUserId = byUserId,
            ChangedByName = Trim(byName),
            RecordedAt = now,
        };
    }

    /// <summary>
    /// Moves the amount onto the worker (through <see cref="Worker.ChangeCompensation"/>, which raises
    /// <c>worker.compensation_changed</c>). Guarded by status, so a retried job cannot apply the same change twice.
    /// </summary>
    public void Apply(Worker worker, DateOnly today, DateTimeOffset now)
    {
        Guard.Against(Status != CompensationChangeStatus.Scheduled, "invalid_transition", $"This change is already {Status.ToString().ToLowerInvariant()}.");
        Guard.Against(worker.Id != WorkerId, "wrong_worker", "This change belongs to another worker.");
        Guard.Against(EffectiveFrom > today, "not_due", "This change is not effective yet.");
        worker.ChangeCompensation(New, NewBasis, EffectiveFrom);
        Status = CompensationChangeStatus.Applied;
        AppliedAt = now;
    }

    public void Cancel()
    {
        Guard.Against(Status != CompensationChangeStatus.Scheduled, "invalid_transition", "Only a scheduled change can be cancelled.");
        Status = CompensationChangeStatus.Cancelled;
    }

    public void LinkContractVersion(int version) => ContractVersion = version;

    private static string Trim(string name) => name.Length > 160 ? name[..160] : name;
}

public enum OffboardingReason
{
    /// <summary>The worker gave notice.</summary>
    Resignation,
    /// <summary>The company ended the engagement.</summary>
    Termination,
    /// <summary>A contractor engagement reached its agreed end.</summary>
    ContractEnd,
}

public enum OffboardingStatus
{
    InProgress,
    Cancelled,
    Completed,
}

public sealed record OffboardingRequest(
    WorkerType WorkerType,
    OffboardingReason Reason,
    DateOnly NoticeGivenOn,
    DateOnly EndDate,
    DateOnly? StartDate,
    int ContractNoticeDays,
    int StatutoryNoticeDays,
    int ProbationDays,
    bool NoticeWaived,
    string? Detail);

/// <summary>
/// The rules for ending an engagement. Pure: every date, including today, is an input.
/// ILLUSTRATIVE — real terminations in most countries need in-country legal review before any date is promised.
/// </summary>
public static class OffboardingPolicy
{
    public const int ProbationNoticeDays = 7;

    /// <summary>How many days must pass between notice and the last working day.</summary>
    public static int RequiredNoticeDays(OffboardingRequest request)
    {
        if (request.Reason == OffboardingReason.ContractEnd || request.NoticeWaived)
        {
            return 0;
        }

        // A resigning worker owes the notice in their contract. A company ending the engagement owes the longer of
        // the contract and the statute (the statute is a floor that a contract cannot undercut).
        var days = request.Reason == OffboardingReason.Termination && request.WorkerType == WorkerType.EorEmployee
            ? Math.Max(request.ContractNoticeDays, request.StatutoryNoticeDays)
            : request.ContractNoticeDays;
        return InProbation(request) ? Math.Min(days, ProbationNoticeDays) : days;
    }

    public static DateOnly EarliestEndDate(OffboardingRequest request) => request.NoticeGivenOn.AddDays(RequiredNoticeDays(request));

    public static bool InProbation(OffboardingRequest request) =>
        request.WorkerType == WorkerType.EorEmployee && request.StartDate is { } start && request.ProbationDays > 0
        && request.NoticeGivenOn < start.AddDays(request.ProbationDays);

    public static IReadOnlyList<TermsProblem> Validate(OffboardingRequest request, DateOnly today)
    {
        var problems = new List<TermsProblem>();
        if (request.Reason == OffboardingReason.ContractEnd && request.WorkerType == WorkerType.EorEmployee)
        {
            problems.Add(new("reason", "Employees on an open-ended agreement leave by resignation or termination. \"Contract end\" is for contractor engagements."));
        }

        if (request.NoticeGivenOn > today)
        {
            problems.Add(new("noticeGivenOn", "Notice cannot be dated in the future."));
        }

        if (request.StartDate is { } start && request.NoticeGivenOn < start)
        {
            problems.Add(new("noticeGivenOn", "Notice cannot be dated before the start date."));
        }

        if (request.EndDate < today)
        {
            problems.Add(new("endDate", "The last working day cannot be in the past."));
        }
        else if (request.EndDate < EarliestEndDate(request))
        {
            var days = RequiredNoticeDays(request);
            problems.Add(new("endDate", $"{days} days of notice are required, so the earliest last working day is {EarliestEndDate(request).ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture)}."));
        }

        var detailLength = request.Detail?.Trim().Length ?? 0;
        if (request.Reason == OffboardingReason.Termination && detailLength < 10)
        {
            problems.Add(new("detail", "Describe the reason for the termination (at least 10 characters). It is kept on file."));
        }
        else if (request.Reason == OffboardingReason.Termination && request.NoticeWaived && detailLength < 30)
        {
            problems.Add(new("detail", "Ending without notice needs a documented cause (at least 30 characters)."));
        }

        if (detailLength > 400)
        {
            problems.Add(new("detail", "Keep the detail to 400 characters or fewer."));
        }

        return problems;
    }
}

/// <summary>One attempt to end a worker's engagement: the reason, the dates and how it finished.</summary>
public sealed class OffboardingCase : TenantEntity
{
    private OffboardingCase()
    {
    }

    public Guid WorkerId { get; private set; }

    public OffboardingReason Reason { get; private set; }

    public string? Detail { get; private set; }

    public DateOnly NoticeGivenOn { get; private set; }

    public DateOnly EndDate { get; private set; }

    public bool NoticeWaived { get; private set; }

    public OffboardingStatus Status { get; private set; }

    public string StartedByName { get; private set; } = "";

    public DateTimeOffset? ClosedAt { get; private set; }

    public static OffboardingCase Start(Guid organizationId, Guid workerId, OffboardingRequest request, string startedByName) => new()
    {
        OrganizationId = organizationId,
        WorkerId = workerId,
        Reason = request.Reason,
        Detail = string.IsNullOrWhiteSpace(request.Detail) ? null : request.Detail.Trim(),
        NoticeGivenOn = request.NoticeGivenOn,
        EndDate = request.EndDate,
        NoticeWaived = request.NoticeWaived,
        Status = OffboardingStatus.InProgress,
        StartedByName = startedByName.Length > 160 ? startedByName[..160] : startedByName,
    };

    /// <summary>The text stored on <see cref="Worker.EndReason"/> ("Resignation", "Termination: role made redundant").</summary>
    public string Summary() => Detail is null ? Label(Reason) : $"{Label(Reason)}: {Detail}";

    public void Cancel(DateTimeOffset now)
    {
        Guard.Against(Status != OffboardingStatus.InProgress, "invalid_transition", $"This offboarding is already {Status.ToString().ToLowerInvariant()}.");
        Status = OffboardingStatus.Cancelled;
        ClosedAt = now;
    }

    public void Complete(DateTimeOffset now)
    {
        Guard.Against(Status != OffboardingStatus.InProgress, "invalid_transition", $"This offboarding is already {Status.ToString().ToLowerInvariant()}.");
        Status = OffboardingStatus.Completed;
        ClosedAt = now;
    }

    public static string Label(OffboardingReason reason) => reason switch
    {
        OffboardingReason.ContractEnd => "Contract end",
        _ => reason.ToString(),
    };
}
