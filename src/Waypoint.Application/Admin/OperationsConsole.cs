using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Admin;

public sealed record OrganizationOverviewDto(Guid Id, string Name, string CountryCode, string BillingCurrency, DateTimeOffset CreatedAt, int Members, int ActiveWorkers, int TotalWorkers);

public sealed record OutboxHealthDto(int Pending, int Retrying, int DeadLetters, DateTimeOffset? OldestPendingAt, int ProcessedLast24Hours);

public sealed record DeadLetterDto(Guid Id, Guid? OrganizationId, string OrganizationName, string EventType, int Attempts, string? LastError, DateTimeOffset OccurredAt);

public sealed record OperationsConsoleDto(PagedResult<OrganizationOverviewDto> Organizations, OutboxHealthDto Outbox, PagedResult<DeadLetterDto> DeadLetters);

/// <summary>
/// The platform operator's view ACROSS tenants — the one place in the product where that is legitimate.
/// It is kept safe by being narrow rather than by being clever:
///  • only platform admins (a flag on the user, re-checked here, not just on the page);
///  • it never bypasses the tenant filter. Organizations and outbox messages are not tenant-scoped, and the one
///    tenant-scoped fact it shows (headcount) is read by pinning the tenant to one organization at a time;
///  • it returns counts and operational metadata only — no worker names, pay or documents;
///  • looking and acting are both written to the audit log.
/// </summary>
public sealed class OperationsConsole(IAppDb db, ICurrentUser currentUser, ITenantContext tenant, IAuditLog audit, TimeProvider clock) : IUseCase
{
    private static readonly TimeSpan ViewAuditInterval = TimeSpan.FromMinutes(15);

    public async Task<OperationsConsoleDto> OverviewAsync(PageRequest organizationsPage, PageRequest deadLettersPage, CancellationToken ct)
    {
        RequirePlatformAdmin();
        var now = clock.GetUtcNow();

        var organizations = await db.Set<Organization>().OrderBy(o => o.Name).ThenBy(o => o.Id)
            .Select(o => new { o.Id, o.Name, o.CountryCode, o.BillingCurrency, o.CreatedAt })
            .ToPagedAsync(organizationsPage, ct);
        var ids = organizations.Items.Select(o => o.Id).ToList();
        var members = await db.Set<Membership>().Where(m => ids.Contains(m.OrganizationId))
            .GroupBy(m => m.OrganizationId).Select(g => new { OrganizationId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.OrganizationId, x => x.Count, ct);

        var overview = new List<OrganizationOverviewDto>();
        foreach (var organization in organizations.Items)
        {
            // One organization at a time, through the normal tenant filter. Slower than a single cross-tenant
            // GROUP BY, but there is no code path here that could ever return another tenant's rows by mistake.
            using var pin = tenant.Use(organization.Id);
            var active = await db.Set<Worker>().CountAsync(w => w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding, ct);
            var total = await db.Set<Worker>().CountAsync(ct);
            overview.Add(new OrganizationOverviewDto(organization.Id, organization.Name, organization.CountryCode, organization.BillingCurrency, organization.CreatedAt,
                members.GetValueOrDefault(organization.Id), active, total));
        }

        var unprocessed = db.Set<OutboxMessage>().Where(m => m.ProcessedAt == null);
        var dead = await unprocessed.CountAsync(m => m.Attempts >= OutboxMessage.MaxAttempts, ct);
        var retrying = await unprocessed.CountAsync(m => m.Attempts > 0 && m.Attempts < OutboxMessage.MaxAttempts, ct);
        var pending = await unprocessed.CountAsync(m => m.Attempts == 0, ct);
        var oldest = await unprocessed.Where(m => m.Attempts < OutboxMessage.MaxAttempts).OrderBy(m => m.OccurredAt).Select(m => (DateTimeOffset?)m.OccurredAt).FirstOrDefaultAsync(ct);
        var since = now.AddHours(-24);
        var processed = await db.Set<OutboxMessage>().CountAsync(m => m.ProcessedAt != null && m.ProcessedAt >= since, ct);

        var deadLetters = await unprocessed.Where(m => m.Attempts >= OutboxMessage.MaxAttempts)
            .OrderBy(m => m.OccurredAt).ThenBy(m => m.Id)
            .Select(m => new { m.Id, m.OrganizationId, m.EventType, m.Attempts, m.LastError, m.OccurredAt })
            .ToPagedAsync(deadLettersPage, ct);
        var deadOrganizationIds = deadLetters.Items.Where(m => m.OrganizationId != null).Select(m => m.OrganizationId!.Value).Distinct().ToList();
        var names = await db.Set<Organization>().Where(o => deadOrganizationIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Name, ct);

        await RecordViewAsync(now, ct);
        return new OperationsConsoleDto(
            new PagedResult<OrganizationOverviewDto>(overview, organizations.Page, organizations.PageSize, organizations.TotalCount),
            new OutboxHealthDto(pending, retrying, dead, oldest, processed),
            new PagedResult<DeadLetterDto>(
                deadLetters.Items.Select(m => new DeadLetterDto(m.Id, m.OrganizationId, m.OrganizationId is { } id && names.TryGetValue(id, out var name) ? name : "—", m.EventType, m.Attempts, m.LastError, m.OccurredAt)).ToList(),
                deadLetters.Page, deadLetters.PageSize, deadLetters.TotalCount));
    }

    /// <summary>Gives a dead letter a fresh set of attempts. The affected organization's own audit trail records who did it.</summary>
    public async Task RetryDeadLetterAsync(Guid messageId, CancellationToken ct)
    {
        RequirePlatformAdmin();
        var message = await db.Set<OutboxMessage>().FirstOrDefaultAsync(m => m.Id == messageId, ct) ?? throw new NotFoundException("Outbox message");
        message.Requeue(clock.GetUtcNow());

        // The entry belongs in the trail of the organization whose event it is, so its admins can see the intervention.
        using var pin = tenant.Use(message.OrganizationId ?? currentUser.OrganizationId);
        audit.Record("outbox.dead_letter_retried", nameof(OutboxMessage), message.Id, $"Platform operations retried the failed event {message.EventType} (last error: {Shorten(message.LastError)})");
        await db.SaveChangesAsync(ct);
    }

    private void RequirePlatformAdmin()
    {
        if (!currentUser.IsAuthenticated || !currentUser.IsPlatformAdmin)
        {
            throw new ForbiddenException("The operations console is for Waypoint platform administrators.");
        }
    }

    /// <summary>Cross-tenant reads are audited too — but at most once per quarter-hour per operator, so paging does not flood the log.</summary>
    private async Task RecordViewAsync(DateTimeOffset now, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var since = now - ViewAuditInterval;
        var recent = await db.Set<AuditEntry>().AnyAsync(a => a.Action == "admin.console_viewed" && a.ActorUserId == userId && a.OccurredAt >= since, ct);
        if (recent)
        {
            return;
        }

        audit.Record("admin.console_viewed", "OperationsConsole", currentUser.OrganizationId, "Viewed the cross-organization operations console");
        await db.SaveChangesAsync(ct);
    }

    private static string Shorten(string? text) => text is null ? "none" : text.Length > 200 ? text[..200] + "…" : text;
}
