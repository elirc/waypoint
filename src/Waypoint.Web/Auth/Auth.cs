using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Identity;
using Waypoint.Domain.Identity;

namespace Waypoint.Web.Auth;

public static class WaypointClaims
{
    public const string UserId = "wp:user";
    public const string Organization = "wp:org";
    public const string OrganizationName = "wp:org_name";
    public const string Membership = "wp:membership";
    public const string Role = "wp:role";
    public const string Worker = "wp:worker";
    public const string Stamp = "wp:stamp";
    public const string PlatformAdmin = "wp:platform_admin";
    public const string ApiKey = "wp:api_key";
}

public static class Policies
{
    /// <summary>Any signed-in member who is not purely a self-service worker.</summary>
    public const string Staff = "staff";

    /// <summary>The signed-in user has a linked worker record (self-service portal).</summary>
    public const string WorkerPortal = "worker-portal";

    public const string PlatformAdmin = "platform-admin";
}

public static class AuthSchemes
{
    public const string Smart = "Smart";
    public const string ApiKey = "ApiKey";

    /// <summary>Bearer token → API key; anything else → session cookie.</summary>
    public static string Select(HttpContext context) =>
        context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? ApiKey
            : CookieAuthenticationDefaults.AuthenticationScheme;
}

/// <summary><see cref="ICurrentUser"/> over the request's ClaimsPrincipal. Outside a request (background jobs) it is simply unauthenticated.</summary>
public sealed class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true && Principal.HasClaim(c => c.Type == WaypointClaims.Organization);

    public Guid? UserId => Guid.TryParse(Principal?.FindFirstValue(WaypointClaims.UserId), out var id) ? id : null;

    public Guid OrganizationId => Guid.TryParse(Principal?.FindFirstValue(WaypointClaims.Organization), out var id) ? id : Guid.Empty;

    public OrgRole Role => Enum.TryParse<OrgRole>(Principal?.FindFirstValue(WaypointClaims.Role), out var role) ? role : OrgRole.Worker;

    public Guid? WorkerId => Guid.TryParse(Principal?.FindFirstValue(WaypointClaims.Worker), out var id) ? id : null;

    public string DisplayName => Principal?.FindFirstValue(ClaimTypes.Name) ?? "";

    public string Email => Principal?.FindFirstValue(ClaimTypes.Email) ?? "";

    public bool IsPlatformAdmin => Principal?.HasClaim(WaypointClaims.PlatformAdmin, "true") == true;
}

public static class SessionCookies
{
    private static readonly TimeSpan RevalidateEvery = TimeSpan.FromSeconds(30);

    public static void Configure(CookieAuthenticationOptions options, IHostEnvironment environment)
    {
        options.Cookie.Name = "waypoint.session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax; // Not sent on cross-site POSTs: the first line of CSRF defence.
        options.Cookie.SecurePolicy = environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/forbidden";
        options.Events.OnValidatePrincipal = ValidateAsync;
        // API callers get status codes, not HTML redirects.
        options.Events.OnRedirectToLogin = context => RedirectOrStatus(context, StatusCodes.Status401Unauthorized);
        options.Events.OnRedirectToAccessDenied = context => RedirectOrStatus(context, StatusCodes.Status403Forbidden);
    }

    public static Task SignInAsync(HttpContext context, SessionIdentity session)
    {
        List<Claim> claims =
        [
            new(WaypointClaims.UserId, session.UserId.ToString()),
            new(WaypointClaims.Organization, session.OrganizationId.ToString()),
            new(WaypointClaims.OrganizationName, session.OrganizationName),
            new(WaypointClaims.Membership, session.MembershipId.ToString()),
            new(WaypointClaims.Role, session.Role.ToString()),
            new(WaypointClaims.Stamp, session.SecurityStamp),
            new(ClaimTypes.Name, session.FullName),
            new(ClaimTypes.Email, session.Email),
        ];
        if (session.WorkerId is { } workerId)
        {
            claims.Add(new Claim(WaypointClaims.Worker, workerId.ToString()));
        }

        if (session.IsPlatformAdmin)
        {
            claims.Add(new Claim(WaypointClaims.PlatformAdmin, "true"));
        }

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        return context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    }

    /// <summary>
    /// A cookie is a cached copy of the membership. At most every 30 seconds we check it against the database,
    /// so a role change or removal takes effect quickly without a query on every request.
    /// </summary>
    private static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var membership = context.Principal?.FindFirstValue(WaypointClaims.Membership);
        var stamp = context.Principal?.FindFirstValue(WaypointClaims.Stamp);
        if (!Guid.TryParse(membership, out var membershipId) || stamp is null)
        {
            context.RejectPrincipal();
            return;
        }

        var cache = context.HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
        var cacheKey = $"session:{membershipId}:{stamp}";
        if (cache.TryGetValue(cacheKey, out _))
        {
            return;
        }

        var validator = context.HttpContext.RequestServices.GetRequiredService<SessionValidator>();
        if (await validator.IsCurrentAsync(membershipId, stamp, context.Principal!.HasClaim(WaypointClaims.PlatformAdmin, "true"), context.HttpContext.RequestAborted))
        {
            cache.Set(cacheKey, true, RevalidateEvery);
        }
        else
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    }

    private static Task RedirectOrStatus(RedirectContext<CookieAuthenticationOptions> context, int statusCode)
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = statusCode;
        }
        else
        {
            context.Response.Redirect(context.RedirectUri);
        }

        return Task.CompletedTask;
    }
}

/// <summary><c>Authorization: Bearer wp_live_…</c>. The key acts with its configured role inside its organization.</summary>
public sealed class ApiKeyAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ApiKeyAuthenticator authenticator)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var identity = await authenticator.AuthenticateAsync(header["Bearer ".Length..].Trim(), Context.RequestAborted);
        if (identity is null)
        {
            return AuthenticateResult.Fail("Invalid API key.");
        }

        Claim[] claims =
        [
            new(WaypointClaims.Organization, identity.OrganizationId.ToString()),
            new(WaypointClaims.Role, identity.Role.ToString()),
            new(WaypointClaims.ApiKey, identity.ApiKeyId.ToString()),
            new(ClaimTypes.Name, $"API key: {identity.Name}"),
        ];
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}

/// <summary>
/// Turns <c>[Authorize(Policy = "perm:workers.manage")]</c> into a role-permission check without registering
/// one policy per permission. Pages use this to hide themselves; use cases still call Require() — never rely on the page alone.
/// </summary>
public sealed class PermissionPolicyProvider(IOptions<AuthorizationOptions> options) : DefaultAuthorizationPolicyProvider(options)
{
    public override async Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (policyName.StartsWith(Permissions.Policy, StringComparison.Ordinal))
        {
            // "perm:a|b" means "a OR b".
            var permissions = policyName[Permissions.Policy.Length..].Split('|');
            return Build(user => RoleOf(user) is { } role && permissions.Any(p => Permissions.PlatformOperated.Contains(p)
                ? user.HasClaim(WaypointClaims.PlatformAdmin, "true")
                : Permissions.Has(role, p)));
        }

        return policyName switch
        {
            Policies.Staff => Build(user => RoleOf(user) is { } role && role != OrgRole.Worker),
            Policies.WorkerPortal => Build(user => user.HasClaim(c => c.Type == WaypointClaims.Worker)),
            Policies.PlatformAdmin => Build(user => user.HasClaim(WaypointClaims.PlatformAdmin, "true")),
            _ => await base.GetPolicyAsync(policyName),
        };
    }

    private static AuthorizationPolicy Build(Func<ClaimsPrincipal, bool> predicate) =>
        new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(context => predicate(context.User)).Build();

    private static OrgRole? RoleOf(ClaimsPrincipal user) =>
        user.HasClaim(c => c.Type == WaypointClaims.Organization) && Enum.TryParse<OrgRole>(user.FindFirstValue(WaypointClaims.Role), out var role) ? role : null;
}
