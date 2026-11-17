using System.Text;
using Waypoint.Application.Common;
using Waypoint.Application.Pay;
using Waypoint.Domain.Pay;

namespace Waypoint.Web.Api;

/// <summary>
/// The Pay module's JSON API. Thin on purpose: bind → one use case → DTO. Permissions, validation and tenancy
/// live in the use cases, so these endpoints and the pages can never disagree about a rule.
/// </summary>
public sealed class PayEndpoints : IEndpointModule
{
    public sealed record AdjustmentRequest(Guid? WorkerId, PayrollAdjustmentKind Kind, decimal? Amount, string? Description);

    public sealed record ReasonRequest(string? Reason);

    public sealed record ClientPaymentRequest(decimal? Amount, DateOnly? ReceivedOn, string? Reference);

    public sealed record CreditNoteRequest(decimal? Amount, string? Reason);

    public void Map(RouteGroupBuilder api)
    {
        MapPayroll(api);
        MapContractorInvoices(api);
        MapBilling(api);
    }

    private static void MapPayroll(RouteGroupBuilder api)
    {
        var runs = api.MapGroup("/payroll-runs").WithTags("Payroll runs");
        runs.MapGet("/", (string? country, int? year, int? page, int? pageSize, ListPayrollRuns useCase, CancellationToken ct) =>
            useCase.Handle(country, year, Page(page, pageSize), ct)).WithSummary("Upcoming payrolls, leavers and a page of runs.");
        runs.MapPost("/", async (CreatePayrollRunCommand command, CreatePayrollRun useCase, CancellationToken ct) =>
        {
            var id = await useCase.Handle(command, ct);
            return Results.Created($"/api/v1/payroll-runs/{id}", new { id });
        }).WithSummary("Start the run for one country and month.");
        runs.MapGet("/{runId:guid}", (Guid runId, int? page, int? pageSize, GetPayrollRun useCase, CancellationToken ct) =>
            useCase.Handle(runId, Page(page, pageSize ?? 50), ct));
        runs.MapPost("/{runId:guid}/calculate", (Guid runId, uint? expectedVersion, CalculatePayrollRun useCase, CancellationToken ct) =>
            useCase.Handle(new RunVersionCommand(runId, expectedVersion), ct)).WithSummary("(Re)calculate every payslip. Allowed until the run is approved.");
        runs.MapPost("/{runId:guid}/adjustments", async (Guid runId, AdjustmentRequest body, AddPayrollAdjustment useCase, CancellationToken ct) =>
        {
            var id = await useCase.Handle(new AddPayrollAdjustmentCommand(runId, body.WorkerId, body.Kind, body.Amount, body.Description ?? ""), ct);
            return Results.Created($"/api/v1/payroll-runs/{runId}", new { id });
        });
        runs.MapDelete("/{runId:guid}/adjustments/{adjustmentId:guid}", async (Guid runId, Guid adjustmentId, RemovePayrollAdjustment useCase, CancellationToken ct) =>
        {
            await useCase.Handle(runId, adjustmentId, ct);
            return Results.NoContent();
        });
        runs.MapPost("/{runId:guid}/submit", async (Guid runId, uint? expectedVersion, SubmitPayrollRun useCase, CancellationToken ct) =>
        {
            await useCase.Handle(new RunVersionCommand(runId, expectedVersion), ct);
            return Results.NoContent();
        });
        runs.MapPost("/{runId:guid}/approve", (Guid runId, uint? expectedVersion, ApprovePayrollRun useCase, CancellationToken ct) =>
            useCase.Handle(new RunVersionCommand(runId, expectedVersion), ct)).WithSummary("Approve (four-eyes). Finalises payslips and issues the client invoice in one transaction.");
        runs.MapPost("/{runId:guid}/reject", async (Guid runId, uint? expectedVersion, ReasonRequest body, RejectPayrollRun useCase, CancellationToken ct) =>
        {
            await useCase.Handle(new RejectPayrollRunCommand(runId, body.Reason ?? "", expectedVersion), ct);
            return Results.NoContent();
        });
        runs.MapPost("/{runId:guid}/pay", (Guid runId, PayPayrollRun useCase, CancellationToken ct) => useCase.Handle(runId, ct))
            .WithSummary("Request payout of net pay. Idempotent; also retries failed payments.");

        var payslips = api.MapGroup("/payslips").WithTags("Payslips");
        payslips.MapGet("/", (Guid? workerId, int? year, int? page, int? pageSize, ListPayslips useCase, CancellationToken ct) =>
            useCase.Handle(workerId, year, Page(page, pageSize), ct));
        payslips.MapGet("/mine", (int? page, int? pageSize, ListPayslips useCase, CancellationToken ct) => useCase.MineAsync(Page(page, pageSize), ct))
            .WithSummary("The calling worker's own final payslips.");
        payslips.MapGet("/{payslipId:guid}", (Guid payslipId, GetPayslip useCase, CancellationToken ct) => useCase.Handle(payslipId, ct));

        api.MapPost("/payments/{paymentId:guid}/retry", async (Guid paymentId, RetryPayment useCase, CancellationToken ct) =>
        {
            await useCase.Handle(paymentId, ct);
            return Results.NoContent();
        }).WithTags("Payments").WithSummary("Retry a failed payment with its original idempotency key.");

        var reports = api.MapGroup("/payroll-reports").WithTags("Payroll reports");
        reports.MapGet("/cost", (int? year, GetPayrollCostReport useCase, CancellationToken ct) => useCase.Handle(year, ct));
        reports.MapGet("/cost.csv", async (int? year, GetPayrollCostReport useCase, CancellationToken ct) =>
        {
            var (fileName, content) = await useCase.ExportCsvAsync(year, ct);
            // UTF-8 with BOM so Excel reads accented department names correctly.
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(content)).ToArray(), "text/csv; charset=utf-8", fileName);
        });
    }

    private static void MapContractorInvoices(RouteGroupBuilder api)
    {
        var invoices = api.MapGroup("/contractor-invoices").WithTags("Contractor invoices");
        invoices.MapGet("/", (ContractorInvoiceStatus? status, int? page, int? pageSize, ListContractorInvoices useCase, CancellationToken ct) =>
            useCase.Handle(status, Page(page, pageSize), ct));
        invoices.MapGet("/mine", (int? page, int? pageSize, ListMyContractorInvoices useCase, CancellationToken ct) => useCase.Handle(Page(page, pageSize), ct));
        invoices.MapPost("/", async (SubmitContractorInvoiceCommand command, SubmitContractorInvoice useCase, CancellationToken ct) =>
        {
            var id = await useCase.Handle(command with { Lines = command.Lines ?? [] }, null, ct);
            return Results.Created($"/api/v1/contractor-invoices/{id}", new { id });
        }).WithSummary("Submit an invoice as the calling contractor (attachments: use the web form).");
        invoices.MapGet("/{invoiceId:guid}", (Guid invoiceId, GetContractorInvoice useCase, CancellationToken ct) => useCase.Handle(invoiceId, ct));
        invoices.MapPost("/{invoiceId:guid}/approve", async (Guid invoiceId, ReviewContractorInvoice useCase, CancellationToken ct) =>
        {
            await useCase.Handle(new ReviewContractorInvoiceCommand(invoiceId, true), ct);
            return Results.NoContent();
        });
        invoices.MapPost("/{invoiceId:guid}/reject", async (Guid invoiceId, ReasonRequest body, ReviewContractorInvoice useCase, CancellationToken ct) =>
        {
            await useCase.Handle(new ReviewContractorInvoiceCommand(invoiceId, false, body.Reason), ct);
            return Results.NoContent();
        });
        invoices.MapPost("/{invoiceId:guid}/pay", async (Guid invoiceId, PayContractorInvoice useCase, CancellationToken ct) =>
        {
            var paymentId = await useCase.Handle(invoiceId, ct);
            return Results.Accepted($"/api/v1/contractor-invoices/{invoiceId}", new { paymentId });
        }).WithSummary("Queue the payment. 202: the outcome arrives asynchronously on the invoice.");
    }

    private static void MapBilling(RouteGroupBuilder api)
    {
        var invoices = api.MapGroup("/invoices").WithTags("Client invoices");
        invoices.MapGet("/", (string? status, int? page, int? pageSize, ListClientInvoices useCase, CancellationToken ct) =>
            useCase.Handle(status, Page(page, pageSize), ct));
        invoices.MapGet("/{invoiceId:guid}", (Guid invoiceId, GetClientInvoice useCase, CancellationToken ct) => useCase.Handle(invoiceId, ct));
        invoices.MapPost("/contractor-billing", async (DraftContractorBilling useCase, CancellationToken ct) =>
        {
            var id = await useCase.Handle(ct);
            return Results.Created($"/api/v1/invoices/{id}", new { id });
        }).WithSummary("Draft an invoice for paid contractor invoices that have not been billed yet.");
        invoices.MapPost("/{invoiceId:guid}/issue", async (Guid invoiceId, IssueClientInvoice useCase, CancellationToken ct) =>
            Results.Ok(new { number = await useCase.Handle(invoiceId, ct) }));
        invoices.MapDelete("/{invoiceId:guid}", async (Guid invoiceId, DeleteDraftClientInvoice useCase, CancellationToken ct) =>
        {
            await useCase.Handle(invoiceId, ct);
            return Results.NoContent();
        }).WithSummary("Delete a draft. Issued invoices are corrected with credit notes.");
        invoices.MapPost("/{invoiceId:guid}/payments", async (Guid invoiceId, ClientPaymentRequest body, RecordClientPayment useCase, CancellationToken ct) =>
        {
            await useCase.Handle(new RecordClientPaymentCommand(invoiceId, body.Amount, body.ReceivedOn, body.Reference ?? ""), ct);
            return Results.NoContent();
        }).WithSummary("Record money received. The bank reference makes it safe to retry.");
        invoices.MapPost("/{invoiceId:guid}/credit-notes", async (Guid invoiceId, CreditNoteRequest body, IssueCreditNote useCase, CancellationToken ct) =>
        {
            var id = await useCase.Handle(new IssueCreditNoteCommand(invoiceId, body.Amount, body.Reason ?? ""), ct);
            return Results.Created($"/api/v1/invoices/{id}", new { id });
        }).WithSummary("Credit part or (amount omitted) all of the outstanding balance.");

        var fx = api.MapGroup("/fx-rates").WithTags("FX rates");
        fx.MapGet("/", (int? page, int? pageSize, ListFxRates useCase, CancellationToken ct) => useCase.Handle(Page(page, pageSize), ct));
        fx.MapPost("/", async (AddFxRateCommand command, AddFxRate useCase, CancellationToken ct) =>
        {
            var id = await useCase.Handle(command, ct);
            return Results.Created("/api/v1/fx-rates", new { id });
        });
        fx.MapDelete("/{rateId:guid}", async (Guid rateId, RemoveFxRate useCase, CancellationToken ct) =>
        {
            await useCase.Handle(rateId, ct);
            return Results.NoContent();
        });
    }

    private static PageRequest Page(int? page, int? pageSize) => new(page ?? 1, pageSize ?? 25);
}
