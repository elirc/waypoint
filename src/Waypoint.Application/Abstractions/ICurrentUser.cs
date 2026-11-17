using Waypoint.Application.Common;
using Waypoint.Domain.Identity;

namespace Waypoint.Application.Abstractions;

/// <summary>Who is making this request. Backed by the auth cookie or an API key.</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }

    /// <summary>Null for API keys.</summary>
    Guid? UserId { get; }

    Guid OrganizationId { get; }

    OrgRole Role { get; }

    /// <summary>The worker record linked to this login, if the user is an employee/contractor of the organization.</summary>
    Guid? WorkerId { get; }

    string DisplayName { get; }

    string Email { get; }

    bool IsPlatformAdmin { get; }
}

public static class CurrentUserExtensions
{
    public static bool Can(this ICurrentUser user, string permission) =>
        user.IsAuthenticated && (Permissions.PlatformOperated.Contains(permission) ? user.IsPlatformAdmin : Permissions.Has(user.Role, permission));

    /// <summary>Throws <see cref="ForbiddenException"/> unless the user holds <paramref name="permission"/>. First line of most use cases.</summary>
    public static void Require(this ICurrentUser user, string permission)
    {
        if (!user.Can(permission))
        {
            throw new ForbiddenException($"This action needs the '{permission}' permission.");
        }
    }

    /// <summary>Throws unless the user holds at least one of the permissions.</summary>
    public static void RequireAny(this ICurrentUser user, params string[] permissions)
    {
        if (!permissions.Any(user.Can))
        {
            throw new ForbiddenException("You do not have access to this action.");
        }
    }

    /// <summary>For self-service use cases: the caller must be a worker of the organization.</summary>
    public static Guid RequireWorkerId(this ICurrentUser user) =>
        user.IsAuthenticated && user.WorkerId is { } id
            ? id
            : throw new ForbiddenException("This page is for employees and contractors of the organization.");

    public static Guid RequireUserId(this ICurrentUser user) =>
        user.UserId ?? throw new ForbiddenException("This action needs an interactive user, not an API key.");

    /// <summary>True if the user may act on <paramref name="workerId"/>'s data: it is their own record, or they hold the permission.</summary>
    public static bool IsSelfOrCan(this ICurrentUser user, Guid workerId, string permission) =>
        user.WorkerId == workerId || user.Can(permission);
}
