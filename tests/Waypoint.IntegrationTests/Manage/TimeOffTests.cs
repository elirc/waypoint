using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Application.TimeOff;
using Waypoint.Domain.Platform;
using Waypoint.Domain.TimeOff;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;
using static Waypoint.IntegrationTests.Manage.ManageTestSupport;

namespace Waypoint.IntegrationTests.Manage;

[Collection("app")]
public sealed class TimeOffTests(WaypointFactory factory)
{
    private static object Request(LeaveType type, DateOnly start, DateOnly end, bool endsAtMidday = false, Guid? workerId = null) =>
        new { type = type.ToString(), startDate = start, endDate = end, startsAtMidday = false, endsAtMidday, note = "test", workerId };

    private Task<List<LeaveLedgerEntry>> LedgerAsync(TestOrg org, Guid workerId) => factory.InOrgAsync(org.OrganizationId, sp =>
        sp.GetRequiredService<AppDbContext>().Set<LeaveLedgerEntry>().Where(e => e.WorkerId == workerId).ToListAsync());

    [Fact]
    public async Task Activation_event_grants_the_leave_year_exactly_once_even_when_handled_twice()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE"); // started 2025-01-06: a full entitlement this year

        await factory.DispatchOutboxAsync();
        // At-least-once delivery: simulate the same event arriving again by calling the subscriber directly.
        await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var subscriber = sp.GetRequiredService<GrantLeaveOnActivation>();
            var envelope = new OutboxEnvelope(Guid.NewGuid(), org.OrganizationId, "worker.activated",
                JsonSerializer.Serialize(new WorkerActivated(worker.WorkerId, new DateOnly(2025, 1, 6)), OutboxJson.Options), DateTimeOffset.UtcNow);
            await subscriber.HandleAsync(envelope, CancellationToken.None);
            await sp.GetRequiredService<AppDbContext>().SaveChangesAsync();
        });

        var grants = (await LedgerAsync(org, worker.WorkerId)).Where(e => e.Kind == LeaveLedgerKind.Grant).ToList();
        Assert.Equal(3, grants.Count); // annual, sick, parental — once each
        Assert.Equal(20m, grants.Single(g => g.Type == LeaveType.Annual).Days); // Germany's statutory minimum is the default
        Assert.All(grants, g => Assert.Equal(Today.Year, g.LeaveYear));
    }

    [Fact]
    public async Task Contractors_get_no_leave_balance_and_see_an_explanation_instead_of_the_form()
    {
        var org = await factory.CreateOrgAsync();
        var contractor = await factory.AddWorkerAsync(org, type: WorkerType.Contractor, country: "ES");
        await factory.DispatchOutboxAsync();

        Assert.Empty(await LedgerAsync(org, contractor.WorkerId));
        var client = await factory.ClientForAsync(contractor.Login!);
        var page = await client.GetPageAsync("/me/time-off");
        Assert.Contains("As a contractor", page.Text());
        Assert.Null(page.QuerySelector("input[name='Input.StartDate']"));
        var (start, end) = LeaveDates("ES", 1);
        await (await client.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, start, end))).ProblemAsync(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Worker_requests_leave_on_the_page_and_hr_approves_it_which_moves_the_ledger()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        await factory.OpenLeaveYearsAsync(org);
        var (start, end) = LeaveDates("DE", 3);

        var me = await factory.ClientForAsync(worker.Login!);
        var location = await me.PostFormExpectingRedirectAsync("/me/time-off", "request-leave", new()
        {
            ["Input.Type"] = "Annual", ["Input.StartDate"] = start.ToString("yyyy-MM-dd"), ["Input.EndDate"] = end.ToString("yyyy-MM-dd"),
            ["Input.EndsAtMidday"] = "true", ["Input.Note"] = "Long weekend",
        });
        Assert.Equal("/me/time-off", location);

        var requestId = await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var request = await db.Set<LeaveRequest>().SingleAsync(r => r.WorkerId == worker.WorkerId);
            Assert.Equal(2.5m, request.Days); // three working days, the last one a half day
            Assert.Equal(3, await db.Set<LeaveDay>().CountAsync(d => d.RequestId == request.Id));
            Assert.DoesNotContain(await db.Set<LeaveLedgerEntry>().Where(e => e.WorkerId == worker.WorkerId).ToListAsync(), e => e.Kind == LeaveLedgerKind.Taken); // pending holds nothing in the ledger
            return request.Id;
        });
        Assert.Contains("2.5", (await me.GetPageAsync("/me/time-off")).Text());

        var hr = await factory.ClientForAsync(org.Hr);
        Assert.Contains(worker.FullName, (await hr.GetPageAsync("/time-off")).Text());
        await hr.PostFormExpectingRedirectAsync("/time-off", $"approve-{requestId}", []);

        await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var taken = await db.Set<LeaveLedgerEntry>().SingleAsync(e => e.RequestId == requestId);
            Assert.Equal(-2.5m, taken.Days);
            Assert.Equal(LeaveRequestStatus.Approved, (await db.Set<LeaveRequest>().SingleAsync(r => r.Id == requestId)).Status);
            Assert.Contains(await db.Set<AuditEntry>().ToListAsync(), a => a.Action == "leave_request.approved" && a.ActorUserId == org.Hr.UserId);
            Assert.Contains(await db.Set<Notification>().Where(n => n.UserId == worker.Login!.UserId).ToListAsync(), n => n.Title == "Leave approved");
        });
        if (start.Year == Today.Year)
        {
            var mine = await (await me.GetAsync("/api/v1/time-off/mine")).ReadJsonAsync<JsonElement>();
            var annual = mine.GetProperty("balances").EnumerateArray().Single(b => b.GetProperty("type").GetString() == "Annual");
            Assert.Equal(annual.GetProperty("granted").GetDecimal() - 2.5m, annual.GetProperty("available").GetDecimal());
        }
    }

    [Fact]
    public async Task Overlapping_requests_and_requests_beyond_the_balance_are_refused_with_field_errors()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        await factory.OpenLeaveYearsAsync(org);
        var me = await factory.ClientForAsync(worker.Login!);
        var (start, end) = LeaveDates("DE", 2);
        await (await me.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, start, end))).CreatedIdAsync();

        var overlap = await (await me.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Sick, end, end))).ProblemAsync(HttpStatusCode.BadRequest);
        Assert.Contains("overlap", overlap.GetProperty("errors").GetProperty("startDate")[0].GetString());

        // More working days than any balance can hold (20 granted, at most 5 carried over): must fail and say what is left.
        var (longStart, longEnd) = LeaveDates("DE", 30, offsetDays: 30);
        var tooMany = await (await me.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, longStart, longEnd))).ProblemAsync(HttpStatusCode.BadRequest);
        Assert.Matches(@"That is 30 days, but only \d+(\.5)? days of annual leave are available", tooMany.GetProperty("errors").GetProperty("endDate")[0].GetString());

        // Unpaid leave has no balance to exceed.
        await (await me.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Unpaid, longStart, longEnd))).CreatedIdAsync();
    }

    [Fact]
    public async Task Weekends_only_ranges_and_past_annual_leave_are_business_rule_errors()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        await factory.OpenLeaveYearsAsync(org);
        var me = await factory.ClientForAsync(worker.Login!);
        var saturday = Today.AddDays(14);
        while (saturday.DayOfWeek != DayOfWeek.Saturday)
        {
            saturday = saturday.AddDays(1);
        }

        var weekend = await (await me.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, saturday, saturday.AddDays(1)))).ProblemAsync(HttpStatusCode.UnprocessableEntity);
        Assert.Equal("no_working_days", weekend.GetProperty("code").GetString());

        var lastWeek = NextWorkingDay("DE", Today.AddDays(-7));
        var past = await (await me.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, lastWeek, lastWeek))).ProblemAsync(HttpStatusCode.UnprocessableEntity);
        Assert.Equal("in_the_past", past.GetProperty("code").GetString());
    }

    [Fact]
    public async Task People_manager_sees_and_decides_only_for_direct_reports_and_never_for_themselves()
    {
        var org = await factory.CreateOrgAsync();
        var managerWorker = await factory.AddWorkerAsync(org, country: "GB", withLogin: false);
        var manager = await factory.LinkStaffToWorkerAsync(org, org.Manager, managerWorker.WorkerId);
        var report = await factory.AddWorkerAsync(org, country: "DE", managerWorkerId: managerWorker.WorkerId);
        var stranger = await factory.AddWorkerAsync(org, country: "DE");
        await factory.OpenLeaveYearsAsync(org);
        var (start, end) = LeaveDates("DE", 1);
        var (gbStart, gbEnd) = LeaveDates("GB", 1);

        var reportRequest = await (await (await factory.ClientForAsync(report.Login!)).PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, start, end))).CreatedIdAsync();
        var strangerRequest = await (await (await factory.ClientForAsync(stranger.Login!)).PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, start, end))).CreatedIdAsync();
        var managerClient = await factory.ClientForAsync(manager);
        var ownRequest = await (await managerClient.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, gbStart, gbEnd))).CreatedIdAsync();

        var visible = await (await managerClient.GetAsync("/api/v1/time-off/requests?status=Pending")).ReadJsonAsync<PagedResult<LeaveRequestDto>>();
        Assert.Equal([reportRequest], visible.Items.Select(r => r.Id));
        var pageText = (await managerClient.GetPageAsync("/time-off")).Text();
        Assert.Contains(report.FullName, pageText);
        Assert.DoesNotContain(stranger.FullName, pageText);
        var balances = await (await managerClient.GetAsync("/api/v1/time-off/balances")).ReadJsonAsync<JsonElement>();
        Assert.Equal(1, balances.GetProperty("totalCount").GetInt32());

        Assert.Equal(HttpStatusCode.NotFound, (await managerClient.PostAsync($"/api/v1/time-off/requests/{strangerRequest}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await managerClient.GetAsync($"/api/v1/time-off/balances/{stranger.WorkerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await managerClient.PostAsync($"/api/v1/time-off/requests/{ownRequest}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await managerClient.PostAsync($"/api/v1/time-off/requests/{reportRequest}/approve", null)).StatusCode);

        // HR is the route for the manager's own leave.
        var hr = await factory.ClientForAsync(org.Hr);
        Assert.Equal(HttpStatusCode.NoContent, (await hr.PostAsync($"/api/v1/time-off/requests/{ownRequest}/approve", null)).StatusCode);
    }

    [Fact]
    public async Task Declining_needs_a_reason_which_the_worker_then_sees()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        await factory.OpenLeaveYearsAsync(org);
        var (start, end) = LeaveDates("DE", 2);
        var me = await factory.ClientForAsync(worker.Login!);
        var requestId = await (await me.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, start, end))).CreatedIdAsync();
        var hr = await factory.ClientForAsync(org.Hr);

        var missing = await (await hr.PostJsonAsync($"/api/v1/time-off/requests/{requestId}/reject", new { reason = " " })).ProblemAsync(HttpStatusCode.BadRequest);
        Assert.True(missing.GetProperty("errors").TryGetProperty("reason", out _));

        await hr.PostFormExpectingRedirectAsync("/time-off", $"reject-{requestId}", new() { ["Decision.Reason"] = "Release week — please pick other dates." });

        Assert.Contains("Release week", (await me.GetPageAsync("/me/time-off")).Text());
        Assert.DoesNotContain(await LedgerAsync(org, worker.WorkerId), e => e.Kind == LeaveLedgerKind.Taken);
        // A decided request cannot be decided again.
        await (await hr.PostAsync($"/api/v1/time-off/requests/{requestId}/approve", null)).ProblemAsync(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Cancelling_approved_leave_before_it_starts_gives_the_days_back_as_a_new_ledger_entry()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        var other = await factory.AddWorkerAsync(org, country: "DE");
        await factory.OpenLeaveYearsAsync(org);
        var (start, end) = LeaveDates("DE", 4);
        var me = await factory.ClientForAsync(worker.Login!);
        var requestId = await (await me.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, start, end))).CreatedIdAsync();
        await (await factory.ClientForAsync(org.Hr)).PostAsync($"/api/v1/time-off/requests/{requestId}/approve", null).OkAsync();

        // Somebody else's request id behaves like an unknown id.
        Assert.Equal(HttpStatusCode.NotFound, (await (await factory.ClientForAsync(other.Login!)).PostAsync($"/api/v1/time-off/requests/{requestId}/cancel", null)).StatusCode);

        await me.PostFormExpectingRedirectAsync("/me/time-off", $"cancel-{requestId}", []);

        var ledger = (await LedgerAsync(org, worker.WorkerId)).Where(e => e.Type == LeaveType.Annual && e.LeaveYear == start.Year).ToList();
        Assert.Contains(ledger, e => e.Kind == LeaveLedgerKind.Taken && e.Days == -4m); // history is kept…
        Assert.Contains(ledger, e => e.Kind == LeaveLedgerKind.Restored && e.Days == 4m); // …and reversed by a new entry
        Assert.Equal(ledger.Where(e => e.Kind is LeaveLedgerKind.Grant or LeaveLedgerKind.CarryOver).Sum(e => e.Days), ledger.Sum(e => e.Days));
        await (await me.PostAsync($"/api/v1/time-off/requests/{requestId}/cancel", null)).ProblemAsync(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Policy_cannot_go_below_the_statutory_minimum_and_a_valid_policy_changes_future_grants()
    {
        var org = await factory.CreateOrgAsync();
        var early = await factory.AddWorkerAsync(org, country: "DE");
        await factory.DispatchOutboxAsync(); // early gets the default 20 days
        var hr = await factory.ClientForAsync(org.Hr);

        var tooLow = await hr.PostFormAsync("/time-off/policies", "policy-DE-Annual", new() { ["Policy.AnnualDays"] = "19", ["Policy.CarryOverCapDays"] = "0" });
        Assert.Equal(HttpStatusCode.OK, tooLow.StatusCode);
        Assert.Contains("requires at least 20 days", (await tooLow.ReadPageAsync()).QuerySelector(".alert-danger")!.TextContent);

        await hr.PostFormExpectingRedirectAsync("/time-off/policies", "policy-DE-Annual", new() { ["Policy.AnnualDays"] = "27.5", ["Policy.CarryOverCapDays"] = "5" });
        Assert.Contains("Your policy", (await hr.GetPageAsync("/time-off/policies")).Text());

        var late = await factory.AddWorkerAsync(org, country: "DE");
        await factory.DispatchOutboxAsync();
        decimal AnnualGrant(List<LeaveLedgerEntry> entries) => entries.Single(e => e.Kind == LeaveLedgerKind.Grant && e.Type == LeaveType.Annual && e.LeaveYear == Today.Year).Days;
        Assert.Equal(20m, AnnualGrant(await LedgerAsync(org, early.WorkerId))); // already granted: untouched
        Assert.Equal(27.5m, AnnualGrant(await LedgerAsync(org, late.WorkerId)));

        // Only HR/admins manage policies.
        Assert.Equal(HttpStatusCode.Forbidden, (await (await factory.ClientForAsync(org.Finance)).GetAsync("/api/v1/time-off/policies")).StatusCode);
        Assert.StartsWith("/forbidden", (await (await factory.ClientForAsync(org.Manager)).GetAsync("/time-off/policies")).RedirectPath());
    }

    [Fact]
    public async Task Opening_a_leave_year_is_idempotent_and_carries_over_at_most_the_cap()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        await factory.DispatchOutboxAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var next = Today.Year + 1;

        var first = await (await hr.PostAsync($"/api/v1/time-off/years/{next}/open", null)).ReadJsonAsync<JsonElement>();
        var second = await (await hr.PostAsync($"/api/v1/time-off/years/{next}/open", null)).ReadJsonAsync<JsonElement>();

        Assert.Equal(4, first.GetProperty("entriesWritten").GetInt32()); // three grants + annual carry-over
        Assert.Equal(0, second.GetProperty("entriesWritten").GetInt32());
        var carried = (await LedgerAsync(org, worker.WorkerId)).Single(e => e.Kind == LeaveLedgerKind.CarryOver);
        Assert.Equal((LeaveType.Annual, next, 5m), (carried.Type, carried.LeaveYear, carried.Days)); // 20 unused, default cap 5
        await (await hr.PostAsync($"/api/v1/time-off/years/{next + 3}/open", null)).ProblemAsync(HttpStatusCode.BadRequest);
        await hr.PostFormExpectingRedirectAsync("/time-off/policies", $"open-{next}", []);
    }

    [Fact]
    public async Task Hr_adjusts_a_balance_and_records_leave_on_behalf_of_a_worker_from_the_balances_tab()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        await factory.OpenLeaveYearsAsync(org);
        var hr = await factory.ClientForAsync(org.Hr);
        var url = $"/time-off?tab=balances&worker={worker.WorkerId}";

        await hr.PostFormExpectingRedirectAsync(url, "adjust", new() { ["Adjust.Type"] = "Annual", ["Adjust.Days"] = "1.5", ["Adjust.Reason"] = "Worked a public holiday" });
        var sick = NextWorkingDay("DE", Today.AddDays(-3));
        if (sick.Year == Today.Year)
        {
            await hr.PostFormExpectingRedirectAsync(url, "record-leave", new() { ["Record.Type"] = "Sick", ["Record.StartDate"] = sick.ToString("yyyy-MM-dd"), ["Record.EndDate"] = sick.ToString("yyyy-MM-dd") });
            Assert.Contains(worker.FullName, (await hr.GetPageAsync("/time-off")).Text());
        }

        var page = (await hr.GetPageAsync(url)).Text();
        Assert.Contains("Worked a public holiday", page);
        Assert.Contains("21.5 days", page);
        // A people manager may look, but only HR adjusts.
        var forbidden = await (await factory.ClientForAsync(org.Manager)).PostJsonAsync("/api/v1/time-off/adjustments", new { workerId = worker.WorkerId, type = "Annual", year = Today.Year, days = 5, reason = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Team_calendar_shows_leave_for_the_month_and_tabs_render()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        await factory.OpenLeaveYearsAsync(org);
        var (start, end) = LeaveDates("DE", 2);
        var requestId = await (await (await factory.ClientForAsync(worker.Login!)).PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, start, end))).CreatedIdAsync();
        var hr = await factory.ClientForAsync(org.Hr);

        var pending = await hr.GetPageAsync($"/time-off?tab=calendar&year={start.Year}&month={start.Month}");
        Assert.Contains(worker.FullName, pending.Text());
        Assert.NotEmpty(pending.QuerySelectorAll("td.cal-pending"));

        await hr.PostAsync($"/api/v1/time-off/requests/{requestId}/approve", null).OkAsync();
        var approved = await hr.GetPageAsync($"/time-off?tab=calendar&year={start.Year}&month={start.Month}");
        Assert.NotEmpty(approved.QuerySelectorAll("td.cal-leave"));
        Assert.Contains(worker.FullName, (await hr.GetPageAsync("/time-off?tab=balances")).Text());
        Assert.Contains("Nobody is away", (await hr.GetPageAsync("/time-off?tab=calendar&year=2031&month=2")).Text());
    }

    [Fact]
    public async Task Another_organization_cannot_see_or_decide_a_leave_request()
    {
        var a = await factory.CreateOrgAsync();
        var b = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(a, country: "DE");
        await factory.OpenLeaveYearsAsync(a);
        var (start, end) = LeaveDates("DE", 1);
        var requestId = await (await (await factory.ClientForAsync(worker.Login!)).PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, start, end))).CreatedIdAsync();
        var hrB = await factory.ClientForAsync(b.Hr);

        Assert.Equal(HttpStatusCode.NotFound, (await hrB.PostAsync($"/api/v1/time-off/requests/{requestId}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await hrB.GetAsync($"/api/v1/time-off/requests/{requestId}")).StatusCode);
        Assert.Equal(0, (await (await hrB.GetAsync("/api/v1/time-off/requests")).ReadJsonAsync<JsonElement>()).GetProperty("totalCount").GetInt32());
        // HR in B cannot record leave for a worker of A either: the worker id simply does not exist for them.
        Assert.Equal(HttpStatusCode.NotFound, (await hrB.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Sick, start, end, workerId: worker.WorkerId))).StatusCode);
    }

    [Fact]
    public async Task Two_writers_for_the_same_workers_leave_cannot_both_commit()
    {
        // The guard against two approvals overdrawing one balance: every leave write bumps the worker's LeaveAccount row,
        // so the slower transaction fails the optimistic-concurrency check instead of committing a stale decision.
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE", withLogin: false);
        await factory.DispatchOutboxAsync();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => factory.InOrgAsync(org.OrganizationId, async first =>
        {
            var balances1 = first.GetRequiredService<LeaveBalances>();
            await balances1.TouchAccountAsync(org.OrganizationId, worker.WorkerId, CancellationToken.None);

            await factory.InOrgAsync(org.OrganizationId, async second =>
            {
                await second.GetRequiredService<LeaveBalances>().TouchAccountAsync(org.OrganizationId, worker.WorkerId, CancellationToken.None);
                await second.GetRequiredService<AppDbContext>().SaveChangesAsync();
            });

            await first.GetRequiredService<AppDbContext>().SaveChangesAsync();
        }));
    }

    [Fact]
    public async Task Unpaid_leave_reaches_payroll_per_day_split_across_periods_and_is_included_exactly_once()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE", withLogin: false);
        var bystander = await factory.AddWorkerAsync(org, country: "DE", withLogin: false);
        // Unpaid leave from Thu 29 Jan to Tue 3 Feb 2026: two working days in January, two in February.
        var (start, end) = (new DateOnly(2026, 1, 29), new DateOnly(2026, 2, 3));
        await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            LeaveRequest Add(Guid workerId, LeaveType type, bool approve)
            {
                var parts = LeaveCalculator.WorkingDays("DE", start, end);
                var request = LeaveRequest.Submit(org.OrganizationId, workerId, type, start, end, false, false, parts, null, new DateOnly(2026, 1, 5), DateTimeOffset.UtcNow);
                if (approve)
                {
                    request.Approve(null, "HR", DateTimeOffset.UtcNow);
                }

                db.Set<LeaveRequest>().Add(request);
                db.Set<LeaveDay>().AddRange(parts.Select(p => LeaveDay.Create(request, p)));
                return request;
            }

            Add(worker.WorkerId, LeaveType.Unpaid, approve: true);
            Add(bystander.WorkerId, LeaveType.Unpaid, approve: false); // pending: must never reach payroll
            await db.SaveChangesAsync();
        });
        Guid[] everyone = [worker.WorkerId, bystander.WorkerId];
        var january = FakePayroll.Month(new DateOnly(2026, 1, 15));
        var february = FakePayroll.Month(new DateOnly(2026, 2, 15));
        var (runJanuary, runFebruary) = (Guid.NewGuid(), Guid.NewGuid());

        var first = await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.CollectAsync(sp, everyone, january.Start, january.End));
        Assert.Equal(2, first.Count);
        Assert.All(first, i => Assert.Equal((worker.WorkerId, PayrollInputKind.UnpaidLeaveDays, 1m, "EUR"), (i.WorkerId, i.Kind, i.Quantity, i.Amount.Currency)));
        Assert.Equal(2m, first.Sum(i => i.Quantity));

        await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.FinaliseAsync(sp, first, runJanuary));
        await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.FinaliseAsync(sp, first, runJanuary)); // a retried finalise is harmless

        Assert.Empty(await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.CollectAsync(sp, everyone, january.Start, january.End)));
        var second = await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.CollectAsync(sp, everyone, february.Start, february.End));
        Assert.Equal(2, second.Count); // only the February days
        Assert.DoesNotContain(second, i => first.Any(f => f.SourceId == i.SourceId));

        // A different run claiming January's days would be a double deduction: refused, and nothing changes.
        await Assert.ThrowsAnyAsync<Exception>(() => factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.FinaliseAsync(sp, first, runFebruary)));
        await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.FinaliseAsync(sp, second, runFebruary));
        Assert.Empty(await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.CollectAsync(sp, everyone, february.Start, new DateOnly(2026, 12, 31))));

        // Another organization asking about the same worker ids gets nothing.
        var other = await factory.CreateOrgAsync();
        Assert.Empty(await factory.InOrgAsync(other.OrganizationId, sp => FakePayroll.CollectAsync(sp, everyone, january.Start, february.End)));
    }

    [Fact]
    public async Task Dashboards_show_pending_approvals_to_staff_and_the_balance_to_the_worker()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        await factory.OpenLeaveYearsAsync(org);
        var (start, end) = LeaveDates("DE", 2);
        var me = await factory.ClientForAsync(worker.Login!);
        await (await me.PostJsonAsync("/api/v1/time-off/requests", Request(LeaveType.Annual, start, end))).CreatedIdAsync();

        var dashboard = await (await factory.ClientForAsync(org.Hr)).GetPageAsync("/dashboard");
        Assert.Contains("Leave requests to approve", dashboard.Text());
        Assert.NotNull(dashboard.QuerySelector("a[href='/time-off']"));
        if (start.Year == Today.Year)
        {
            var home = (await me.GetPageAsync("/me")).Text();
            Assert.Contains("Annual leave left", home);
            Assert.Contains("18 days", home);
        }
    }
}
