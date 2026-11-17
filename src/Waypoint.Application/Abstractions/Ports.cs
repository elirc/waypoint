using Microsoft.EntityFrameworkCore;
using Waypoint.Domain.Common;
using Waypoint.Domain.Platform;

namespace Waypoint.Application.Abstractions;

/// <summary>
/// Marker: the class is registered in DI (scoped) as itself and as every interface it implements.
/// Composition is by convention — nobody edits a central registration file.
/// </summary>
public interface IScoped;

/// <summary>Marker for an application use case: one class, one public <c>Handle</c> method, one business operation.</summary>
public interface IUseCase : IScoped;

/// <summary>
/// The unit of work and query surface. Tenant-scoped entities are filtered to the current organization
/// automatically; use cases never write <c>Where(x => x.OrganizationId == …)</c> for them.
/// </summary>
public interface IAppDb
{
    DbSet<T> Set<T>()
        where T : class;

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs <paramref name="work"/> in one database transaction (with the provider's retry strategy).</summary>
    Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default);

    /// <summary>
    /// Row-locks one aggregate (<c>SELECT … FOR UPDATE</c>) until the current transaction ends, so concurrent
    /// operations on it queue instead of racing. Call it inside <see cref="InTransactionAsync{T}"/>, BEFORE loading
    /// the aggregate, so the second caller reads the first caller's committed result.
    /// </summary>
    Task LockForUpdateAsync<T>(Guid id, CancellationToken cancellationToken = default)
        where T : Entity;
}

/// <summary>Which organization the current unit of work belongs to. Null means "none": tenant queries return nothing.</summary>
public interface ITenantContext
{
    Guid? OrganizationId { get; }

    /// <summary>Pins the tenant for background work (outbox handlers, jobs, seeding). Dispose to restore.</summary>
    IDisposable Use(Guid organizationId);
}

/// <summary>An exchange rate as applied to one conversion: what to store on the document that used it.</summary>
public sealed record FxRateQuote(string From, string To, decimal Rate, DateOnly EffectiveFrom, string Source);

/// <summary>
/// The rate to use for a conversion on a date: the organization's own effective-dated rate when finance has
/// entered one, otherwise the shared reference table. Owned and implemented by the Pay module; quotes (People)
/// and expense approvals (Manage) read through this port so every module converts the same way.
/// The caller stores the returned rate; nothing looks a rate up again for a document that exists.
/// </summary>
public interface IFxRates
{
    Task<FxRateQuote> GetAsync(string from, string to, DateOnly on, CancellationToken ct);
}

public interface IPasswordHasher
{
    string Hash(string password);

    bool Verify(string hash, string password);
}

/// <summary>Creates in-app notifications. Adds rows to the current unit of work; the caller's SaveChanges persists them.</summary>
public interface INotifier
{
    Task NotifyUserAsync(Guid userId, string title, string body, string? link = null, CancellationToken ct = default);

    /// <summary>Notifies the login linked to a worker, if they have one yet.</summary>
    Task NotifyWorkerAsync(Guid workerId, string title, string body, string? link = null, CancellationToken ct = default);

    /// <summary>Notifies every member of the current organization whose role holds <paramref name="permission"/>.</summary>
    Task NotifyPermissionAsync(string permission, string title, string body, string? link = null, CancellationToken ct = default);
}

/// <summary>Appends an audit entry to the current unit of work (same transaction as the change).</summary>
public interface IAuditLog
{
    void Record(string action, string entityType, Guid entityId, string summary, object? data = null);
}

public sealed record EmailMessage(string To, string Subject, string TextBody);

public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken ct = default);
}

public interface IFileStorage
{
    /// <summary>Validates, stores the bytes and adds a <see cref="StoredFile"/> to the unit of work (caller saves).</summary>
    Task<StoredFile> SaveAsync(Stream content, string fileName, string contentType, string purpose, Guid? ownerWorkerId, string requiredPermission, CancellationToken ct = default);

    Task<Stream> OpenReadAsync(StoredFile file, CancellationToken ct = default);
}

/// <summary>A committed domain event as delivered from the outbox.</summary>
public sealed record OutboxEnvelope(Guid MessageId, Guid? OrganizationId, string EventType, string PayloadJson, DateTimeOffset OccurredAt)
{
    public T Payload<T>() => System.Text.Json.JsonSerializer.Deserialize<T>(PayloadJson, OutboxJson.Options)
        ?? throw new InvalidOperationException($"Outbox payload for {EventType} was null.");
}

public static class OutboxJson
{
    public static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
}

/// <summary>
/// Reacts to committed events. Delivery is at-least-once, so handlers MUST be idempotent
/// (use <see cref="OutboxEnvelope.MessageId"/> as a dedupe key when the effect is not naturally idempotent).
/// The tenant context is already pinned to the event's organization when <see cref="HandleAsync"/> runs.
/// </summary>
public interface IOutboxSubscriber : IScoped
{
    /// <summary>Return false to skip without doing work.</summary>
    bool Handles(string eventType);

    Task HandleAsync(OutboxEnvelope envelope, CancellationToken ct);
}

public enum PayrollInputKind
{
    /// <summary>Taxable extra pay (bonus, commission, allowance).</summary>
    Earning,
    /// <summary>Non-taxable repayment of money the worker spent (approved expenses).</summary>
    Reimbursement,
    /// <summary>Taken from net pay (benefit premiums, salary advances).</summary>
    Deduction,
    /// <summary>Unpaid days in the period; <see cref="PayrollInput.Quantity"/> is the number of working days.</summary>
    UnpaidLeaveDays,
}

public sealed record PayrollInput(
    Guid WorkerId,
    PayrollInputKind Kind,
    string Code,
    string Description,
    Money Amount,
    decimal Quantity,
    string SourceType,
    Guid SourceId);

/// <summary>
/// The seam between payroll and everything that feeds it. Time off, expenses and benefits each implement this;
/// the payroll engine asks every registered provider and never references those modules directly.
/// </summary>
public interface IPayrollInputProvider : IScoped
{
    Task<IReadOnlyList<PayrollInput>> GetInputsAsync(IReadOnlyCollection<Guid> workerIds, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct);

    /// <summary>Called in the payroll run's transaction when inputs were included in a finalised run, so they are never paid twice.</summary>
    Task MarkIncludedAsync(IReadOnlyCollection<PayrollInput> inputs, Guid payrollRunId, CancellationToken ct);
}

public enum DashboardAudience
{
    /// <summary>The organization-wide dashboard for admins, HR and finance.</summary>
    Organization,
    /// <summary>The self-service home page of a worker.</summary>
    Worker,
}

public sealed record DashboardStat(string Label, string Value, string? Hint = null, string? Link = null, int Order = 100);

public sealed record DashboardAction(string Title, string Link, int Count = 1, int Order = 100);

public sealed record DashboardContribution(IReadOnlyList<DashboardStat> Stats, IReadOnlyList<DashboardAction> Actions)
{
    public static readonly DashboardContribution Empty = new([], []);
}

/// <summary>Each module contributes its own numbers and to-dos to the dashboards. Return <see cref="DashboardContribution.Empty"/> if the user lacks the permission.</summary>
public interface IDashboardContributor : IScoped
{
    Task<DashboardContribution> GetAsync(DashboardAudience audience, CancellationToken ct);
}

/// <summary>Seeds demo data for one module. Runs with the tenant pinned to the demo organization, after lower <see cref="Order"/> seeders.</summary>
public interface IDemoSeeder : IScoped
{
    /// <summary>Foundation = 0, People = 100, Pay = 200, Manage = 300.</summary>
    int Order { get; }

    Task SeedAsync(DemoSeedContext context, CancellationToken ct);
}

/// <summary>Handles created by the foundation seeder so later seeders can attach data to them.</summary>
public sealed class DemoSeedContext
{
    public required Guid OrganizationId { get; init; }

    public required Guid OwnerUserId { get; init; }

    /// <summary>Free-form bag for seeders to pass ids to later seeders (key by a descriptive string).</summary>
    public Dictionary<string, Guid> Ids { get; } = new(StringComparer.Ordinal);
}
