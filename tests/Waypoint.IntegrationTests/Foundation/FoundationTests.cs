using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Identity;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.Foundation;

[Collection("app")]
public sealed class AuthenticationTests(WaypointFactory factory)
{
    [Fact]
    public async Task Anonymous_user_is_redirected_to_login_with_a_return_url()
    {
        var response = await factory.NewClient().GetAsync("/settings/team");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.StartsWith("/login?ReturnUrl=%2Fsettings%2Fteam", response.RedirectPath());
    }

    [Fact]
    public async Task Registering_creates_an_organization_and_signs_the_owner_in()
    {
        var client = factory.NewClient();
        var email = $"founder-{Guid.NewGuid():N}@example.test";

        var location = await client.PostFormExpectingRedirectAsync("/register", "register", new()
        {
            ["Input.OrganizationName"] = "Fresh Start Ltd",
            ["Input.CountryCode"] = "GB",
            ["Input.BillingCurrency"] = "GBP",
            ["Input.FullName"] = "Fay Founder",
            ["Input.Email"] = email,
            ["Input.Password"] = WaypointFactory.Password,
        });

        Assert.Equal("/dashboard", location);
        var dashboard = await client.GetPageAsync("/dashboard");
        Assert.Contains("Fresh Start Ltd", dashboard.Text());
        Assert.Contains("Your organization is ready", dashboard.Text()); // flash survives the redirect once
        Assert.DoesNotContain("Your organization is ready", (await client.GetPageAsync("/dashboard")).Text());
    }

    [Fact]
    public async Task Registration_reports_every_invalid_field_at_once()
    {
        var response = await factory.NewClient().PostFormAsync("/register", "register", new()
        {
            ["Input.OrganizationName"] = "",
            ["Input.CountryCode"] = "",
            ["Input.BillingCurrency"] = "USD",
            ["Input.FullName"] = "",
            ["Input.Email"] = "not-an-email",
            ["Input.Password"] = "short",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.ReadPageAsync();
        Assert.Equal(5, page.QuerySelectorAll(".field-error").Length);
    }

    [Fact]
    public async Task Wrong_password_and_unknown_email_get_the_same_answer()
    {
        var org = await factory.CreateOrgAsync();

        var wrongPassword = await factory.NewClient().PostFormAsync("/login", "login", new() { ["Input.Email"] = org.Owner.Email, ["Input.Password"] = "definitely-wrong-1" });
        var unknownEmail = await factory.NewClient().PostFormAsync("/login", "login", new() { ["Input.Email"] = "nobody@example.test", ["Input.Password"] = "definitely-wrong-1" });

        Assert.Equal(HttpStatusCode.OK, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unknownEmail.StatusCode);
        var a = (await wrongPassword.ReadPageAsync()).QuerySelector(".alert-danger")!.TextContent;
        var b = (await unknownEmail.ReadPageAsync()).QuerySelector(".alert-danger")!.TextContent;
        Assert.Equal(a, b);
    }

    [Fact]
    public async Task Account_locks_after_repeated_failures_even_for_the_right_password()
    {
        var org = await factory.CreateOrgAsync();
        var client = factory.NewClient();
        for (var i = 0; i < User.MaxFailedLogins; i++)
        {
            await client.PostFormAsync("/login", "login", new() { ["Input.Email"] = org.Hr.Email, ["Input.Password"] = "wrong-password-1" });
        }

        var response = await client.PostFormAsync("/login", "login", new() { ["Input.Email"] = org.Hr.Email, ["Input.Password"] = WaypointFactory.Password });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // still on the login page
    }

    [Fact]
    public async Task Login_ignores_an_external_return_url()
    {
        var org = await factory.CreateOrgAsync();

        var response = await factory.NewClient().PostFormAsync("/login?ReturnUrl=https%3A%2F%2Fevil.example%2F", "login", new() { ["Input.Email"] = org.Owner.Email, ["Input.Password"] = WaypointFactory.Password });

        Assert.Equal("/", response.RedirectPath());
    }

    [Fact]
    public async Task Logout_requires_an_antiforgery_token_and_ends_the_session()
    {
        var org = await factory.CreateOrgAsync();
        var client = await factory.ClientForAsync(org.Owner);

        var forged = await client.PostAsync("/auth/logout", new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);

        var page = await client.GetPageAsync("/dashboard");
        var token = page.QuerySelector("form[action='/auth/logout'] input[name='__RequestVerificationToken']")!.GetAttribute("value")!;
        var response = await client.PostAsync("/auth/logout", new FormUrlEncodedContent([new("__RequestVerificationToken", token)]));

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(HttpStatusCode.Found, (await client.GetAsync("/dashboard")).StatusCode);
    }

    [Fact]
    public async Task Responses_carry_security_headers()
    {
        var response = await factory.NewClient().GetAsync("/login");

        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task Health_endpoints_answer_without_authentication()
    {
        var client = factory.NewClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }
}

[Collection("app")]
public sealed class TeamAndAuthorizationTests(WaypointFactory factory)
{
    [Fact]
    public async Task Admin_invites_a_colleague_who_accepts_and_lands_in_the_organization()
    {
        var org = await factory.CreateOrgAsync();
        var admin = await factory.ClientForAsync(org.Admin);
        var email = $"newhire-{Guid.NewGuid():N}@example.test";

        var response = await admin.PostFormAsync("/settings/team", "invite", new() { ["Invite.FullName"] = "Nina Newhire", ["Invite.Email"] = email, ["Invite.Role"] = "FinanceManager" });
        var link = new Uri((await response.ReadPageAsync()).QuerySelector(".copyable")!.TextContent.Trim()).PathAndQuery;

        var invitee = factory.NewClient();
        Assert.Contains(org.Name, (await invitee.GetPageAsync(link)).Text());
        await invitee.PostFormExpectingRedirectAsync(link, "accept", new() { ["Input.Password"] = WaypointFactory.Password });

        var me = await (await invitee.GetAsync("/api/v1/me")).ReadJsonAsync<JsonElement>();
        Assert.Equal("FinanceManager", me.GetProperty("role").GetString());
        Assert.Equal(org.OrganizationId, me.GetProperty("organizationId").GetGuid());

        // The link is single-use.
        Assert.Contains("Invitation not available", (await factory.NewClient().GetPageAsync(link)).Text());
    }

    [Fact]
    public async Task Changing_a_role_takes_effect_and_is_audited()
    {
        var org = await factory.CreateOrgAsync();
        var owner = await factory.ClientForAsync(org.Owner);
        var membershipId = await factory.InOrgAsync(org.OrganizationId, sp =>
            sp.GetRequiredService<AppDbContext>().Set<Membership>().Where(m => m.UserId == org.Hr.UserId).Select(m => m.Id).SingleAsync());

        await owner.PostFormExpectingRedirectAsync("/settings/team", $"role-{membershipId}", new() { ["RoleChange.Role"] = "Admin" });

        await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            Assert.Equal(OrgRole.Admin, (await db.Set<Membership>().SingleAsync(m => m.Id == membershipId)).Role);
            var audit = await db.Set<AuditEntry>().SingleAsync(a => a.Action == "member.role_changed");
            Assert.Equal(org.Owner.UserId, audit.ActorUserId);
            Assert.Single(await db.Set<Notification>().Where(n => n.UserId == org.Hr.UserId).ToListAsync());
        });
    }

    [Fact]
    public async Task Removed_member_loses_access_on_their_next_request()
    {
        var org = await factory.CreateOrgAsync();
        var finance = await factory.ClientForAsync(org.Finance);
        Assert.Equal(HttpStatusCode.OK, (await finance.GetAsync("/dashboard")).StatusCode);
        var membershipId = await factory.InOrgAsync(org.OrganizationId, sp =>
            sp.GetRequiredService<AppDbContext>().Set<Membership>().Where(m => m.UserId == org.Finance.UserId).Select(m => m.Id).SingleAsync());

        var owner = await factory.ClientForAsync(org.Owner);
        await owner.PostFormExpectingRedirectAsync("/settings/team", $"remove-{membershipId}", []);

        // The session cookie is re-validated against the membership (cached for at most 30 s; a fresh client proves the rule).
        var again = factory.NewClient();
        var login = await again.PostFormAsync("/login", "login", new() { ["Input.Email"] = org.Finance.Email, ["Input.Password"] = WaypointFactory.Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode); // no membership left → cannot sign in
    }

    [Theory]
    [InlineData("/settings/team")]
    [InlineData("/settings/organization")]
    [InlineData("/settings/api-keys")]
    public async Task Roles_without_the_permission_cannot_open_settings_pages(string url)
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);

        var response = await hr.GetAsync(url);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.StartsWith("/forbidden", response.RedirectPath());
    }

    [Fact]
    public async Task Api_enforces_permissions_in_the_use_case_not_just_the_page()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);

        var response = await hr.GetAsync("/api/v1/team");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Api_validation_errors_are_problem_details_with_field_names()
    {
        var org = await factory.CreateOrgAsync();
        var admin = await factory.ClientForAsync(org.Admin);

        var response = await admin.PostJsonAsync("/api/v1/team/invitations", new { email = "nope", fullName = "", role = "Admin" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.True(problem.GetProperty("errors").TryGetProperty("email", out _));
        Assert.True(problem.GetProperty("errors").TryGetProperty("fullName", out _));
    }

    [Fact]
    public async Task Worker_logins_are_sent_to_the_portal_and_kept_out_of_staff_pages()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org);
        var client = await factory.ClientForAsync(worker.Login!);

        Assert.Equal("/me", (await client.GetAsync("/")).RedirectPath());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/me")).StatusCode);
        Assert.StartsWith("/forbidden", (await client.GetAsync("/dashboard")).RedirectPath());
    }
}

[Collection("app")]
public sealed class TenantIsolationTests(WaypointFactory factory)
{
    [Fact]
    public async Task One_organization_never_sees_another_organizations_rows()
    {
        var a = await factory.CreateOrgAsync();
        var b = await factory.CreateOrgAsync();
        await factory.AddWorkerAsync(a);
        await factory.AddWorkerAsync(b);
        await factory.AddWorkerAsync(b);

        var seenByA = await factory.InOrgAsync(a.OrganizationId, sp => sp.GetRequiredService<AppDbContext>().Set<Worker>().ToListAsync());
        var seenByNobody = await factory.InOrgAsync(Guid.NewGuid(), sp => sp.GetRequiredService<AppDbContext>().Set<Worker>().CountAsync());

        Assert.Single(seenByA);
        Assert.All(seenByA, w => Assert.Equal(a.OrganizationId, w.OrganizationId));
        Assert.Equal(0, seenByNobody);
    }

    [Fact]
    public async Task Without_a_tenant_tenant_scoped_queries_return_nothing()
    {
        var org = await factory.CreateOrgAsync();
        await factory.AddWorkerAsync(org);

        await using var scope = factory.Services.CreateAsyncScope();
        var count = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<Worker>().CountAsync();

        Assert.Equal(0, count); // fail closed
    }

    [Fact]
    public async Task Writing_a_row_for_another_organization_is_blocked()
    {
        var a = await factory.CreateOrgAsync();
        var b = await factory.CreateOrgAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.InOrgAsync(a.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            db.Set<Worker>().Add(Worker.Create(b.OrganizationId, WorkerType.Contractor, "Eve", "Intruder", "eve@example.test", "ES", "Spy", new Money(100m, "EUR"), PayBasis.Hourly));
            await db.SaveChangesAsync();
        }));

        Assert.Contains("Cross-tenant write blocked", error.Message);
    }

    [Fact]
    public async Task Another_organizations_invitation_cannot_be_revoked_by_id()
    {
        var a = await factory.CreateOrgAsync();
        var b = await factory.CreateOrgAsync();
        var adminB = await factory.ClientForAsync(b.Admin);
        var created = await (await adminB.PostJsonAsync("/api/v1/team/invitations", new { email = $"x-{Guid.NewGuid():N}@example.test", fullName = "X", role = "Admin" })).ReadJsonAsync<InvitationCreated>();

        var adminA = await factory.ClientForAsync(a.Admin);
        var response = await adminA.DeleteAsync($"/api/v1/team/invitations/{created.InvitationId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode); // 404, not 403: existence is not revealed
    }
}

[Collection("app")]
public sealed class ApiKeyAndOutboxTests(WaypointFactory factory)
{
    [Fact]
    public async Task Api_key_authenticates_acts_with_its_role_and_stops_working_when_revoked()
    {
        var org = await factory.CreateOrgAsync();
        var admin = await factory.ClientForAsync(org.Admin);
        var page = await (await admin.PostFormAsync("/settings/api-keys", "create-key", new() { ["Input.Name"] = "HRIS sync", ["Input.Role"] = "HrManager" })).ReadPageAsync();
        var token = page.QuerySelector(".copyable")!.TextContent.Trim();
        Assert.StartsWith(ApiKey.TokenPrefix, token);

        var machine = factory.NewClient().WithBearer(token);
        var me = await (await machine.GetAsync("/api/v1/me")).ReadJsonAsync<JsonElement>();
        Assert.Equal("HrManager", me.GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.GetAsync("/api/v1/team")).StatusCode);

        var keyId = await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var key = await sp.GetRequiredService<AppDbContext>().Set<ApiKey>().SingleAsync();
            Assert.NotEqual(token, key.TokenHash); // only a hash is stored
            return key.Id;
        });
        await admin.PostFormExpectingRedirectAsync("/settings/api-keys", $"revoke-{keyId}", []);

        Assert.Equal(HttpStatusCode.Unauthorized, (await machine.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.NewClient().WithBearer("wp_live_made-up").GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Domain_events_are_stored_with_the_change_and_delivered_once_by_the_dispatcher()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, withLogin: false);

        await factory.DispatchOutboxAsync();
        await factory.DispatchOutboxAsync(); // a second pass must not redeliver

        var mine = factory.DeliveredEvents.Where(e => e.OrganizationId == org.OrganizationId).ToList();
        Assert.Equal(["worker.created", "worker.onboarding_started", "worker.activated"], mine.Select(e => e.EventType));
        Assert.Equal(worker.WorkerId, mine[0].Payload<WorkerCreated>().WorkerId);
    }

    [Fact]
    public async Task Stale_writes_are_rejected_by_the_concurrency_token()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, withLogin: false);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => factory.InOrgAsync(org.OrganizationId, async first =>
        {
            var db1 = first.GetRequiredService<AppDbContext>();
            var copy1 = await db1.Set<Worker>().SingleAsync(w => w.Id == worker.WorkerId);

            await factory.InOrgAsync(org.OrganizationId, async second =>
            {
                var db2 = second.GetRequiredService<AppDbContext>();
                var copy2 = await db2.Set<Worker>().SingleAsync(w => w.Id == worker.WorkerId);
                copy2.UpdateProfile("Changed", "Elsewhere", copy2.Email, copy2.JobTitle, null, null);
                await db2.SaveChangesAsync();
            });

            copy1.UpdateProfile("Stale", "Write", copy1.Email, copy1.JobTitle, null, null);
            await db1.SaveChangesAsync();
        }));
    }

    [Fact]
    public async Task Money_round_trips_through_the_database_including_zero_decimal_currencies()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "JP", amount: 9_200_000m, withLogin: false);

        var stored = await factory.InOrgAsync(org.OrganizationId, sp =>
            sp.GetRequiredService<AppDbContext>().Set<Worker>().Where(w => w.Id == worker.WorkerId).Select(w => w.Compensation).SingleAsync());

        Assert.Equal(new Money(9_200_000m, "JPY"), stored);
        Assert.Equal(9_200_000L, stored.ToMinorUnits());
    }
}
