using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;

namespace Waypoint.Web.Infrastructure;

/// <summary>Baseline browser hardening. Tight CSP is possible because the UI ships no inline scripts.</summary>
public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    private const string Csp =
        "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self'; " +
        "connect-src 'self' ws: wss:; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; object-src 'none'";

    public Task InvokeAsync(HttpContext context)
    {
        // Applied as the response starts, so these values win over anything the framework added on the way
        // (antiforgery, for example, sets a weaker X-Frame-Options: SAMEORIGIN on pages with forms).
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            headers.ContentSecurityPolicy = Csp;
            return Task.CompletedTask;
        });
        return next(context);
    }
}

/// <summary>
/// One-shot success message that survives a redirect (Post/Redirect/Get). Set it before navigating;
/// the next page load shows it once. Stored in a short-lived, HttpOnly cookie — never put sensitive data in it.
/// </summary>
public sealed class Flash(IHttpContextAccessor accessor)
{
    public const string CookieName = "waypoint.flash";
    public const string ItemKey = "waypoint.flash";

    public void Set(string message)
    {
        var context = accessor.HttpContext;
        if (context is null || context.Response.HasStarted)
        {
            return;
        }

        context.Response.Cookies.Append(CookieName, Uri.EscapeDataString(message.Length > 300 ? message[..300] : message), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
            MaxAge = TimeSpan.FromMinutes(1),
            IsEssential = true,
            Path = "/",
        });
    }

    /// <summary>The message carried into this request, if any (already removed from the browser by the middleware).</summary>
    public string? Current => accessor.HttpContext?.Items[ItemKey] as string;
}

public sealed class FlashMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        // Only consume on page GETs: assets, API calls and form posts must not swallow the message.
        if (HttpMethods.IsGet(context.Request.Method)
            && context.Request.Cookies.TryGetValue(Flash.CookieName, out var value)
            && !context.Request.Path.StartsWithSegments("/api")
            && !context.Request.Path.StartsWithSegments("/_framework")
            && !Path.HasExtension(context.Request.Path.Value))
        {
            context.Items[Flash.ItemKey] = Uri.UnescapeDataString(value);
            context.Response.Cookies.Delete(Flash.CookieName, new CookieOptions { Path = "/" });
        }

        return next(context);
    }
}

/// <summary>
/// Translates expected failures into RFC 9457 problem responses for the JSON API.
/// Page requests fall through to the /error page (pages catch AppException themselves via AppPage).
/// </summary>
public sealed class AppExceptionHandler(ILogger<AppExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        // By the time handlers run, the middleware has already rewritten Request.Path to the error page;
        // the path the client actually asked for lives on the exception feature.
        var originalPath = httpContext.Features.Get<IExceptionHandlerPathFeature>()?.Path ?? httpContext.Request.Path.Value ?? "";
        if (!originalPath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var (status, title, code) = exception switch
        {
            ValidationException => (StatusCodes.Status400BadRequest, "Validation failed", "validation_failed"),
            BadHttpRequestException => (StatusCodes.Status400BadRequest, "Bad request", "bad_request"),
            NotFoundException => (StatusCodes.Status404NotFound, "Not found", "not_found"),
            ForbiddenException => (StatusCodes.Status403Forbidden, "Forbidden", "forbidden"),
            ConflictException => (StatusCodes.Status409Conflict, "Conflict", "conflict"),
            DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "Conflict", "stale_version"),
            _ when DatabaseRaces.IsLostRace(exception) => (StatusCodes.Status409Conflict, "Conflict", "conflict"),
            DomainException domain => (StatusCodes.Status422UnprocessableEntity, "Business rule violated", domain.Code),
            _ => (StatusCodes.Status500InternalServerError, "Unexpected error", "unexpected"),
        };

        if (status == StatusCodes.Status500InternalServerError)
        {
            logger.LogError(exception, "Unhandled API exception");
        }

        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            // Never leak internals: only messages of expected exception types are user-safe.
            Detail = status == StatusCodes.Status500InternalServerError ? "Something went wrong on our side."
                : exception is DbUpdateConcurrencyException ? "The record was changed by someone else. Fetch it again and retry."
                : DatabaseRaces.IsLostRace(exception) ? DatabaseRaces.Message
                : exception.Message,
            Type = $"https://waypoint.example/problems/{code}",
        };
        problem.Extensions["code"] = code;
        if (exception is ValidationException validation)
        {
            problem.Extensions["errors"] = validation.Errors;
        }

        problem.Extensions["traceId"] = System.Diagnostics.Activity.Current?.Id ?? httpContext.TraceIdentifier;
        httpContext.Response.StatusCode = status;
        // Written directly rather than through IProblemDetailsService: that service declines to write when the
        // client's Accept header does not list JSON, which would turn a clean 403 into a generic 500.
        await httpContext.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken);
        return true;
    }
}
