using System.Net;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Pay;
using Waypoint.Domain.Pay;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.Pay;

[Collection("app")]
public sealed class PayrollFlowTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task A_run_goes_from_draft_to_paid_and_bills_the_client_on_the_way()
    {
        var org = await _host.CreateOrgAsync();
        var worker = await _host.AddWorkerAsync(org); // Germany, EUR 60,000, started January 2025
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var admin = await _host.ClientForAsync(org.Admin);

        var runId = await finance.CreateRunAsync("DE", 2026, 10);
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));

        // Worked example (see GrossToNetTests for the arithmetic): 5,000.00 gross, 1,047.50 social, 656.68 tax.
        var calculated = await finance.GetRunAsync(runId);
        Assert.Equal(PayrollRunStatus.Calculated, calculated.Status);
        var row = Assert.Single(calculated.Payslips.Items);
        Assert.Equal(5_000.00m, row.Gross.Amount);
        Assert.Equal(3_295.82m, row.Net.Amount);
        Assert.Equal(6_107.50m, calculated.TotalCost.Amount);

        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/submit"));
        Assert.Equal("four_eyes", await (await finance.PostAsync($"/api/v1/payroll-runs/{runId}/approve")).ProblemCodeAsync());
        var approval = await (await PayApi.Ok(admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve"))).ReadJsonAsync<ApprovedPayrollRun>();
        Assert.Equal("INV-0001", approval.InvoiceNumber);

        // The client is invoiced in USD at the captured rate (reference EUR→USD 1.08): 6,107.50 × 1.08 = 6,596.10, plus the 599.00 fee.
        var invoice = await (await finance.GetAsync($"/api/v1/invoices/{approval.ClientInvoiceId}")).ReadJsonAsync<ClientInvoiceDetailDto>();
        Assert.Equal(ClientInvoiceDisplayStatus.Issued, invoice.Status);
        Assert.Equal(6_596.10m, invoice.Lines.Single(l => l.Kind == ClientInvoiceLineKind.PayrollFunding).Amount.Amount);
        Assert.Equal(1.08m, invoice.Lines.Single(l => l.Kind == ClientInvoiceLineKind.PayrollFunding).FxRate);
        Assert.Equal(7_195.10m, invoice.Total.Amount);

        // Funding before payout.
        var unfunded = await finance.PostAsync($"/api/v1/payroll-runs/{runId}/pay");
        Assert.Equal(HttpStatusCode.Conflict, unfunded.StatusCode);

        await PayApi.Ok(ops.PostJsonAsync($"/api/v1/invoices/{invoice.Id}/payments", new { amount = 7_195.10m, receivedOn = "2026-11-16", reference = "WIRE-1" }));
        await PayApi.Ok(finance.PostAsync($"/api/v1/payroll-runs/{runId}/pay"));
        Assert.Equal(PayrollRunStatus.Approved, (await finance.GetRunAsync(runId)).Status); // payout is asynchronous

        await _host.DispatchOutboxAsync();

        var paid = await finance.GetRunAsync(runId);
        Assert.Equal(PayrollRunStatus.Paid, paid.Status);
        Assert.Equal(PaymentStatus.Succeeded, paid.Payslips.Items.Single().PaymentStatus);
        var payment = await _host.QueryAsync(org, db => db.Set<Payment>().SingleAsync(p => p.WorkerId == worker.WorkerId));
        Assert.Equal(3_295.82m, payment.Amount.Amount);
        Assert.True(_host.Ledger.WasExecuted(payment.IdempotencyKey));
    }
}
