using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Platform;

public sealed class Notifier(IAppDb db, ITenantContext tenant) : INotifier, IScoped
{
    public Task NotifyUserAsync(Guid userId, string title, string body, string? link = null, CancellationToken ct = default)
    {
        if (tenant.OrganizationId is { } organizationId)
        {
            db.Set<Notification>().Add(Notification.Create(organizationId, userId, title, body, link));
        }

        return Task.CompletedTask;
    }

    public async Task NotifyWorkerAsync(Guid workerId, string title, string body, string? link = null, CancellationToken ct = default)
    {
        var userId = await db.Set<Worker>().Where(w => w.Id == workerId).Select(w => w.UserId).FirstOrDefaultAsync(ct);
        if (userId is { } id)
        {
            await NotifyUserAsync(id, title, body, link, ct);
        }
    }

    public async Task NotifyPermissionAsync(string permission, string title, string body, string? link = null, CancellationToken ct = default)
    {
        if (tenant.OrganizationId is not { } organizationId)
        {
            return;
        }

        var roles = Enum.GetValues<OrgRole>().Where(r => Permissions.Has(r, permission)).ToList();
        var userIds = await db.Set<Membership>()
            .Where(m => m.OrganizationId == organizationId && roles.Contains(m.Role))
            .Select(m => m.UserId)
            .ToListAsync(ct);
        foreach (var userId in userIds)
        {
            db.Set<Notification>().Add(Notification.Create(organizationId, userId, title, body, link));
        }
    }
}

public sealed class AuditLog(IAppDb db, ITenantContext tenant, ICurrentUser user, TimeProvider clock) : IAuditLog, IScoped
{
    public void Record(string action, string entityType, Guid entityId, string summary, object? data = null)
    {
        var organizationId = tenant.OrganizationId
            ?? throw new InvalidOperationException("Audit entries need a tenant. Pin one with ITenantContext.Use in background work.");
        var actorName = user.IsAuthenticated ? user.DisplayName : "system";
        var json = data is null ? null : JsonSerializer.Serialize(data, OutboxJson.Options);
        db.Set<AuditEntry>().Add(AuditEntry.Create(
            organizationId, user.IsAuthenticated ? user.UserId : null, actorName, action, entityType, entityId, summary, json, clock.GetUtcNow()));
    }
}
