using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Platform;

namespace Waypoint.Infrastructure.Persistence;

/// <summary>
/// The single DbContext of the modular monolith. Modules never edit this file: they add
/// <see cref="IEntityTypeConfiguration{TEntity}"/> classes under Persistence/Configurations/&lt;Module&gt;/
/// and everything else (tenant filter, timestamps, concurrency token, enum-as-string, outbox) is applied by convention here.
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options, ITenantContext tenant, TimeProvider clock)
    : DbContext(options), IAppDb
{
    private static readonly MethodInfo TenantFilterMethod =
        typeof(AppDbContext).GetMethod(nameof(ApplyTenantFilter), BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>Read by the global query filter on every execution, so one cached model serves every tenant.</summary>
    public Guid? CurrentOrganizationId => tenant.OrganizationId;

    public async Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default)
    {
        if (Database.CurrentTransaction is not null)
        {
            return await work();
        }

        var strategy = Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await Database.BeginTransactionAsync(cancellationToken);
            var result = await work();
            await transaction.CommitAsync(cancellationToken);
            return result;
        });
    }

    public async Task LockForUpdateAsync<T>(Guid id, CancellationToken cancellationToken = default)
        where T : Entity
    {
        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockForUpdateAsync must run inside IAppDb.InTransactionAsync; a lock outside a transaction is released immediately.");
        }

        var entityType = Model.FindEntityType(typeof(T)) ?? throw new InvalidOperationException($"{typeof(T).Name} is not mapped.");
        var table = entityType.GetSchemaQualifiedTableName() ?? throw new InvalidOperationException($"{typeof(T).Name} has no table.");
        var quoted = string.Join('.', table.Split('.').Select(part => $"\"{part}\""));
        // Only an id is interpolated as a parameter; the table name comes from the model, never from input.
#pragma warning disable EF1002
        await Database.ExecuteSqlRawAsync($"SELECT 1 FROM {quoted} WHERE id = @p0 FOR UPDATE", [id], cancellationToken);
#pragma warning restore EF1002
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        PrepareSave();
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is DbUpdateException inner)
        {
            // With no retrying execution strategy, EF wraps errors it classifies as transient (deadlocks, serialization
            // failures) in "likely due to a transient failure". Callers and error mapping need the database error itself.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        PrepareSave();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.ComplexProperties<Money>();
        configurationBuilder.Properties<decimal>().HavePrecision(19, 4);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        foreach (var entityType in modelBuilder.Model.GetEntityTypes().ToList())
        {
            var clrType = entityType.ClrType;
            if (typeof(Entity).IsAssignableFrom(clrType))
            {
                var builder = modelBuilder.Entity(clrType);
                builder.Ignore(nameof(Entity.DomainEvents));
                builder.Property(nameof(Entity.Id)).ValueGeneratedNever();
                // PostgreSQL's system column xmin changes on every row update: a free optimistic-concurrency token.
                builder.Property(nameof(Entity.Version)).IsRowVersion().HasColumnName("xmin");
            }

            if (typeof(ITenantScoped).IsAssignableFrom(clrType) && entityType.BaseType is null)
            {
                TenantFilterMethod.MakeGenericMethod(clrType).Invoke(this, [modelBuilder]);
                modelBuilder.Entity(clrType).HasIndex(nameof(ITenantScoped.OrganizationId));
            }

            StoreEnumsAsStrings(entityType);
        }
    }

    private static void StoreEnumsAsStrings(IMutableTypeBase type)
    {
        foreach (var property in type.GetProperties())
        {
            var underlying = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            if (underlying.IsEnum)
            {
                // Strings survive enum reordering and are readable in SQL; the cost is a few bytes per row.
                property.SetProviderClrType(typeof(string));
                property.SetMaxLength(40);
            }

            if (property.DeclaringType.ClrType == typeof(Money) && property.Name == nameof(Money.Currency))
            {
                property.SetMaxLength(3);
            }
        }

        foreach (var complex in type.GetComplexProperties())
        {
            StoreEnumsAsStrings(complex.ComplexType);
        }
    }

    private void ApplyTenantFilter<T>(ModelBuilder modelBuilder)
        where T : class, ITenantScoped =>
        modelBuilder.Entity<T>().HasQueryFilter(e => e.OrganizationId == CurrentOrganizationId);

    private void PrepareSave()
    {
        var now = clock.GetUtcNow();
        var pinned = tenant.OrganizationId;

        foreach (var entry in ChangeTracker.Entries<ITenantScoped>())
        {
            if (entry.State is EntityState.Detached or EntityState.Unchanged)
            {
                continue;
            }

            // Defence in depth behind the query filter: a write can never land in, or touch, another tenant.
            if (entry.Entity.OrganizationId == Guid.Empty)
            {
                throw new InvalidOperationException($"{entry.Entity.GetType().Name} has no OrganizationId.");
            }

            if (pinned is { } organizationId && entry.Entity.OrganizationId != organizationId)
            {
                throw new InvalidOperationException($"Cross-tenant write blocked for {entry.Entity.GetType().Name}.");
            }
        }

        var position = 0;
        foreach (var entry in ChangeTracker.Entries<Entity>().ToList())
        {
            if (entry.State == EntityState.Added)
            {
                entry.Property(e => e.CreatedAt).CurrentValue = now;
                entry.Property(e => e.UpdatedAt).CurrentValue = now;
            }
            else if (entry.State == EntityState.Modified)
            {
                entry.Property(e => e.UpdatedAt).CurrentValue = now;
            }

            if (entry.Entity.DomainEvents.Count == 0)
            {
                continue;
            }

            Guid? eventOrganizationId = entry.Entity switch
            {
                ITenantScoped scoped => scoped.OrganizationId,
                Organization organization => organization.Id,
                _ => pinned,
            };
            foreach (var domainEvent in entry.Entity.DomainEvents)
            {
                var payload = JsonSerializer.Serialize(domainEvent, domainEvent.GetType(), OutboxJson.Options);
                Set<OutboxMessage>().Add(OutboxMessage.Create(eventOrganizationId, domainEvent.EventType, payload, now, position++));
            }

            entry.Entity.ClearDomainEvents();
        }
    }
}
