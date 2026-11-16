using Waypoint.Domain.Common;

namespace Waypoint.Domain.TimeOff;

public enum LeaveRequestStatus
{
    Pending,
    Approved,
    Rejected,
    Cancelled,
}

public sealed record LeaveRequestSubmitted(Guid RequestId, Guid WorkerId, LeaveType Type, DateOnly StartDate, DateOnly EndDate, decimal Days) : IDomainEvent
{
    public string EventType => "leave_request.submitted";
}

public sealed record LeaveRequestApproved(Guid RequestId, Guid WorkerId, LeaveType Type, DateOnly StartDate, DateOnly EndDate, decimal Days) : IDomainEvent
{
    public string EventType => "leave_request.approved";
}

public sealed record LeaveRequestRejected(Guid RequestId, Guid WorkerId, string Reason) : IDomainEvent
{
    public string EventType => "leave_request.rejected";
}

public sealed record LeaveRequestCancelled(Guid RequestId, Guid WorkerId, bool WasApproved) : IDomainEvent
{
    public string EventType => "leave_request.cancelled";
}

/// <summary>
/// A request for time away, counted in working days at the moment it was submitted.
/// The count is a snapshot: a later change to the holiday calendar does not silently change what was approved.
/// </summary>
public sealed class LeaveRequest : TenantEntity
{
    public const int MaxCalendarDays = 366;
    public const int MaxBackdatingDays = 30;

    private LeaveRequest()
    {
    }

    public Guid WorkerId { get; private set; }

    public LeaveType Type { get; private set; }

    public DateOnly StartDate { get; private set; }

    public DateOnly EndDate { get; private set; }

    /// <summary>The first day is the afternoon only.</summary>
    public bool StartsAtMidday { get; private set; }

    /// <summary>The last day is the morning only.</summary>
    public bool EndsAtMidday { get; private set; }

    /// <summary>Working days requested (weekends and public holidays excluded, half-days counted as 0.5).</summary>
    public decimal Days { get; private set; }

    public string? Note { get; private set; }

    public LeaveRequestStatus Status { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    public Guid? DecidedByUserId { get; private set; }

    public string? DecidedByName { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    /// <summary>The rejection reason, shown to the worker.</summary>
    public string? DecisionNote { get; private set; }

    /// <summary>The leave year the request is charged to. Requests never span two years (see <see cref="Submit"/>).</summary>
    public int LeaveYear => StartDate.Year;

    public static LeaveRequest Submit(
        Guid organizationId,
        Guid workerId,
        LeaveType type,
        DateOnly startDate,
        DateOnly endDate,
        bool startsAtMidday,
        bool endsAtMidday,
        IReadOnlyList<LeaveDayPart> workingDays,
        string? note,
        DateOnly today,
        DateTimeOffset now)
    {
        Guard.Against(endDate < startDate, "invalid_dates", "The last day cannot be before the first day.");
        Guard.Against(endDate.DayNumber - startDate.DayNumber + 1 > MaxCalendarDays, "too_long", "A single request can cover at most one year.");
        Guard.Against(startDate.Year != endDate.Year, "spans_leave_years", "A request cannot span two leave years. Submit one request per calendar year.");
        Guard.Against(workingDays.Count == 0, "no_working_days", "Those dates contain no working days (only weekends or public holidays).");
        Guard.Against(workingDays[0].Date != startDate || workingDays[^1].Date != endDate, "non_working_boundary", "The first and last day must be working days.");
        Guard.Against(startDate == endDate && startsAtMidday && endsAtMidday, "invalid_half_day", "For a single half day choose either the morning or the afternoon, not both.");
        var earliest = LeaveTypes.AllowsBackdating(type) ? today.AddDays(-MaxBackdatingDays) : today;
        Guard.Against(startDate < earliest, "in_the_past",
            LeaveTypes.AllowsBackdating(type) ? $"{type} leave can be recorded at most {MaxBackdatingDays} days back." : $"{type} leave cannot start in the past.");
        var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        Guard.Against(trimmedNote is { Length: > 500 }, "too_long", "The note must be 500 characters or fewer.");

        var request = new LeaveRequest
        {
            OrganizationId = organizationId,
            WorkerId = workerId,
            Type = type,
            StartDate = startDate,
            EndDate = endDate,
            StartsAtMidday = startsAtMidday,
            EndsAtMidday = endsAtMidday,
            Days = workingDays.Sum(d => d.Fraction),
            Note = trimmedNote,
            Status = LeaveRequestStatus.Pending,
            RequestedAt = now,
        };
        request.Raise(new LeaveRequestSubmitted(request.Id, workerId, type, startDate, endDate, request.Days));
        return request;
    }

    public void Approve(Guid? userId, string approverName, DateTimeOffset now)
    {
        Guard.Against(Status != LeaveRequestStatus.Pending, "invalid_transition", $"Only a pending request can be approved (this one is {Status}).");
        Decide(LeaveRequestStatus.Approved, userId, approverName, null, now);
        Raise(new LeaveRequestApproved(Id, WorkerId, Type, StartDate, EndDate, Days));
    }

    public void Reject(Guid? userId, string approverName, string reason, DateTimeOffset now)
    {
        Guard.Against(Status != LeaveRequestStatus.Pending, "invalid_transition", $"Only a pending request can be rejected (this one is {Status}).");
        var trimmed = Guard.NotBlank(reason, "Reason", 500);
        Decide(LeaveRequestStatus.Rejected, userId, approverName, trimmed, now);
        Raise(new LeaveRequestRejected(Id, WorkerId, trimmed));
    }

    /// <summary>Pending requests can always be withdrawn; approved leave only before its first day.</summary>
    /// <returns>True if the request had been approved (the caller must give the days back to the ledger).</returns>
    public bool Cancel(DateOnly today, DateTimeOffset now)
    {
        Guard.Against(Status is LeaveRequestStatus.Rejected or LeaveRequestStatus.Cancelled, "invalid_transition", $"A {Status.ToString().ToLowerInvariant()} request cannot be cancelled.");
        var wasApproved = Status == LeaveRequestStatus.Approved;
        Guard.Against(wasApproved && today >= StartDate, "already_started", "Approved leave can only be cancelled before it starts.");
        Status = LeaveRequestStatus.Cancelled;
        DecidedAt = now;
        Raise(new LeaveRequestCancelled(Id, WorkerId, wasApproved));
        return wasApproved;
    }

    private void Decide(LeaveRequestStatus status, Guid? userId, string name, string? note, DateTimeOffset now)
    {
        Status = status;
        DecidedByUserId = userId;
        DecidedByName = name.Length > 160 ? name[..160] : name;
        DecidedAt = now;
        DecisionNote = note;
    }
}

/// <summary>
/// One working day of a request. Rows exist so that (a) usage can be reported per day and month, and
/// (b) unpaid days can be handed to payroll and marked included one day at a time — a request that straddles
/// two pay periods is then split correctly without any date arithmetic at payroll time.
/// </summary>
public sealed class LeaveDay : TenantEntity
{
    private LeaveDay()
    {
    }

    public Guid RequestId { get; private set; }

    public Guid WorkerId { get; private set; }

    public LeaveType Type { get; private set; }

    public DateOnly Date { get; private set; }

    public decimal Fraction { get; private set; }

    /// <summary>The payroll run that deducted this (unpaid) day. Set once, never cleared.</summary>
    public Guid? PayrollRunId { get; private set; }

    public DateTimeOffset? IncludedAt { get; private set; }

    public static LeaveDay Create(LeaveRequest request, LeaveDayPart part) => new()
    {
        OrganizationId = request.OrganizationId,
        RequestId = request.Id,
        WorkerId = request.WorkerId,
        Type = request.Type,
        Date = part.Date,
        Fraction = part.Fraction,
    };

    /// <summary>Idempotent for the same run; a different run is a double deduction and is refused.</summary>
    public void MarkIncluded(Guid payrollRunId, DateTimeOffset now)
    {
        if (PayrollRunId == payrollRunId)
        {
            return;
        }

        Guard.Against(PayrollRunId is not null, "already_included", "This leave day was already included in another payroll run.");
        PayrollRunId = payrollRunId;
        IncludedAt = now;
    }
}

public enum LeaveLedgerKind
{
    /// <summary>The entitlement for a leave year, granted upfront.</summary>
    Grant,
    /// <summary>Unused days brought forward from the previous year (capped by policy).</summary>
    CarryOver,
    /// <summary>Approved leave (negative).</summary>
    Taken,
    /// <summary>Approved leave that was cancelled before it started (positive).</summary>
    Restored,
    /// <summary>A manual correction by HR, always with a reason.</summary>
    Adjustment,
}

/// <summary>
/// One movement of a leave balance. APPEND-ONLY: there is no method that changes an entry.
/// The balance is the sum of the entries, so every number on screen can be explained line by line.
/// <see cref="IdempotencyKey"/> is unique per organization: writing the same movement twice is impossible.
/// </summary>
public sealed class LeaveLedgerEntry : TenantEntity
{
    private LeaveLedgerEntry()
    {
    }

    public Guid WorkerId { get; private set; }

    public LeaveType Type { get; private set; }

    public int LeaveYear { get; private set; }

    public LeaveLedgerKind Kind { get; private set; }

    /// <summary>Signed: grants are positive, leave taken is negative.</summary>
    public decimal Days { get; private set; }

    public Guid? RequestId { get; private set; }

    public string Note { get; private set; } = "";

    public DateOnly EntryDate { get; private set; }

    public string IdempotencyKey { get; private set; } = "";

    public static string GrantKey(Guid workerId, LeaveType type, int year) => $"grant:{workerId:N}:{type}:{year}";

    public static string CarryOverKey(Guid workerId, LeaveType type, int year) => $"carry:{workerId:N}:{type}:{year}";

    public static LeaveLedgerEntry Grant(Guid organizationId, Guid workerId, LeaveType type, int year, decimal days, string note, DateOnly date) =>
        New(organizationId, workerId, type, year, LeaveLedgerKind.Grant, Positive(days), null, note, date, GrantKey(workerId, type, year));

    public static LeaveLedgerEntry CarryOver(Guid organizationId, Guid workerId, LeaveType type, int year, decimal days, DateOnly date) =>
        New(organizationId, workerId, type, year, LeaveLedgerKind.CarryOver, Positive(days), null, $"Carried over from {year - 1}", date, CarryOverKey(workerId, type, year));

    public static LeaveLedgerEntry Taken(LeaveRequest request, DateOnly date) =>
        New(request.OrganizationId, request.WorkerId, request.Type, request.LeaveYear, LeaveLedgerKind.Taken, -request.Days, request.Id,
            $"Leave {request.StartDate:yyyy-MM-dd} to {request.EndDate:yyyy-MM-dd}", date, $"taken:{request.Id:N}");

    public static LeaveLedgerEntry Restored(LeaveRequest request, DateOnly date) =>
        New(request.OrganizationId, request.WorkerId, request.Type, request.LeaveYear, LeaveLedgerKind.Restored, request.Days, request.Id,
            $"Cancelled leave {request.StartDate:yyyy-MM-dd} to {request.EndDate:yyyy-MM-dd}", date, $"restored:{request.Id:N}");

    public static LeaveLedgerEntry Adjustment(Guid organizationId, Guid workerId, LeaveType type, int year, decimal days, string reason, DateOnly date)
    {
        Guard.Against(days == 0m, "invalid_days", "An adjustment must add or remove at least half a day.");
        Guard.Against(!LeavePolicy.IsHalfDayStep(days) || Math.Abs(days) > LeavePolicy.MaxDays, "invalid_days", "Use whole or half days.");
        return New(organizationId, workerId, type, year, LeaveLedgerKind.Adjustment, days, null, Guard.NotBlank(reason, "Reason", 300), date, $"adjust:{Guid.CreateVersion7():N}");
    }

    private static decimal Positive(decimal days)
    {
        Guard.Against(days < 0m, "invalid_days", "A grant cannot be negative.");
        return days;
    }

    private static LeaveLedgerEntry New(Guid organizationId, Guid workerId, LeaveType type, int year, LeaveLedgerKind kind, decimal days, Guid? requestId, string note, DateOnly date, string key)
    {
        Guard.Against(!LeaveTypes.TracksBalance(type), "no_balance", "Unpaid leave has no balance.");
        return new LeaveLedgerEntry
        {
            OrganizationId = organizationId,
            WorkerId = workerId,
            Type = type,
            LeaveYear = year,
            Kind = kind,
            Days = days,
            RequestId = requestId,
            Note = note.Length > 300 ? note[..300] : note,
            EntryDate = date,
            IdempotencyKey = key,
        };
    }
}

/// <summary>
/// One row per worker whose only job is to be a serialisation point. Every use case that reads a balance and then
/// writes a request or a ledger entry also bumps this row, so two such writes for the same worker cannot both commit:
/// the second one fails the optimistic-concurrency check (xmin) instead of overdrawing the balance.
/// It deliberately stores no balance — the ledger is the only source of truth.
/// </summary>
public sealed class LeaveAccount : TenantEntity
{
    private LeaveAccount()
    {
    }

    public Guid WorkerId { get; private set; }

    public int Revision { get; private set; }

    public static LeaveAccount Open(Guid organizationId, Guid workerId) => new() { OrganizationId = organizationId, WorkerId = workerId };

    public void Bump() => Revision++;
}
