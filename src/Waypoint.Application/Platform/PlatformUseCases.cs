using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Platform;

public sealed record NotificationDto(Guid Id, string Title, string Body, string? Link, DateTimeOffset CreatedAt, bool IsRead);

public sealed class MyNotifications(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<PagedResult<NotificationDto>> ListAsync(PageRequest page, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        return await db.Set<Notification>()
            .Where(n => n.UserId == userId)
            .OrderByDescending(n => n.CreatedAt).ThenBy(n => n.Id)
            .Select(n => new NotificationDto(n.Id, n.Title, n.Body, n.Link, n.CreatedAt, n.ReadAt != null))
            .ToPagedAsync(page, ct);
    }

    public async Task<int> CountUnreadAsync(CancellationToken ct)
    {
        if (currentUser.UserId is not { } userId)
        {
            return 0;
        }

        return await db.Set<Notification>().CountAsync(n => n.UserId == userId && n.ReadAt == null, ct);
    }

    public async Task MarkAllReadAsync(CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var now = clock.GetUtcNow();
        var unread = await db.Set<Notification>().Where(n => n.UserId == userId && n.ReadAt == null).ToListAsync(ct);
        unread.ForEach(n => n.MarkRead(now));
        await db.SaveChangesAsync(ct);
    }
}

public sealed record DashboardDto(IReadOnlyList<DashboardStat> Stats, IReadOnlyList<DashboardAction> Actions);

/// <summary>Asks every module for its dashboard contribution. One slow or failing module must not blank the whole page.</summary>
public sealed class GetDashboard(IEnumerable<IDashboardContributor> contributors, ILogger<GetDashboard> logger) : IUseCase
{
    public async Task<DashboardDto> Handle(DashboardAudience audience, CancellationToken ct)
    {
        var stats = new List<DashboardStat>();
        var actions = new List<DashboardAction>();
        foreach (var contributor in contributors)
        {
            try
            {
                // Sequential on purpose: contributors share one scoped DbContext, which is not thread-safe.
                var contribution = await contributor.GetAsync(audience, ct);
                stats.AddRange(contribution.Stats);
                actions.AddRange(contribution.Actions.Where(a => a.Count > 0));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Dashboard contributor {Contributor} failed", contributor.GetType().Name);
            }
        }

        return new DashboardDto(
            stats.OrderBy(s => s.Order).ThenBy(s => s.Label, StringComparer.Ordinal).ToList(),
            actions.OrderBy(a => a.Order).ThenBy(a => a.Title, StringComparer.Ordinal).ToList());
    }
}

public sealed record FileDownload(string FileName, string ContentType, Stream Content);

/// <summary>
/// The only way file bytes leave the system. Access = same organization (tenant filter) AND
/// (the caller is the file's owner worker OR holds the file's required permission).
/// </summary>
public sealed class DownloadFile(IAppDb db, ICurrentUser currentUser, IFileStorage storage) : IUseCase
{
    public async Task<FileDownload> Handle(Guid fileId, CancellationToken ct)
    {
        var file = await db.Set<StoredFile>().FirstOrDefaultAsync(f => f.Id == fileId, ct) ?? throw new NotFoundException("File");
        var isOwner = file.OwnerWorkerId is { } owner && currentUser.WorkerId == owner;
        if (!isOwner && !currentUser.Can(file.RequiredPermission))
        {
            // 404, not 403: do not confirm that the id exists.
            throw new NotFoundException("File");
        }

        // A people manager holds approval permissions (e.g. expenses.approve) only for their direct reports, so a
        // file belonging to a worker must belong to one of THEIR reports — not to anyone in the organization.
        if (!isOwner && currentUser.Role == OrgRole.PeopleManager && file.OwnerWorkerId is { } workerId)
        {
            var managerWorkerId = currentUser.WorkerId;
            var isDirectReport = managerWorkerId is not null
                && await db.Set<Worker>().AnyAsync(w => w.Id == workerId && w.ManagerWorkerId == managerWorkerId, ct);
            if (!isDirectReport)
            {
                throw new NotFoundException("File");
            }
        }

        return new FileDownload(file.FileName, file.ContentType, await storage.OpenReadAsync(file, ct));
    }
}
