namespace Waypoint.Domain.Common;

/// <summary>
/// A fact that happened inside an aggregate. Events are written to the outbox in the same
/// transaction as the state change and delivered after commit (at-least-once).
/// </summary>
public interface IDomainEvent
{
    /// <summary>Stable, public, dotted name (for example <c>worker.activated</c>). Used by webhooks.</summary>
    string EventType { get; }
}

/// <summary>Marks an entity whose rows belong to exactly one organization (tenant).</summary>
public interface ITenantScoped
{
    Guid OrganizationId { get; }
}

public abstract class Entity
{
    private readonly List<IDomainEvent> _domainEvents = [];

    public Guid Id { get; protected set; } = Guid.CreateVersion7();

    /// <summary>Stamped by the persistence layer; never set these from domain code.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Optimistic concurrency token (PostgreSQL xmin).</summary>
    public uint Version { get; private set; }

    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents;

    protected void Raise(IDomainEvent domainEvent) => _domainEvents.Add(domainEvent);

    public void ClearDomainEvents() => _domainEvents.Clear();
}

/// <summary>Base class for everything owned by an organization. Tenant isolation hangs off this type.</summary>
public abstract class TenantEntity : Entity, ITenantScoped
{
    public Guid OrganizationId { get; protected set; }
}
