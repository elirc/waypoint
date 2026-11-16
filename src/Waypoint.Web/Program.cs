using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Waypoint.Application.Abstractions;
using Waypoint.Infrastructure;
using Waypoint.Infrastructure.Persistence;
using Waypoint.Infrastructure.Seeding;
using Waypoint.Web.Api;
using Waypoint.Web.Auth;
using Waypoint.Web.Components;
using Waypoint.Web.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// ── Services ────────────────────────────────────────────────────────────────
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache();

// Cookies and antiforgery tokens are encrypted with data-protection keys. By default they live in memory or a
// per-machine folder, so every restart or second instance would sign everyone out. Point this at shared storage.
if (builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } keysPath)
{
    builder.Services.AddDataProtection()
        .SetApplicationName("Waypoint")
        .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}

builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();
builder.Services.AddScoped<Flash>();
builder.Services.AddInfrastructure(builder.Configuration, typeof(Program).Assembly);

builder.Services
    .AddAuthentication(AuthSchemes.Smart)
    .AddPolicyScheme(AuthSchemes.Smart, null, options => options.ForwardDefaultSelector = AuthSchemes.Select)
    .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options => SessionCookies.Configure(options, builder.Environment))
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(AuthSchemes.ApiKey, null);
builder.Services.AddAuthorization();
builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();

builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    // Enums travel as names ("HrManager"), never as numbers that silently change meaning when an enum is reordered.
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});
builder.Services.AddExceptionHandler<AppExceptionHandler>();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("database", tags: ["ready"]);
builder.Services.AddResponseCompression(options => options.EnableForHttps = true);

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    // Behind a reverse proxy / load balancer the real scheme and client IP arrive in X-Forwarded-* headers.
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(RateLimits.Partition);
});

var app = builder.Build();

// ── One-off commands: `dotnet Waypoint.Web.dll migrate` / `seed-demo` (run as a release step, then exit) ──
if (args.Contains("migrate") || args.Contains("seed-demo"))
{
    await using var scope = app.Services.CreateAsyncScope();
    var initializer = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
    await initializer.MigrateAsync(CancellationToken.None);
    if (args.Contains("seed-demo"))
    {
        await initializer.SeedDemoAsync(CancellationToken.None);
    }

    return;
}

if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await using var scope = app.Services.CreateAsyncScope();
    var initializer = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
    await initializer.MigrateAsync(CancellationToken.None);
    if (app.Configuration.GetValue<bool>("Database:SeedDemoOnStartup"))
    {
        await initializer.SeedDemoAsync(CancellationToken.None);
    }
}

// ── Pipeline (order matters) ────────────────────────────────────────────────
app.UseForwardedHeaders();
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    ExceptionHandlingPath = "/error",
    CreateScopeForErrors = true,
    AllowStatusCode404Response = true, // the API handler legitimately answers 404 for NotFoundException
});
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    app.UseResponseCompression();
}

app.UseMiddleware<SecurityHeadersMiddleware>();
// Empty error responses: pages get the friendly not-found page, the API gets problem+json.
app.UseWhen(context => !IsApi(context), branch => branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));
app.UseWhen(IsApi, branch => branch.UseStatusCodePages());
app.UseHttpsRedirection();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.UseMiddleware<FlashMiddleware>();

app.MapStaticAssets();
app.MapHealthChecks("/health/live", new() { Predicate = _ => false }).AllowAnonymous().DisableRateLimiting();
app.MapHealthChecks("/health/ready", new() { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous().DisableRateLimiting();
app.MapOpenApi("/openapi/{documentName}.json").RequireAuthorization();
app.MapWaypointEndpoints();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

static bool IsApi(HttpContext context) => context.Request.Path.StartsWithSegments("/api");

/// <summary>Exposed so integration tests can boot the real pipeline with WebApplicationFactory.</summary>
public partial class Program;

internal static class RateLimits
{
    private static readonly string[] SensitivePosts = ["/login", "/register", "/accept-invite"];

    /// <summary>
    /// Credential endpoints: 10 attempts a minute per IP (slows password guessing; account lockout handles the rest).
    /// API: 300 requests a minute per credential. Ordinary page views are not limited here — that is the proxy's job.
    /// </summary>
    public static RateLimitPartition<string> Partition(HttpContext context)
    {
        var path = context.Request.Path;
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (HttpMethods.IsPost(context.Request.Method) && SensitivePosts.Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase)))
        {
            return RateLimitPartition.GetFixedWindowLimiter($"auth:{ip}", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = context.RequestServices.GetRequiredService<IConfiguration>().GetValue("RateLimits:AuthPerMinute", 10),
                Window = TimeSpan.FromMinutes(1),
            });
        }

        if (path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            var credential = context.Request.Headers.Authorization.ToString() is { Length: > 0 } header
                ? Waypoint.Application.Common.Tokens.Hash(header)
                : ip;
            return RateLimitPartition.GetTokenBucketLimiter($"api:{credential}", _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 300,
                TokensPerPeriod = 300,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                AutoReplenishment = true,
            });
        }

        return RateLimitPartition.GetNoLimiter("none");
    }
}
