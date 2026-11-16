using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Application.Identity;
using Waypoint.Application.Platform;
using Waypoint.Web.Auth;

namespace Waypoint.Web.Api;

/// <summary>
/// A module's slice of the JSON API. Implement it (public parameterless constructor) anywhere in the Web project;
/// it is discovered by reflection and mapped under <c>/api/v1</c>, already requiring authentication.
/// Endpoints stay thin: bind → call one use case → return its DTO. Authorization lives in the use case.
/// </summary>
public interface IEndpointModule
{
    void Map(RouteGroupBuilder api);
}

public static class EndpointMapping
{
    public static void MapWaypointEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").RequireAuthorization();
        foreach (var type in typeof(EndpointMapping).Assembly.GetTypes()
                     .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IEndpointModule).IsAssignableFrom(t))
                     .OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            ((IEndpointModule)Activator.CreateInstance(type)!).Map(api);
        }

        // Unknown API routes get a JSON 404 instead of the HTML not-found page.
        app.Map("/api/{**rest}", () => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found"));

        // Browser-only endpoints (cookie + antiforgery), outside the versioned API.
        app.MapPost("/auth/logout", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid or missing antiforgery token.");
            }

            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.LocalRedirect("/login");
        }).DisableAntiforgery(); // validated explicitly above (these endpoints bind no form model)

        app.MapPost("/auth/switch-organization/{organizationId:guid}", async (Guid organizationId, HttpContext context, IAntiforgery antiforgery, SwitchOrganization useCase, CancellationToken ct) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid or missing antiforgery token.");
            }

            var session = await useCase.Handle(organizationId, ct);
            await SessionCookies.SignInAsync(context, session);
            return Results.LocalRedirect("/");
        }).RequireAuthorization().DisableAntiforgery();

        app.MapGet("/files/{fileId:guid}", async (Guid fileId, DownloadFile useCase, CancellationToken ct) =>
        {
            try
            {
                var file = await useCase.Handle(fileId, ct);
                // Always an attachment: user-uploaded content is never rendered inline on our origin.
                return Results.File(file.Content, file.ContentType, file.FileName);
            }
            catch (NotFoundException)
            {
                return Results.NotFound();
            }
        }).RequireAuthorization();
    }
}

public sealed class FoundationEndpoints : IEndpointModule
{
    public void Map(RouteGroupBuilder api)
    {
        api.MapGet("/me", (ICurrentUser user) => Results.Ok(new
        {
            userId = user.UserId,
            organizationId = user.OrganizationId,
            role = user.Role.ToString(),
            workerId = user.WorkerId,
            name = user.DisplayName,
            permissions = Domain.Identity.Permissions.For(user.Role).Order(StringComparer.Ordinal),
        })).WithTags("Identity").WithSummary("The caller's identity and permissions.");

        api.MapGet("/organization", (OrganizationSettings useCase, CancellationToken ct) => useCase.GetAsync(ct))
            .WithTags("Organization");

        var team = api.MapGroup("/team").WithTags("Team");
        team.MapGet("/", (ListTeam useCase, CancellationToken ct) => useCase.Handle(ct));
        team.MapPost("/invitations", async (InviteMemberCommand command, InviteMember useCase, CancellationToken ct) =>
        {
            var created = await useCase.Handle(command, ct);
            return Results.Created($"/api/v1/team/invitations/{created.InvitationId}", created);
        });
        team.MapDelete("/invitations/{invitationId:guid}", async (Guid invitationId, RevokeInvitation useCase, CancellationToken ct) =>
        {
            await useCase.Handle(invitationId, ct);
            return Results.NoContent();
        });

        api.MapGet("/notifications", (int? page, int? pageSize, MyNotifications useCase, CancellationToken ct) =>
            useCase.ListAsync(new PageRequest(page ?? 1, pageSize ?? 25), ct)).WithTags("Notifications");
    }
}
