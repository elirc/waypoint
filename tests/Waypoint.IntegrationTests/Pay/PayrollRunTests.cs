using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Pay;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.Pay;

[Collection("app")]
public sealed class PayrollRunAccessTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task Only_payroll_managers_prepare_runs_and_only_approvers_approve_them()
    {
        var org = await _host.CreateOrgAsync();
        var worker = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var hr = await _host.ClientForAsync(org.Hr); // payroll.read only
        var manager = await _host.ClientForAsync(org.Manager); // no payroll permission at all
        var employee = await _host.ClientForAsync(worker.Login!);
        var runId = await finance.PendingRunAsync();

        Assert.Equal(HttpStatusCode.OK, (await hr.GetAsync($"/api/v1/payroll-runs/{runId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostJsonAsync("/api/v1/payroll-runs", new CreatePayrollRunCommand("DE", 2026, 11))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostAsync($"/api/v1/payroll-runs/{runId}/calculate")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostAsync($"/api/v1/payroll-runs/{runId}/approve")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostJsonAsync($"/api/v1/payroll-runs/{runId}/reject", new { reason = "no" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostAsync($"/api/v1/payroll-runs/{runId}/pay")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostJsonAsync($"/api/v1/payroll-runs/{runId}/adjustments", new { workerId = worker.WorkerId, kind = "Bonus", amount = 10, description = "x" })).StatusCode);
        foreach (var outsider in new[] { manager, employee })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync("/api/v1/payroll-runs")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/api/v1/payroll-runs/{runId}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync("/api/v1/payslips")).StatusCode);
        }

        // Pages: the policy sends people without the permission to /forbidden.
        Assert.StartsWith("/forbidden", (await employee.GetAsync("/payroll")).RedirectPath());
        Assert.StartsWith("/forbidden", (await manager.GetAsync($"/payroll/runs/{runId}")).RedirectPath());
        var hrPage = await hr.GetPageAsync($"/payroll/runs/{runId}");
        Assert.Null(hrPage.QuerySelector("input[name='_handler'][value='approve']")); // read-only: no action forms rendered
        Assert.Null(hrPage.QuerySelector("input[name='_handler'][value='calculate']"));
    }

    [Fact]
    public async Task Another_organizations_run_payslip_and_invoice_do_not_exist()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var approval = await PayApi.ApprovedRunAsync(finance, await _host.ClientForAsync(org.Admin));
        var payslipId = (await finance.GetRunAsync(approval.RunId)).Payslips.Items.Single().Id;

        var other = await _host.CreateOrgAsync();
        var intruder = await _host.ClientForAsync(other.Owner);

        Assert.Equal(HttpStatusCode.NotFound, (await intruder.GetAsync($"/api/v1/payroll-runs/{approval.RunId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.PostAsync($"/api/v1/payroll-runs/{approval.RunId}/calculate")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.PostAsync($"/api/v1/payroll-runs/{approval.RunId}/pay")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.GetAsync($"/api/v1/payslips/{payslipId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.GetAsync($"/api/v1/invoices/{approval.ClientInvoiceId}")).StatusCode);
        // Recording payments is a Waypoint-operator action, so the intruder here is the other organization's operator.
        Assert.Equal(HttpStatusCode.NotFound, (await (await _host.ClientForAsync(other.Operator)).PostJsonAsync($"/api/v1/invoices/{approval.ClientInvoiceId}/payments", new { amount = 1, receivedOn = "2026-11-16", reference = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.GetAsync($"/payroll/runs/{approval.RunId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.GetAsync($"/payroll/payslips/{payslipId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.GetAsync($"/billing/invoices/{approval.ClientInvoiceId}")).StatusCode);
        Assert.Empty((await (await intruder.GetAsync("/api/v1/payroll-runs")).ReadJsonAsync<PayrollOverviewDto>()).Runs.Items);
    }

    [Fact]
    public async Task There_is_one_run_per_country_and_month_and_the_period_is_validated()
    {
        var org = await _host.CreateOrgAsync();
        var finance = await _host.ClientForAsync(org.Finance);
        await finance.CreateRunAsync("DE", 2026, 10);

        var duplicate = await finance.PostJsonAsync("/api/v1/payroll-runs", new CreatePayrollRunCommand("de", 2026, 10));
        var tooFarAhead = await finance.PostJsonAsync("/api/v1/payroll-runs", new CreatePayrollRunCommand("DE", 2027, 1)); // the clock says November 2026
        var tooOld = await finance.PostJsonAsync("/api/v1/payroll-runs", new CreatePayrollRunCommand("DE", 2025, 10));
        var unknownCountry = await finance.PostJsonAsync("/api/v1/payroll-runs", new CreatePayrollRunCommand("ZZ", 2026, 13));

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooFarAhead.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooOld.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknownCountry.StatusCode);
        Assert.Contains("countryCode", await unknownCountry.Content.ReadAsStringAsync());
        Assert.Contains("month", await unknownCountry.Content.ReadAsStringAsync()); // every problem reported at once
        await finance.CreateRunAsync("DE", 2026, 12); // one month ahead is allowed
        Assert.Equal(2, await _host.QueryAsync(org, db => db.Set<PayrollRun>().CountAsync()));
    }

    [Fact]
    public async Task Two_people_starting_the_same_run_at_once_create_exactly_one()
    {
        var org = await _host.CreateOrgAsync();
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);

        var responses = await Task.WhenAll(
            finance.PostJsonAsync("/api/v1/payroll-runs", new CreatePayrollRunCommand("FR", 2026, 10)),
            admin.PostJsonAsync("/api/v1/payroll-runs", new CreatePayrollRunCommand("FR", 2026, 10)),
            finance.PostJsonAsync("/api/v1/payroll-runs", new CreatePayrollRunCommand("FR", 2026, 10)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(2, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict)); // the pre-check or the unique index, never a 500
        Assert.Equal(1, await _host.QueryAsync(org, db => db.Set<PayrollRun>().CountAsync()));
    }
}

[Collection("app")]
public sealed class PayrollApprovalTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task The_owner_may_approve_their_own_submission_and_it_is_recorded_as_an_override()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var owner = await _host.ClientForAsync(org.Owner);
        var runId = await owner.PendingRunAsync();

        await PayApi.Ok(owner.PostAsync($"/api/v1/payroll-runs/{runId}/approve"));

        var run = await owner.GetRunAsync(runId);
        Assert.Equal(PayrollRunStatus.Approved, run.Status);
        Assert.True(run.FourEyesOverridden);
        var audit = await _host.QueryAsync(org, db => db.Set<AuditEntry>().SingleAsync(a => a.Action == "payroll_run.approved" && a.EntityId == runId));
        Assert.Contains("owner approved own submission", audit.Summary);
        Assert.Equal(org.Owner.UserId, audit.ActorUserId);
    }

    [Fact]
    public async Task An_admin_is_not_the_owner_and_cannot_approve_their_own_submission()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var admin = await _host.ClientForAsync(org.Admin);
        var runId = await admin.PendingRunAsync();

        var response = await admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("four_eyes", await response.ProblemCodeAsync());
        Assert.Equal(PayrollRunStatus.PendingApproval, (await admin.GetRunAsync(runId)).Status);
        Assert.Equal(0, await _host.QueryAsync(org, db => db.Set<ClientInvoice>().CountAsync())); // nothing was invoiced
    }

    [Fact]
    public async Task Approval_finalises_payslips_notifies_people_and_blocks_every_later_change()
    {
        var org = await _host.CreateOrgAsync();
        var worker = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var employee = await _host.ClientForAsync(worker.Login!);
        var runId = await finance.PendingRunAsync();
        var payslipId = (await finance.GetRunAsync(runId)).Payslips.Items.Single().Id;

        // A working copy is invisible to the employee.
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/payslips/{payslipId}")).StatusCode);

        await PayApi.Ok(admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve"));

        var payslip = await (await employee.GetAsync($"/api/v1/payslips/{payslipId}")).ReadJsonAsync<PayslipDetailDto>();
        Assert.True(payslip.IsFinal);
        Assert.Contains(await _host.QueryAsync(org, db => db.Set<Notification>().Where(n => n.UserId == worker.Login!.UserId).ToListAsync()), n => n.Title == "Your payslip is ready");
        Assert.Contains(await _host.QueryAsync(org, db => db.Set<Notification>().Where(n => n.UserId == org.Finance.UserId).ToListAsync()), n => n.Title == "Payroll approved");

        // Immutable from here on: no recalculation, no adjustment, no second approval, no rejection.
        Assert.Equal("run_final", await (await finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate")).ProblemCodeAsync());
        Assert.Equal("run_not_editable", await (await finance.PostJsonAsync($"/api/v1/payroll-runs/{runId}/adjustments", new { workerId = worker.WorkerId, kind = "Deduction", amount = 50, description = "Oops" })).ProblemCodeAsync());
        Assert.Equal("invalid_transition", await (await admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve")).ProblemCodeAsync());
        Assert.Equal("invalid_transition", await (await admin.PostJsonAsync($"/api/v1/payroll-runs/{runId}/reject", new { reason = "too late" })).ProblemCodeAsync());
        var after = await (await employee.GetAsync($"/api/v1/payslips/{payslipId}")).ReadJsonAsync<PayslipDetailDto>();
        Assert.Equal(payslip.Net, after.Net);
        Assert.Equal(payslip.Lines, after.Lines);
    }

    [Fact]
    public async Task A_correction_is_an_adjustment_on_the_next_run_and_the_old_payslip_stays_as_it_was()
    {
        var org = await _host.CreateOrgAsync();
        var worker = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var october = await PayApi.ApprovedRunAsync(finance, admin, "DE", 2026, 10);
        var octoberSlip = (await finance.GetRunAsync(october.RunId)).Payslips.Items.Single();

        // October should have included a EUR 300 bonus. It goes on November.
        var november = await finance.CreateRunAsync("DE", 2026, 11);
        await PayApi.Ok(finance.PostJsonAsync($"/api/v1/payroll-runs/{november}/adjustments", new { workerId = worker.WorkerId, kind = "Bonus", amount = 300, description = "Bonus missed in October" }));
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{november}/calculate"));

        var novemberSlip = (await finance.GetRunAsync(november)).Payslips.Items.Single();
        Assert.Equal(5_300.00m, novemberSlip.Gross.Amount);
        Assert.Equal(octoberSlip.Net.Amount, novemberSlip.PreviousNet);
        Assert.Equal(3_461.82m, novemberSlip.Net.Amount);
        Assert.Equal(PayVariance.None, novemberSlip.Variance); // +5.0% net: under the 10% review threshold
        var octoberAgain = (await finance.GetRunAsync(october.RunId)).Payslips.Items.Single();
        Assert.Equal((octoberSlip.Id, octoberSlip.Gross, octoberSlip.Net), (octoberAgain.Id, octoberAgain.Gross, octoberAgain.Net));
    }

    [Fact]
    public async Task Rejecting_needs_a_reason_returns_the_run_to_draft_and_tells_the_preparer()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var runId = await finance.PendingRunAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostJsonAsync($"/api/v1/payroll-runs/{runId}/reject", new { reason = " " })).StatusCode);
        await PayApi.Ok(admin.PostJsonAsync($"/api/v1/payroll-runs/{runId}/reject", new { reason = "The October bonus is missing" }));

        var run = await finance.GetRunAsync(runId);
        Assert.Equal(PayrollRunStatus.Draft, run.Status);
        Assert.Equal("The October bonus is missing", run.ReturnedReason);
        Assert.Contains(await _host.QueryAsync(org, db => db.Set<Notification>().Where(n => n.UserId == org.Finance.UserId).ToListAsync()), n => n.Title == "Payroll run sent back" && n.Body.Contains("October bonus"));
        // Draft → must be recalculated before it can be submitted again.
        Assert.Equal("invalid_transition", await (await finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit")).ProblemCodeAsync());
    }

    [Fact]
    public async Task An_api_key_can_prepare_a_run_but_cannot_submit_or_approve_it()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var owner = await _host.ClientForAsync(org.Owner);
        var created = await (await owner.PostFormAsync("/settings/api-keys", "create-key", new() { ["Input.Name"] = "payroll-bot", ["Input.Role"] = "FinanceManager" })).ReadPageAsync();
        var key = _host.NewClient().WithBearer(created.QuerySelector("code.copyable")!.TextContent.Trim());

        var runId = await key.CalculatedRunAsync();

        // Four-eyes needs two identifiable people; a key is not a person.
        Assert.Equal(HttpStatusCode.Forbidden, (await key.PostAsync($"/api/v1/payroll-runs/{runId}/submit")).StatusCode);
        await PayApi.Ok(owner.PostAsync($"/api/v1/payroll-runs/{runId}/submit"));
        Assert.Equal(HttpStatusCode.Forbidden, (await key.PostAsync($"/api/v1/payroll-runs/{runId}/approve")).StatusCode);
    }
}

[Collection("app")]
public sealed class PayrollConcurrencyTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task Approving_a_version_you_did_not_review_is_refused()
    {
        var org = await _host.CreateOrgAsync();
        var worker = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var runId = await finance.PendingRunAsync();
        var reviewed = (await admin.GetRunAsync(runId)).Version; // the approver opens the page …

        // … and before they click, the preparer recalculates and resubmits with different figures.
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));
        await PayApi.Ok(finance.PostJsonAsync($"/api/v1/payroll-runs/{runId}/adjustments", new { workerId = worker.WorkerId, kind = "Bonus", amount = 9_999, description = "Slipped in" }));
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit"));

        var stale = await admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve?expectedVersion={reviewed}");

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(PayrollRunStatus.PendingApproval, (await admin.GetRunAsync(runId)).Status);
        var current = (await admin.GetRunAsync(runId)).Version;
        await PayApi.Ok(admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve?expectedVersion={current}"));
    }

    [Fact]
    public async Task The_version_token_makes_the_second_of_two_overlapping_writes_fail()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var runId = await (await _host.ClientForAsync(org.Finance)).PendingRunAsync();

        // Two units of work load the same row, as two simultaneous requests would.
        await using var first = _host.Services.CreateAsyncScope();
        await using var second = _host.Services.CreateAsyncScope();
        using var pinFirst = first.ServiceProvider.GetRequiredService<ITenantContext>().Use(org.OrganizationId);
        using var pinSecond = second.ServiceProvider.GetRequiredService<ITenantContext>().Use(org.OrganizationId);
        var dbFirst = first.ServiceProvider.GetRequiredService<AppDbContext>();
        var dbSecond = second.ServiceProvider.GetRequiredService<AppDbContext>();
        var runFirst = await dbFirst.Set<PayrollRun>().SingleAsync(r => r.Id == runId);
        var runSecond = await dbSecond.Set<PayrollRun>().SingleAsync(r => r.Id == runId);

        runFirst.Reject("Rejected by the first approver", _host.Clock.Now);
        await dbFirst.SaveChangesAsync();
        runSecond.Approve(org.Admin.UserId, approverIsOwner: false, _host.Clock.Now); // legal on the stale copy
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => dbSecond.SaveChangesAsync());

        Assert.Equal(PayrollRunStatus.Draft, await _host.QueryAsync(org, db => db.Set<PayrollRun>().Where(r => r.Id == runId).Select(r => r.Status).SingleAsync()));
    }

    [Fact]
    public async Task Two_approvers_clicking_at_the_same_moment_produce_one_approval_and_one_invoice()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var owner = await _host.ClientForAsync(org.Owner);
        var runId = await finance.PendingRunAsync();

        var responses = await Task.WhenAll(
            admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve"),
            owner.PostAsync($"/api/v1/payroll-runs/{runId}/approve"),
            admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve"),
            owner.PostAsync($"/api/v1/payroll-runs/{runId}/approve"));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        // The losers see a conflict (stale version / unique index) or "already approved" — never a 500, never a second invoice.
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Conflict, HttpStatusCode.UnprocessableEntity }));
        Assert.Equal(1, await _host.QueryAsync(org, db => db.Set<ClientInvoice>().CountAsync()));
        Assert.Equal(1, await _host.QueryAsync(org, db => db.Set<InvoiceCounter>().Where(c => c.Series == "INV").Select(c => (int)c.LastNumber).SingleAsync())); // the losers' numbers were rolled back
        Assert.Equal(2, await _host.QueryAsync(org, db => db.Set<Payslip>().CountAsync(p => p.IsFinal)));
        Assert.Equal(1, await _host.QueryAsync(org, db => db.Set<AuditEntry>().CountAsync(a => a.Action == "payroll_run.approved")));
    }

    [Fact]
    public async Task Recalculating_from_two_browsers_at_once_leaves_exactly_one_payslip_per_person()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        await _host.AddWorkerAsync(org);
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var runId = await finance.CreateRunAsync("DE", 2026, 10);

        // First calculation from an empty run (the unique index decides), then recalculations (the version token decides).
        foreach (var _ in Enumerable.Range(0, 3))
        {
            var responses = await Task.WhenAll(
                finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"),
                admin.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"),
                finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));

            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.OK);
            Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }));
            var run = await finance.GetRunAsync(runId);
            Assert.Equal(3, run.Payslips.TotalCount);
            Assert.Equal(3, run.EmployeeCount);
            Assert.Equal(run.Payslips.Items.Sum(p => p.Net.Amount), run.TotalNet.Amount); // the run total matches the surviving payslips
            Assert.Equal(3, run.Payslips.Items.Select(p => p.WorkerId).Distinct().Count());
        }

        // No orphaned lines from the losing attempts.
        var payslipIds = (await finance.GetRunAsync(runId)).Payslips.Items.Select(p => p.Id).ToList();
        Assert.Equal(0, await _host.QueryAsync(org, db => db.Set<PayslipLine>().CountAsync(l => !payslipIds.Contains(l.PayslipId))));
    }
}

[Collection("app")]
public sealed class PayrollInputTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);
    private static readonly DateOnly MidOctober = new(2026, 10, 14);

    [Fact]
    public async Task Inputs_from_every_provider_land_on_the_payslip_and_are_marked_included_exactly_once()
    {
        var org = await _host.CreateOrgAsync();
        var worker = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var leave = _host.Inputs.Add(worker.WorkerId, PayrollInputKind.UnpaidLeaveDays, "Unpaid leave 12–13 Oct", MidOctober, quantity: 2m);
        var premium = _host.Inputs.Add(worker.WorkerId, PayrollInputKind.Deduction, "Health plan premium", MidOctober, 80m);
        var expense = _host.OtherInputs.Add(worker.WorkerId, PayrollInputKind.Reimbursement, "Conference travel", MidOctober, 120m, "USD"); // claimed in USD, paid in EUR
        var septemberExpense = _host.OtherInputs.Add(worker.WorkerId, PayrollInputKind.Reimbursement, "Old taxi", new DateOnly(2026, 9, 20), 30m);

        var runId = await finance.CalculatedRunAsync();

        var slip = (await finance.GetRunAsync(runId)).Payslips.Items.Single();
        Assert.Equal(4_545.45m, slip.Gross.Amount); // 5,000.00 − 454.55 for two unpaid days
        Assert.Equal(80.00m, slip.OtherDeductions.Amount);
        // USD 120 → EUR at the reference rate 1 / 1.08 = 0.92592593 → 111.11
        Assert.Equal(111.11m, slip.Reimbursements.Amount);
        Assert.Equal(4_545.45m - 952.28m - 548.89m - 80.00m + 111.11m, slip.Net.Amount);
        var detail = await (await finance.GetAsync($"/api/v1/payslips/{slip.Id}")).ReadJsonAsync<PayslipDetailDto>();
        Assert.Contains(detail.Lines, l => l.Category == PayLineCategory.Reimbursement && l.Description.Contains("120.00 USD at 0.92592593"));
        Assert.Empty(_host.Inputs.Included); // calculating marks nothing: the run may still be thrown away

        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit"));
        await PayApi.Ok(admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve"));

        Assert.Equal(runId, _host.Inputs.Included[leave]);
        Assert.Equal(runId, _host.Inputs.Included[premium]);
        Assert.Equal(runId, _host.OtherInputs.Included[expense]);
        Assert.False(_host.OtherInputs.Included.ContainsKey(septemberExpense)); // outside the period: untouched
        // Each provider was told about its own inputs only.
        Assert.DoesNotContain(expense, _host.Inputs.MarkCalls);
        Assert.DoesNotContain(leave, _host.OtherInputs.MarkCalls);

        // Next month the providers no longer offer them, so nothing is paid twice.
        var november = await finance.CalculatedRunAsync("DE", 2026, 11);
        var novemberSlip = (await finance.GetRunAsync(november)).Payslips.Items.Single();
        Assert.Equal(5_000.00m, novemberSlip.Gross.Amount);
        Assert.True(novemberSlip.Reimbursements.IsZero);
        Assert.True(novemberSlip.OtherDeductions.IsZero);
    }

    [Fact]
    public async Task An_input_withdrawn_after_calculation_blocks_submit_and_approve_until_recalculated()
    {
        var org = await _host.CreateOrgAsync();
        var worker = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var bonus = _host.Inputs.Add(worker.WorkerId, PayrollInputKind.Earning, "Referral bonus", MidOctober, 500m);
        var runId = await finance.CalculatedRunAsync();

        _host.Inputs.Withdraw(bonus); // e.g. the approval of the bonus was revoked in the other module
        var submit = await finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit");
        Assert.Equal(HttpStatusCode.Conflict, submit.StatusCode);
        Assert.Contains("Referral bonus", await submit.Content.ReadAsStringAsync());

        // Same protection at the last moment: withdrawn between submit and approve.
        var again = _host.Inputs.Add(worker.WorkerId, PayrollInputKind.Earning, "Spot award", MidOctober, 200m);
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit"));
        _host.Inputs.Withdraw(again);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve")).StatusCode);
        Assert.Equal(PayrollRunStatus.PendingApproval, (await finance.GetRunAsync(runId)).Status); // the failed approval changed nothing
        Assert.Equal(0, await _host.QueryAsync(org, db => db.Set<ClientInvoice>().CountAsync()));

        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit"));
        await PayApi.Ok(admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve"));
        Assert.Equal(5_000.00m, (await finance.GetRunAsync(runId)).TotalGross.Amount);
    }

    [Fact]
    public async Task An_input_that_appears_after_calculation_is_left_for_a_later_run()
    {
        var org = await _host.CreateOrgAsync();
        var worker = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var runId = await finance.CalculatedRunAsync();

        var late = _host.OtherInputs.Add(worker.WorkerId, PayrollInputKind.Reimbursement, "Late expense", MidOctober, 40m);
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit"));
        await PayApi.Ok((await _host.ClientForAsync(org.Admin)).PostAsync($"/api/v1/payroll-runs/{runId}/approve"));

        Assert.True((await finance.GetRunAsync(runId)).Payslips.Items.Single().Reimbursements.IsZero);
        Assert.False(_host.OtherInputs.Included.ContainsKey(late)); // not paid, so not marked: still available to be paid later
    }

    [Fact]
    public async Task Manual_adjustments_send_the_run_back_to_draft_and_are_validated()
    {
        var org = await _host.CreateOrgAsync();
        var german = await _host.AddWorkerAsync(org);
        var japanese = await _host.AddWorkerAsync(org, country: "JP", amount: 9_200_000m);
        var contractor = await _host.AddWorkerAsync(org, WorkerType.Contractor, "ES", 4_800m, "EUR");
        var finance = await _host.ClientForAsync(org.Finance);
        var runId = await finance.CalculatedRunAsync();
        var url = $"/api/v1/payroll-runs/{runId}/adjustments";

        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PostJsonAsync(url, new { workerId = japanese.WorkerId, kind = "Bonus", amount = 100, description = "Wrong country" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PostJsonAsync(url, new { workerId = contractor.WorkerId, kind = "Bonus", amount = 100, description = "Not an employee" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await finance.PostJsonAsync(url, new { workerId = Guid.NewGuid(), kind = "Bonus", amount = 100, description = "Nobody" })).StatusCode);
        var invalid = await finance.PostJsonAsync(url, new { kind = "Bonus", amount = 10.005, description = "" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var body = await invalid.Content.ReadAsStringAsync();
        Assert.Contains("workerId", body);
        Assert.Contains("amount", body);
        Assert.Contains("description", body);

        var created = await (await PayApi.Ok(finance.PostJsonAsync(url, new { workerId = german.WorkerId, kind = "Bonus", amount = 1_000, description = "Quarterly bonus" }))).ReadJsonAsync<PayApi.IdResponse>();
        var run = await finance.GetRunAsync(runId);
        Assert.Equal(PayrollRunStatus.Draft, run.Status); // stale figures cannot be submitted
        Assert.Equal("invalid_transition", await (await finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit")).ProblemCodeAsync());

        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));
        Assert.Equal(6_000.00m, (await finance.GetRunAsync(runId)).TotalGross.Amount);

        Assert.Equal(HttpStatusCode.NoContent, (await finance.DeleteAsync($"{url}/{created.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await finance.DeleteAsync($"{url}/{created.Id}")).StatusCode);
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));
        Assert.Equal(5_000.00m, (await finance.GetRunAsync(runId)).TotalGross.Amount);

        // Yen has no decimals: 1000.5 JPY is not an amount.
        var japanRun = await finance.CreateRunAsync("JP", 2026, 10);
        Assert.Equal(HttpStatusCode.BadRequest, (await finance.PostJsonAsync($"/api/v1/payroll-runs/{japanRun}/adjustments", new { workerId = japanese.WorkerId, kind = "Allowance", amount = 1000.5, description = "Commuting" })).StatusCode);
        await PayApi.Ok(finance.PostJsonAsync($"/api/v1/payroll-runs/{japanRun}/adjustments", new { workerId = japanese.WorkerId, kind = "Reimbursement", amount = 12_000, description = "Home office" }));
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{japanRun}/calculate"));
        Assert.Equal(587_891m, (await finance.GetRunAsync(japanRun)).TotalNet.Amount); // 575,891 + 12,000, all whole yen
    }

    [Fact]
    public async Task A_hire_activated_after_calculation_blocks_submission_until_the_run_is_recalculated()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var runId = await finance.CalculatedRunAsync();

        await _host.AddWorkerAsync(org, startDate: new DateOnly(2026, 10, 19)); // People activates someone who started mid-month

        var submit = await finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit");
        Assert.Equal(HttpStatusCode.Conflict, submit.StatusCode);
        Assert.Contains("workforce changed", await submit.Content.ReadAsStringAsync());

        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));
        var run = await finance.GetRunAsync(runId);
        Assert.Equal(2, run.EmployeeCount);
        Assert.Contains(run.Payslips.Items, p => p.Variance == PayVariance.New && p.PaidDays == 10 && p.Gross.Amount == 2_272.73m);
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit"));
    }
}
