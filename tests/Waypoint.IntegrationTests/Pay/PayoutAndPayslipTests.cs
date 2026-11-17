using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Application.Pay;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Pay;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.Pay;

[Collection("app")]
public sealed class PayrollPayoutTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    private async Task<(TestOrg Org, HttpClient Finance, Guid RunId, TestWorker[] Workers)> FundedRunAsync(int workers = 2)
    {
        var org = await _host.CreateOrgAsync();
        var people = new List<TestWorker>();
        for (var i = 0; i < workers; i++)
        {
            people.Add(await _host.AddWorkerAsync(org));
        }

        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var approval = await PayApi.ApprovedRunAsync(finance, await _host.ClientForAsync(org.Admin));
        await ops.FundAsync(approval.ClientInvoiceId);
        return (org, finance, approval.RunId, people.ToArray());
    }

    private Task<List<Payment>> PaymentsAsync(TestOrg org) => _host.QueryAsync(org, db => db.Set<Payment>().OrderBy(p => p.Id).ToListAsync());

    [Fact]
    public async Task Clicking_pay_twice_creates_one_payment_per_payslip_and_moves_money_once()
    {
        var (org, finance, runId, _) = await FundedRunAsync();

        var first = await (await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/pay"))).ReadJsonAsync<PayoutRequested>();
        var second = await (await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/pay"))).ReadJsonAsync<PayoutRequested>();
        await _host.DispatchOutboxAsync();
        await _host.DispatchOutboxAsync(); // delivering again changes nothing

        Assert.Equal(2, first.NewPayments);
        Assert.Equal(0, second.NewPayments);
        var payments = await PaymentsAsync(org);
        Assert.Equal(2, payments.Count);
        Assert.All(payments, p =>
        {
            Assert.Equal(PaymentStatus.Succeeded, p.Status);
            Assert.Equal(1, _host.Ledger.CallCount(p.IdempotencyKey)); // the provider was asked exactly once per payslip
        });
        Assert.Equal(PayrollRunStatus.Paid, (await finance.GetRunAsync(runId)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await finance.PostAsync($"/api/v1/payroll-runs/{runId}/pay")).StatusCode); // already paid
    }

    [Fact]
    public async Task Parallel_pay_requests_cannot_create_duplicate_payments()
    {
        var (org, finance, runId, _) = await FundedRunAsync(3);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => finance.PostAsync($"/api/v1/payroll-runs/{runId}/pay")));
        await _host.DispatchOutboxAsync();

        Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }));
        var payments = await PaymentsAsync(org);
        Assert.Equal(3, payments.Count); // the unique idempotency key is the guard
        Assert.Equal(3, payments.Select(p => p.TargetId).Distinct().Count());
        Assert.All(payments, p => Assert.Equal(1, _host.Ledger.CallCount(p.IdempotencyKey)));
    }

    [Fact]
    public async Task A_declined_payment_keeps_the_run_open_and_a_retry_reuses_the_same_key()
    {
        var (org, finance, runId, workers) = await FundedRunAsync();
        var slips = (await finance.GetRunAsync(runId)).Payslips.Items;
        var unlucky = slips.Single(s => s.WorkerId == workers[1].WorkerId);
        var key = Payment.KeyFor(PaymentPurpose.Payslip, unlucky.Id);
        _host.Ledger.Script(key, SimulatedOutcome.Decline);

        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/pay"));
        await _host.DispatchOutboxAsync();

        var run = await finance.GetRunAsync(runId);
        Assert.Equal(PayrollRunStatus.Approved, run.Status); // not "paid" while anyone is unpaid
        Assert.Equal((1, 1), (run.Payments.Succeeded, run.Payments.Failed));
        var failure = Assert.Single(run.Payments.Failures);
        Assert.Equal("beneficiary_account_rejected", failure.FailureCode);
        Assert.False(_host.Ledger.WasExecuted(key));
        Assert.Contains(await _host.QueryAsync(org, db => db.Set<Notification>().Where(n => n.UserId == org.Finance.UserId).ToListAsync()), n => n.Title == "Payroll payments failed");

        // Retry just that payment.
        Assert.Equal(HttpStatusCode.NoContent, (await finance.PostAsync($"/api/v1/payments/{failure.PaymentId}/retry")).StatusCode);
        await _host.DispatchOutboxAsync();

        var payment = (await PaymentsAsync(org)).Single(p => p.Id == failure.PaymentId);
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
        Assert.Equal(key, payment.IdempotencyKey);
        Assert.Equal(2, payment.Attempts);
        Assert.Equal(PayrollRunStatus.Paid, (await finance.GetRunAsync(runId)).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await finance.PostAsync($"/api/v1/payments/{failure.PaymentId}/retry")).StatusCode); // a succeeded payment is never retried
    }

    [Fact]
    public async Task When_the_provider_pays_but_the_answer_is_lost_the_retry_does_not_pay_again()
    {
        var (org, finance, runId, _) = await FundedRunAsync(1);
        var slip = (await finance.GetRunAsync(runId)).Payslips.Items.Single();
        var key = Payment.KeyFor(PaymentPurpose.Payslip, slip.Id);
        _host.Ledger.Script(key, SimulatedOutcome.SucceedThenLoseResponse);

        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/pay"));
        await _host.DispatchOutboxAsync(); // the handler throws: outcome unknown

        Assert.True(_host.Ledger.WasExecuted(key)); // money moved …
        Assert.Equal(PaymentStatus.Pending, (await PaymentsAsync(org)).Single().Status); // … but we do not know it yet
        Assert.Equal(PayrollRunStatus.Approved, (await finance.GetRunAsync(runId)).Status);

        await _host.DispatchOutboxAsync(); // too early: the outbox backs off before retrying
        Assert.Equal(1, _host.Ledger.CallCount(key));

        _host.Clock.Advance(TimeSpan.FromSeconds(11));
        await _host.DispatchOutboxAsync();

        var payment = (await PaymentsAsync(org)).Single();
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
        Assert.Equal(2, _host.Ledger.CallCount(key)); // asked twice …
        Assert.StartsWith("SIM-", payment.ProviderReference); // … answered with the original result, paid once
        Assert.Equal(PayrollRunStatus.Paid, (await finance.GetRunAsync(runId)).Status);
    }

    [Fact]
    public async Task A_provider_timeout_leaves_the_payment_pending_and_the_outbox_retries_it()
    {
        var (org, finance, runId, _) = await FundedRunAsync(1);
        var key = Payment.KeyFor(PaymentPurpose.Payslip, (await finance.GetRunAsync(runId)).Payslips.Items.Single().Id);
        _host.Ledger.Script(key, SimulatedOutcome.Timeout, SimulatedOutcome.Timeout);

        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/pay"));
        await _host.DispatchOutboxAsync();
        Assert.Equal(PaymentStatus.Pending, (await PaymentsAsync(org)).Single().Status);
        Assert.False(_host.Ledger.WasExecuted(key));
        // While it is pending, nobody can start a second payout or retry it by hand.
        Assert.Equal(0, (await (await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/pay"))).ReadJsonAsync<PayoutRequested>()).NewPayments);

        _host.Clock.Advance(TimeSpan.FromSeconds(11));
        await _host.DispatchOutboxAsync(); // second timeout
        _host.Clock.Advance(TimeSpan.FromSeconds(21));
        await _host.DispatchOutboxAsync();

        Assert.Equal(PaymentStatus.Succeeded, (await PaymentsAsync(org)).Single().Status);
        Assert.True(_host.Ledger.WasExecuted(key));
        Assert.Equal(PayrollRunStatus.Paid, (await finance.GetRunAsync(runId)).Status);
    }

    [Fact]
    public async Task Payroll_is_not_paid_out_until_the_client_has_funded_it()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var approval = await PayApi.ApprovedRunAsync(finance, await _host.ClientForAsync(org.Admin));
        var invoice = await finance.GetInvoiceAsync(approval.ClientInvoiceId);

        var unfunded = await finance.PostAsync($"/api/v1/payroll-runs/{approval.RunId}/pay");
        await PayApi.Ok(ops.PostJsonAsync($"/api/v1/invoices/{invoice.Id}/payments", new { amount = invoice.Total.Amount - 100m, receivedOn = "2026-11-16", reference = "PART-1" }));
        var partlyFunded = await finance.PostAsync($"/api/v1/payroll-runs/{approval.RunId}/pay");

        Assert.Equal(HttpStatusCode.Conflict, unfunded.StatusCode);
        Assert.Contains(approval.InvoiceNumber, await unfunded.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, partlyFunded.StatusCode);
        Assert.Contains("100.00 USD outstanding", await partlyFunded.Content.ReadAsStringAsync());
        Assert.Empty(await PaymentsAsync(org));
    }
}

[Collection("app")]
public sealed class PayslipTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task An_employee_sees_only_their_own_final_payslips_with_year_to_date_totals()
    {
        var org = await _host.CreateOrgAsync();
        var lukas = await _host.AddWorkerAsync(org);
        var other = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var september = await PayApi.ApprovedRunAsync(finance, admin, "DE", 2026, 9);
        var october = await PayApi.ApprovedRunAsync(finance, admin, "DE", 2026, 10);
        await finance.CalculatedRunAsync("DE", 2026, 11); // a working copy: must stay invisible
        var employee = await _host.ClientForAsync(lukas.Login!);

        var mine = await (await employee.GetAsync("/api/v1/payslips/mine")).ReadJsonAsync<PagedResult<PayslipSummaryDto>>();

        Assert.Equal(new[] { 10, 9 }, mine.Items.Select(p => p.Month)); // newest first, November is not final
        Assert.All(mine.Items, p => Assert.Equal(lukas.WorkerId, p.WorkerId));
        var detail = await (await employee.GetAsync($"/api/v1/payslips/{mine.Items[0].Id}")).ReadJsonAsync<PayslipDetailDto>();
        Assert.True(detail.IsOwn);
        Assert.Equal(2, detail.YearToDate.Payslips);
        Assert.Equal(10_000.00m, detail.YearToDate.Gross.Amount);
        Assert.Equal(6_591.64m, detail.YearToDate.Net.Amount); // 2 × 3,295.82
        Assert.Equal(detail.Gross.Amount, detail.Lines.Where(l => l.Category == PayLineCategory.Earning).Sum(l => l.Amount.Amount));

        var othersSlip = (await finance.GetRunAsync(october.RunId)).Payslips.Items.Single(p => p.WorkerId == other.WorkerId).Id;
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/api/v1/payslips/{othersSlip}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/me/pay/payslips/{othersSlip}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await employee.GetAsync($"/payroll/payslips/{othersSlip}")).StatusCode);

        // Staff with payroll.read see everything, filtered and paged.
        var all = await (await finance.GetAsync($"/api/v1/payslips?workerId={other.WorkerId}&year=2026&pageSize=1")).ReadJsonAsync<PagedResult<PayslipSummaryDto>>();
        Assert.Equal(3, all.TotalCount);
        Assert.Single(all.Items);
        Assert.NotEqual(Guid.Empty, september.RunId);
    }

    [Fact]
    public async Task The_payslip_and_my_pay_pages_render_for_the_employee()
    {
        var org = await _host.CreateOrgAsync();
        var worker = await _host.AddWorkerAsync(org, country: "JP", amount: 9_200_000m);
        var finance = await _host.ClientForAsync(org.Finance);
        var approval = await PayApi.ApprovedRunAsync(finance, await _host.ClientForAsync(org.Admin), "JP");
        var employee = await _host.ClientForAsync(worker.Login!);

        var myPay = await employee.GetPageAsync("/me/pay");
        var link = myPay.QuerySelector("table a[href^='/me/pay/payslips/']")!.GetAttribute("href")!;
        var payslip = await employee.GetPageAsync(link);

        Assert.Contains("October 2026", myPay.Text());
        Assert.Contains("575,891 JPY", myPay.Text()); // whole yen, no decimals
        var text = payslip.Text();
        Assert.Contains("Net pay 575,891 JPY", text);
        Assert.Contains("Employees' pension", text);
        Assert.Contains("59,475 JPY", text);
        Assert.Contains("Year to date", text);
        Assert.DoesNotContain(".00 JPY", text);
        Assert.Equal("/me/pay", payslip.QuerySelector("a.back-link")!.GetAttribute("href"));

        // The same payslip through the staff route, for finance.
        var staff = await finance.GetPageAsync(link.Replace("/me/pay/payslips/", "/payroll/payslips/"));
        Assert.Equal($"/payroll/runs/{approval.RunId}", staff.QuerySelector("a.back-link")!.GetAttribute("href"));
        // A contractor or an unlinked staff member has no /me/pay.
        Assert.StartsWith("/forbidden", (await finance.GetAsync("/me/pay")).RedirectPath());
    }
}

[Collection("app")]
public sealed class FinalPayTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task A_leavers_last_month_is_prorated_and_they_are_not_paid_afterwards()
    {
        var org = await _host.CreateOrgAsync();
        var leaver = await _host.AddWorkerAsync(org);
        var stayer = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var octoberRun = await finance.PendingRunAsync("DE", 2026, 10); // calculated and submitted with a full month for both

        // People agrees an end date of Friday 9 October (7 of 22 working days). The event reaches Pay through the outbox.
        await _host.ChangeWorkerAsync(org, leaver.WorkerId, w => w.BeginOffboarding(new DateOnly(2026, 10, 9), "Resignation"));
        await _host.DispatchOutboxAsync();

        var stale = await finance.GetRunAsync(octoberRun);
        Assert.Equal(PayrollRunStatus.Draft, stale.Status);
        Assert.Contains("last working day is 9 Oct 2026", stale.ReturnedReason);
        var notice = Assert.Single(await _host.QueryAsync(org, db => db.Set<Notification>().Where(n => n.UserId == org.Finance.UserId && n.Title.StartsWith("Final pay")).ToListAsync()));
        Assert.Contains("7 of 22 working days", notice.Body);

        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{octoberRun}/calculate"));
        var october = await finance.GetRunAsync(octoberRun);
        var finalSlip = october.Payslips.Items.Single(p => p.WorkerId == leaver.WorkerId);
        Assert.Equal((7, 22), (finalSlip.PaidDays, finalSlip.WorkingDays));
        Assert.Equal(1_590.91m, finalSlip.Gross.Amount);
        Assert.Equal(5_000.00m, october.Payslips.Items.Single(p => p.WorkerId == stayer.WorkerId).Gross.Amount);

        // The engagement ends; November's run does not include them.
        await _host.ChangeWorkerAsync(org, leaver.WorkerId, w => w.End());
        await _host.DispatchOutboxAsync();
        Assert.Equal(PayrollRunStatus.Calculated, (await finance.GetRunAsync(octoberRun)).Status); // already prorated: "worker.ended" does not send it back again
        var november = await finance.GetRunAsync(await finance.CalculatedRunAsync("DE", 2026, 11));
        Assert.Equal(stayer.WorkerId, Assert.Single(november.Payslips.Items).WorkerId);

        // The overview lists them as a leaver with their final period.
        var overview = await (await finance.GetAsync("/api/v1/payroll-runs")).ReadJsonAsync<PayrollOverviewDto>();
        var listed = Assert.Single(overview.Leavers);
        Assert.Equal((leaver.WorkerId, 2026, 10, octoberRun), (listed.WorkerId, listed.FinalYear, listed.FinalMonth, listed.FinalRunId!.Value));
    }

    [Fact]
    public async Task An_end_date_inside_an_already_approved_month_flags_the_overpayment_once()
    {
        var org = await _host.CreateOrgAsync();
        var leaver = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var approval = await PayApi.ApprovedRunAsync(finance, await _host.ClientForAsync(org.Admin), "DE", 2026, 10); // paid for all 22 days

        await _host.ChangeWorkerAsync(org, leaver.WorkerId, w => w.BeginOffboarding(new DateOnly(2026, 10, 16), "Dismissal, back-dated"));
        await _host.DispatchOutboxAsync();

        // The approved run and its payslip are untouched …
        var run = await finance.GetRunAsync(approval.RunId);
        Assert.Equal(PayrollRunStatus.Approved, run.Status);
        Assert.Equal(22, run.Payslips.Items.Single().PaidDays);
        // … and payroll is told there is money to recover.
        var notices = await _host.QueryAsync(org, db => db.Set<Notification>().Where(n => n.UserId == org.Finance.UserId && n.Title.StartsWith("Possible overpayment")).ToListAsync());
        Assert.Contains("22 working days", Assert.Single(notices).Body);

        // At-least-once delivery: the same event handled again must not notify again.
        var message = await _host.QueryAsync(org, db => db.Set<OutboxMessage>().Where(m => m.OrganizationId == org.OrganizationId && m.EventType == "worker.offboarding_started").SingleAsync());
        await _host.InOrgAsync(org.OrganizationId, async sp =>
        {
            var handler = sp.GetServices<IOutboxSubscriber>().OfType<FinalPayHandler>().Single();
            await handler.HandleAsync(new OutboxEnvelope(message.Id, message.OrganizationId, message.EventType, message.PayloadJson, message.OccurredAt), CancellationToken.None);
            await sp.GetRequiredService<AppDbContext>().SaveChangesAsync();
        });
        Assert.Single(await _host.QueryAsync(org, db => db.Set<Notification>().Where(n => n.UserId == org.Finance.UserId && n.Title.StartsWith("Possible overpayment")).ToListAsync()));
        Assert.Equal(1, await _host.QueryAsync(org, db => db.Set<PayEventReceipt>().CountAsync(r => r.MessageId == message.Id)));
    }

    [Fact]
    public async Task A_contractor_leaving_does_not_touch_payroll()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var contractor = await _host.AddWorkerAsync(org, WorkerType.Contractor, "DE", 4_000m, "EUR");
        var finance = await _host.ClientForAsync(org.Finance);
        var runId = await finance.CalculatedRunAsync();

        await _host.ChangeWorkerAsync(org, contractor.WorkerId, w => w.BeginOffboarding(new DateOnly(2026, 10, 9), "Project finished"));
        await _host.DispatchOutboxAsync();

        Assert.Equal(PayrollRunStatus.Calculated, (await finance.GetRunAsync(runId)).Status);
    }
}

[Collection("app")]
public sealed class PayrollPageTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task The_whole_run_can_be_driven_through_the_pages()
    {
        var org = await _host.CreateOrgAsync();
        var worker = await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records the client's payment
        var admin = await _host.ClientForAsync(org.Admin);

        // /payroll lists the upcoming month with a "Start run" button per country.
        var payroll = await finance.GetPageAsync("/payroll");
        Assert.Contains("November 2026", payroll.Text());
        Assert.Contains("Germany", payroll.Text());
        var runUrl = await finance.PostFormExpectingRedirectAsync("/payroll", "start-DE-2026-11", []);
        Assert.StartsWith("/payroll/runs/", runUrl);

        // Calculate.
        Assert.Equal(runUrl, await finance.PostFormExpectingRedirectAsync(runUrl, "calculate", []));
        var calculated = await finance.GetPageAsync(runUrl);
        Assert.Contains("Calculated 1 payslip(s).", calculated.Text()); // flash
        Assert.Contains("3,295.82 EUR", calculated.Text());
        Assert.Contains("New this month", calculated.Text()); // no October run to compare with

        // An invalid adjustment re-renders the form with every error; a valid one sends the run back to draft.
        var invalid = await finance.PostFormAsync(runUrl, "add-adjustment", new() { ["Adjustment.WorkerId"] = "", ["Adjustment.Kind"] = "Bonus", ["Adjustment.Amount"] = "abc", ["Adjustment.Description"] = "" });
        Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
        Assert.Equal(3, (await invalid.ReadPageAsync()).QuerySelectorAll(".field-error").Length);
        await finance.PostFormExpectingRedirectAsync(runUrl, "add-adjustment", new() { ["Adjustment.WorkerId"] = worker.WorkerId.ToString(), ["Adjustment.Kind"] = "Bonus", ["Adjustment.Amount"] = "1,000.00", ["Adjustment.Description"] = "Quarterly bonus" });
        Assert.Contains("Back in draft", (await finance.GetPageAsync(runUrl)).Text());
        await finance.PostFormExpectingRedirectAsync(runUrl, "calculate", []);
        Assert.Contains("6,000.00 EUR", (await finance.GetPageAsync(runUrl)).Text());

        // Submit; the preparer sees the four-eyes notice and their approve attempt fails on the page.
        await finance.PostFormExpectingRedirectAsync(runUrl, "submit", []);
        var pending = await finance.GetPageAsync(runUrl);
        Assert.Contains("someone else with approval rights has to approve it", pending.Text());
        var ownApproval = await finance.PostFormAsync(runUrl, "approve", []);
        Assert.Equal(HttpStatusCode.OK, ownApproval.StatusCode);
        Assert.Contains("You submitted this run", (await ownApproval.ReadPageAsync()).QuerySelector(".alert-danger")!.TextContent);

        // The approver rejects without a reason (error), then with one; the preparer recalculates and resubmits; approval succeeds.
        var noReason = await admin.PostFormAsync(runUrl, "reject", new() { ["Step.Reason"] = "" });
        Assert.Contains("Reason is required.", (await noReason.ReadPageAsync()).Text());
        await admin.PostFormExpectingRedirectAsync(runUrl, "reject", new() { ["Step.Reason"] = "Please double-check the bonus" });
        Assert.Contains("Please double-check the bonus", (await finance.GetPageAsync(runUrl)).Text());
        await finance.PostFormExpectingRedirectAsync(runUrl, "calculate", []);
        await finance.PostFormExpectingRedirectAsync(runUrl, "submit", []);
        await admin.PostFormExpectingRedirectAsync(runUrl, "approve", []);
        var approved = await admin.GetPageAsync(runUrl);
        Assert.Contains("Payroll approved. Payslips are final and the client was invoiced (INV-0001).", approved.Text());
        Assert.Contains("Not funded yet", approved.Text());
        Assert.Null(approved.QuerySelector("input[name='_handler'][value='pay']")); // no pay button until funded
        Assert.Null(approved.QuerySelector("input[name='_handler'][value='add-adjustment']"));

        // Waypoint operations records the client's payment on the invoice page; then finance pays through the run page.
        var invoiceUrl = approved.QuerySelector("a[href^='/billing/invoices/']")!.GetAttribute("href")!;
        var invoicePage = await ops.GetPageAsync(invoiceUrl);
        var outstanding = invoicePage.QuerySelector("#amount")!.GetAttribute("value")!;
        await ops.PostFormExpectingRedirectAsync(invoiceUrl, "record-payment", new() { ["Payment.Amount"] = outstanding, ["Payment.ReceivedOn"] = "2026-11-16", ["Payment.Reference"] = "WIRE-9" });
        await finance.PostFormExpectingRedirectAsync(runUrl, "pay", []);
        Assert.Contains("payment(s) are being processed", (await finance.GetPageAsync(runUrl)).Text());
        await _host.DispatchOutboxAsync();
        var paid = await finance.GetPageAsync(runUrl);
        Assert.Contains("Completed", paid.Text());
        Assert.Contains("Succeeded", paid.Text());
    }

    [Fact]
    public async Task A_stale_page_cannot_approve_and_a_failed_payment_can_be_retried_from_the_page()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var admin = await _host.ClientForAsync(org.Admin);
        var runId = await finance.PendingRunAsync();
        var runUrl = $"/payroll/runs/{runId}";

        // The approver's page was rendered before a recalculation: its hidden version is stale.
        var openedPage = await admin.GetPageAsync(runUrl);
        var approveForm = openedPage.Forms.Single(f => f.QuerySelector("input[name='_handler'][value='approve']") is not null);
        var staleFields = approveForm.QuerySelectorAll("input[type='hidden']").Select(i => new KeyValuePair<string, string>(i.GetAttribute("name")!, i.GetAttribute("value") ?? "")).ToList();
        Assert.Contains(staleFields, f => f.Key == "Step.Version");
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit"));
        var stale = await admin.PostAsync(runUrl, new FormUrlEncodedContent(staleFields)); // the browser posts what it rendered earlier
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.Contains("changed since you opened it", (await stale.ReadPageAsync()).QuerySelector(".alert-danger")!.TextContent);

        await admin.PostFormExpectingRedirectAsync(runUrl, "approve", []); // the form now carries the current version
        var run = await finance.GetRunAsync(runId);
        await ops.FundAsync(run.Invoice!.Id);
        _host.Ledger.Script(Payment.KeyFor(PaymentPurpose.Payslip, run.Payslips.Items.Single().Id), SimulatedOutcome.Decline);
        await finance.PostFormExpectingRedirectAsync(runUrl, "pay", []);
        await _host.DispatchOutboxAsync();

        var failed = await finance.GetPageAsync(runUrl);
        Assert.Contains("Failed payments", failed.Text());
        Assert.Contains("The beneficiary bank rejected the transfer", failed.Text());
        var retryForm = failed.QuerySelector("input[name='_handler'][value^='retry-']")!.GetAttribute("value")!;
        await finance.PostFormExpectingRedirectAsync(runUrl, retryForm, []);
        await _host.DispatchOutboxAsync();
        Assert.Equal(PayrollRunStatus.Paid, (await finance.GetRunAsync(runId)).Status);
    }

    [Fact]
    public async Task The_payroll_overview_filters_pages_and_validates_the_start_form()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        await _host.AddWorkerAsync(org, country: "FR", amount: 72_000m);
        var finance = await _host.ClientForAsync(org.Finance);
        await finance.CalculatedRunAsync("DE", 2026, 10);
        await finance.CalculatedRunAsync("FR", 2026, 10);

        var filtered = await finance.GetPageAsync("/payroll?country=FR&year=2026");
        var rows = filtered.QuerySelectorAll("table")[^1].QuerySelectorAll("tbody tr");
        Assert.Single(rows);
        Assert.Contains("France", rows[0].TextContent);
        Assert.Contains("No runs match this filter", (await finance.GetPageAsync("/payroll?year=2019")).Text());

        var duplicate = await finance.PostFormAsync("/payroll", "create-run", new() { ["Input.CountryCode"] = "DE", ["Input.Year"] = "2026", ["Input.Month"] = "10" });
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.Contains("already a payroll run for Germany, October 2026", (await duplicate.ReadPageAsync()).QuerySelector(".alert-danger")!.TextContent);
        var invalid = await finance.PostFormAsync("/payroll", "create-run", new() { ["Input.CountryCode"] = "", ["Input.Year"] = "2030", ["Input.Month"] = "1" });
        Assert.Equal(2, (await invalid.ReadPageAsync()).QuerySelectorAll(".field-error").Length);
        Assert.StartsWith("/payroll/runs/", await finance.PostFormExpectingRedirectAsync("/payroll", "create-run", new() { ["Input.CountryCode"] = "DE", ["Input.Year"] = "2026", ["Input.Month"] = "9" }));
    }
}
