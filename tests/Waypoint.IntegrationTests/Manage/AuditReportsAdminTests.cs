using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Platform;
using Waypoint.Domain.TimeOff;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;
using static Waypoint.IntegrationTests.Manage.ManageTestSupport;

namespace Waypoint.IntegrationTests.Manage;

[Collection("app")]
public sealed class AuditLogTests(WaypointFactory factory)
{
    private Task RecordAsync(TestOrg org, string action, string entityType, string summary) => factory.InOrgAsync(org.OrganizationId, async sp =>
    {
        sp.GetRequiredService<IAuditLog>().Record(action, entityType, Guid.NewGuid(), summary, new { note = "detail" });
        await sp.GetRequiredService<AppDbContext>().SaveChangesAsync();
    });

    [Fact]
    public async Task Audit_log_is_searchable_by_actor_action_entity_and_date_and_only_for_its_own_organization()
    {
        var org = await factory.CreateOrgAsync();
        var other = await factory.CreateOrgAsync();
        var admin = await factory.ClientForAsync(org.Admin);
        // Two real actions by a real actor, plus background ("system") entries and another organization's entry.
        await admin.PostJsonAsync("/api/v1/team/invitations", new { email = $"a-{Guid.NewGuid():N}@example.test", fullName = "Ada", role = "HrManager" }).OkAsync();
        await admin.PostJsonAsync("/api/v1/webhooks", new { url = "https://hooks.example.com/x", eventTypes = new[] { "*" } }).OkAsync();
        await RecordAsync(org, "leave_request.approved", "LeaveRequest", "Approved leave");
        await RecordAsync(other, "leave_request.approved", "LeaveRequest", "SECRET of another organization");

        var all = await (await admin.GetAsync("/api/v1/audit-log")).ReadJsonAsync<JsonElement>();
        Assert.Equal(3, all.GetProperty("totalCount").GetInt32());
        Assert.DoesNotContain("SECRET", all.GetRawText());

        async Task<string[]> Actions(string query) =>
            (await (await admin.GetAsync($"/api/v1/audit-log?{query}")).ReadJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("action").GetString()!).ToArray();

        Assert.Equal(["leave_request.approved"], await Actions("action=leave_request")); // prefix match
        Assert.Equal(["webhook.created"], await Actions("entityType=webhooksubscription")); // case-insensitive
        Assert.Equal(2, (await Actions($"actor={Uri.EscapeDataString(org.Admin.Email[..5].ToUpperInvariant())}")).Length); // the admin's display name starts with "Admin"
        Assert.Equal(["leave_request.approved"], await Actions("actor=system"));
        Assert.Equal(3, (await Actions($"from={Today:yyyy-MM-dd}&to={Today:yyyy-MM-dd}")).Length);
        Assert.Empty(await Actions($"to={Today.AddDays(-1):yyyy-MM-dd}"));
        Assert.Empty(await Actions("actor=%25")); // a literal percent sign is not a wildcard

        var page = await admin.GetPageAsync("/settings/audit-log?action=webhook");
        Assert.Contains("webhook.created", page.Text());
        Assert.DoesNotContain("invitation.created", page.Text());
        Assert.Equal("webhook", page.QuerySelector("#action")!.GetAttribute("value")); // the filter form keeps its values
        Assert.Contains("No entries match", (await admin.GetPageAsync("/settings/audit-log?actor=nobody-by-that-name")).Text());
    }

    [Fact]
    public async Task Audit_log_is_read_only_and_needs_the_audit_permission()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var admin = await factory.ClientForAsync(org.Admin);

        Assert.Equal(HttpStatusCode.Forbidden, (await hr.GetAsync("/api/v1/audit-log")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.GetAsync("/api/v1/audit-log/export")).StatusCode);
        Assert.StartsWith("/forbidden", (await hr.GetAsync("/settings/audit-log")).RedirectPath());
        // There is no endpoint that changes or removes an entry.
        Assert.Contains((await admin.DeleteAsync($"/api/v1/audit-log/{Guid.NewGuid()}")).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.Contains((await admin.PostJsonAsync("/api/v1/audit-log", new { action = "forged" })).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
    }

    [Fact]
    public async Task Csv_export_applies_the_filters_and_neutralises_spreadsheet_formulas()
    {
        var org = await factory.CreateOrgAsync();
        await RecordAsync(org, "worker.updated", "Worker", "=HYPERLINK(\"https://evil.example\",\"Click, me\")");
        await RecordAsync(org, "worker.updated", "Worker", "+1 for \"quotes\" and\nnew lines");
        await RecordAsync(org, "payroll.noise", "PayrollRun", "not exported");
        var admin = await factory.ClientForAsync(org.Admin);

        var response = await admin.GetAsync("/api/v1/audit-log/export?action=worker");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("audit-log.csv", response.Content.Headers.ContentDisposition!.FileNameStar ?? response.Content.Headers.ContentDisposition.FileName);
        var csv = await response.Content.ReadAsStringAsync();
        Assert.StartsWith("occurred_at,actor,action,entity_type,entity_id,summary,data", csv.TrimStart('﻿'));
        Assert.Contains("\"'=HYPERLINK(\"\"https://evil.example\"\",\"\"Click, me\"\")\"", csv); // leading apostrophe: text, not a formula
        Assert.Contains("\"'+1 for \"\"quotes\"\" and\nnew lines\"", csv);
        Assert.DoesNotContain("not exported", csv);
        Assert.Equal(3, csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length); // header + two records
        Assert.NotNull((await admin.GetPageAsync("/settings/audit-log?action=worker")).QuerySelector("a[href='/api/v1/audit-log/export?action=worker']"));
    }
}

[Collection("app")]
public sealed class ReportsTests(WaypointFactory factory)
{
    [Fact]
    public async Task Reports_hub_shows_headcount_time_off_and_expenses_and_exports_each_as_csv()
    {
        var org = await factory.CreateOrgAsync();
        var german = await factory.AddWorkerAsync(org, country: "DE");
        await factory.AddWorkerAsync(org, country: "DE", withLogin: false, startDate: Today.AddDays(-10));
        await factory.AddWorkerAsync(org, type: WorkerType.Contractor, country: "ES", withLogin: false);
        await factory.AddWorkerAsync(org, country: "JP", status: WorkerStatus.Onboarding, withLogin: false); // not engaged yet: not counted
        await factory.OpenLeaveYearsAsync(org);
        var hr = await factory.ClientForAsync(org.Hr);
        var finance = await factory.ClientForAsync(org.Finance);

        // Two days of approved sick leave, backdated so they certainly fall in this year… unless it is the first week of January.
        var sickDay = NextWorkingDay("DE", Today.AddDays(-4));
        var me = await factory.ClientForAsync(german.Login!);
        var leaveInThisYear = sickDay.Year == Today.Year;
        if (leaveInThisYear)
        {
            var requestId = await (await me.PostJsonAsync("/api/v1/time-off/requests", new { type = "Sick", startDate = sickDay, endDate = sickDay })).CreatedIdAsync();
            Assert.Equal(HttpStatusCode.NoContent, (await hr.PostAsync($"/api/v1/time-off/requests/{requestId}/approve", null)).StatusCode);
        }

        var approvedClaim = await (await me.PostJsonAsync("/api/v1/expenses", new { category = "Travel", expenseDate = Today, amount = 80.25m, currency = "EUR", description = "Train" })).CreatedIdAsync();
        await (await me.PostJsonAsync("/api/v1/expenses", new { category = "Travel", expenseDate = Today, amount = 19.75m, currency = "EUR", description = "Tram" })).CreatedIdAsync();
        await finance.PostAsync($"/api/v1/expenses/{approvedClaim}/approve", null).OkAsync();

        var headcount = await (await finance.GetAsync("/api/v1/reports/headcount")).ReadJsonAsync<JsonElement>();
        var today = headcount.GetProperty("trend").EnumerateArray().Where(c => c.GetProperty("asOf").GetString() == Today.ToString("yyyy-MM-dd")).ToList();
        Assert.Equal(3, today.Sum(c => c.GetProperty("count").GetInt32()));
        Assert.Equal(2, today.Single(c => c.GetProperty("countryCode").GetString() == "DE").GetProperty("count").GetInt32());
        Assert.Equal(12, headcount.GetProperty("months").GetArrayLength());
        // A month ago the person who started ten days ago was not here yet.
        var firstMonth = headcount.GetProperty("months")[0].GetString();
        Assert.Equal(2, headcount.GetProperty("trend").EnumerateArray().Where(c => c.GetProperty("asOf").GetString() == firstMonth).Sum(c => c.GetProperty("count").GetInt32()));
        Assert.Contains(headcount.GetProperty("byStatus").EnumerateArray(), s => s.GetProperty("key").GetString() == "Onboarding" && s.GetProperty("count").GetInt32() == 1);

        var expenses = await (await finance.GetAsync("/api/v1/reports/expenses")).ReadJsonAsync<JsonElement>();
        var row = Assert.Single(expenses.GetProperty("rows").EnumerateArray()); // the unapproved claim is not spend yet
        Assert.Equal((80.25m, "EUR", 1), (row.GetProperty("total").GetDecimal(), row.GetProperty("currency").GetString(), row.GetProperty("claims").GetInt32()));

        var page = await hr.GetPageAsync("/reports");
        Assert.Contains("Headcount today", page.Text());
        Assert.Contains("80.25 EUR", page.Text());
        Assert.NotNull(page.QuerySelector("a[href='/payroll/reports']")); // HR can read payroll, so the link to the Pay module's reports is shown

        foreach (var (url, header) in new[] { ("headcount", "as_of,country,worker_type,headcount"), ("time-off", "year,month,leave_type,days"), ("expenses", "year,month,category,currency,total,claims") })
        {
            var export = await finance.GetAsync($"/api/v1/reports/{url}/export");
            Assert.Equal("text/csv", export.Content.Headers.ContentType!.MediaType);
            Assert.StartsWith(header, (await export.Content.ReadAsStringAsync()).TrimStart('﻿'));
        }

        var expenseCsv = await (await finance.GetAsync("/api/v1/reports/expenses/export")).Content.ReadAsStringAsync();
        Assert.Contains($"{Today.Year},{Today.Month},Travel,EUR,80.25,1", expenseCsv);
        if (leaveInThisYear)
        {
            Assert.Contains($"{Today.Year},{sickDay.Month},Sick,1", await (await finance.GetAsync("/api/v1/reports/time-off/export")).Content.ReadAsStringAsync());
            Assert.Equal(1m, (await (await hr.GetAsync("/api/v1/reports/time-off")).ReadJsonAsync<JsonElement>()).GetProperty("cells")[0].GetProperty("days").GetDecimal());
        }
    }

    [Fact]
    public async Task Reports_need_the_reports_permission_and_never_include_another_organization()
    {
        var org = await factory.CreateOrgAsync();
        var other = await factory.CreateOrgAsync();
        await factory.AddWorkerAsync(other, withLogin: false);
        var worker = await factory.AddWorkerAsync(org);

        Assert.Equal(HttpStatusCode.Forbidden, (await (await factory.ClientForAsync(org.Manager)).GetAsync("/api/v1/reports/headcount")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await factory.ClientForAsync(worker.Login!)).GetAsync("/api/v1/reports/expenses/export")).StatusCode);
        Assert.StartsWith("/forbidden", (await (await factory.ClientForAsync(org.Manager)).GetAsync("/reports")).RedirectPath());

        var headcount = await (await (await factory.ClientForAsync(org.Hr)).GetAsync("/api/v1/reports/headcount")).ReadJsonAsync<JsonElement>();
        Assert.Equal(1, headcount.GetProperty("byCountry").EnumerateArray().Sum(c => c.GetProperty("count").GetInt32()));
    }
}

[Collection("app")]
public sealed class OperationsConsoleTests(WaypointFactory factory)
{
    private async Task<Guid> AddDeadLetterAsync(Guid organizationId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var message = OutboxMessage.Create(organizationId, "test.unroutable", """{"reason":"test"}""", DateTimeOffset.UtcNow.AddHours(-3));
        for (var i = 0; i < OutboxMessage.MaxAttempts; i++)
        {
            message.MarkFailed("Subscriber exploded: connection reset", DateTimeOffset.UtcNow.AddHours(-2));
        }

        db.Set<OutboxMessage>().Add(message);
        await db.SaveChangesAsync();
        return message.Id;
    }

    [Fact]
    public async Task Console_is_for_platform_admins_only_even_if_the_user_is_an_organization_owner()
    {
        var org = await factory.CreateOrgAsync();
        var owner = await factory.ClientForAsync(org.Owner);

        Assert.StartsWith("/forbidden", (await owner.GetAsync("/admin")).RedirectPath());
        Assert.DoesNotContain("Operations console", (await owner.GetPageAsync("/dashboard")).Text()); // no nav link either
    }

    [Fact]
    public async Task Platform_admin_sees_organizations_with_headcount_and_retries_a_dead_letter_which_is_audited_in_the_tenant()
    {
        var (adminUser, adminOrgId, adminOrgName) = await factory.CreatePlatformAdminAsync();
        var adminOrg = new TestOrg(adminOrgId, adminOrgName, adminUser, adminUser, adminUser, adminUser, adminUser, adminUser);
        await factory.AddWorkerAsync(adminOrg, withLogin: false);
        await factory.AddWorkerAsync(adminOrg, withLogin: false, status: WorkerStatus.Draft);
        var customer = await factory.CreateOrgAsync();
        var deadId = await AddDeadLetterAsync(customer.OrganizationId);
        await factory.DispatchOutboxAsync(); // a dead letter is no longer attempted by the dispatcher
        Assert.DoesNotContain(factory.DeliveredEvents, e => e.MessageId == deadId);
        var ops = await factory.ClientForAsync(adminUser);

        var page = await ops.GetPageAsync("/admin");
        var row = page.QuerySelectorAll("tbody tr").Single(r => r.TextContent.Contains(adminOrgName));
        var cells = row.QuerySelectorAll("td").Select(c => c.TextContent.Trim()).ToArray();
        Assert.Equal(["1", "1", "2"], cells[^3..]); // members, active workers, all workers — for that organization only
        Assert.Contains("test.unroutable", page.Text());
        Assert.Contains(customer.Name, page.Text());
        Assert.Contains("Subscriber exploded", page.Text());

        await ops.PostFormExpectingRedirectAsync("/admin", $"retry-{deadId}", []);
        await factory.DispatchOutboxAsync();

        Assert.Contains(factory.DeliveredEvents, e => e.MessageId == deadId); // delivered this time
        Assert.DoesNotContain("test.unroutable", (await ops.GetPageAsync("/admin")).Text());
        // The customer's own audit trail shows the intervention; the operator's shows that they looked.
        var customerAudit = await factory.InOrgAsync(customer.OrganizationId, sp => sp.GetRequiredService<AppDbContext>().Set<AuditEntry>().ToListAsync());
        var retry = Assert.Single(customerAudit, a => a.Action == "outbox.dead_letter_retried");
        Assert.Equal((adminUser.UserId, deadId), (retry.ActorUserId!.Value, retry.EntityId));
        var operatorAudit = await factory.InOrgAsync(adminOrgId, sp => sp.GetRequiredService<AppDbContext>().Set<AuditEntry>().ToListAsync());
        Assert.Single(operatorAudit, a => a.Action == "admin.console_viewed"); // three page loads, one entry per quarter-hour

        // Retrying something that is not dead is a business-rule error, not a silent success.
        var again = await ops.GetPageAsync("/admin");
        Assert.Null(again.QuerySelector($"input[name='_handler'][value='retry-{deadId}']"));
    }
}
