using System.Text;
using Waypoint.Application.Benefits;
using Waypoint.Application.Common;
using Waypoint.Application.Expenses;
using Waypoint.Application.Integrations;
using Waypoint.Application.Reporting;
using Waypoint.Application.TimeOff;
using Waypoint.Domain.Expenses;
using Waypoint.Domain.Integrations;
using Waypoint.Domain.TimeOff;

namespace Waypoint.Web.Api;

/// <summary>
/// JSON API of the Manage module. Thin on purpose: bind → one use case → DTO. Every permission, validation and
/// tenant rule lives in the use case, so these endpoints and the pages cannot drift apart.
/// </summary>
public sealed class ManageEndpoints : IEndpointModule
{
    public sealed record ReasonBody(string? Reason);

    public sealed record ApproveExpenseBody(decimal? FxRate);

    public sealed record EnrollWorkerBody(Guid WorkerId);

    public void Map(RouteGroupBuilder api)
    {
        MapTimeOff(api.MapGroup("/time-off").WithTags("Time off"));
        MapExpenses(api.MapGroup("/expenses").WithTags("Expenses"));
        MapBenefits(api.MapGroup("/benefits").WithTags("Benefits"));
        MapWebhooks(api.MapGroup("/webhooks").WithTags("Webhooks"));
        MapAuditAndReports(api);
    }

    private static void MapTimeOff(RouteGroupBuilder timeOff)
    {
        timeOff.MapGet("/mine", (int? page, int? pageSize, TimeOffQueries queries, CancellationToken ct) => queries.MineAsync(Page(page, pageSize), ct))
            .WithSummary("The caller's own balances, requests and ledger.");
        timeOff.MapGet("/requests", (LeaveRequestStatus? status, int? page, int? pageSize, TimeOffQueries queries, CancellationToken ct) => queries.ListAsync(status, Page(page, pageSize), ct))
            .WithSummary("Leave requests the caller may decide (people managers: direct reports only).");
        timeOff.MapGet("/requests/{requestId:guid}", (Guid requestId, TimeOffQueries queries, CancellationToken ct) => queries.GetAsync(requestId, ct));
        timeOff.MapPost("/requests", async (SubmitLeaveRequestCommand command, SubmitLeaveRequest useCase, CancellationToken ct) =>
        {
            var id = await useCase.Handle(command, ct);
            return Results.Created($"/api/v1/time-off/requests/{id}", new { id });
        });
        timeOff.MapPost("/requests/{requestId:guid}/approve", async (Guid requestId, DecideLeaveRequest useCase, CancellationToken ct) =>
        {
            await useCase.ApproveAsync(requestId, ct);
            return Results.NoContent();
        });
        timeOff.MapPost("/requests/{requestId:guid}/reject", async (Guid requestId, ReasonBody body, DecideLeaveRequest useCase, CancellationToken ct) =>
        {
            await useCase.RejectAsync(new(requestId, body.Reason ?? ""), ct);
            return Results.NoContent();
        });
        timeOff.MapPost("/requests/{requestId:guid}/cancel", async (Guid requestId, CancelLeaveRequest useCase, CancellationToken ct) =>
        {
            await useCase.Handle(requestId, ct);
            return Results.NoContent();
        });
        timeOff.MapGet("/calendar", (int? year, int? month, TimeOffQueries queries, CancellationToken ct) => queries.CalendarAsync(year ?? 0, month ?? 0, ct));
        timeOff.MapGet("/balances", (int? year, int? page, int? pageSize, TimeOffQueries queries, TimeProvider clock, CancellationToken ct) =>
            queries.BalancesAsync(year ?? clock.Today().Year, Page(page, pageSize), ct));
        timeOff.MapGet("/balances/{workerId:guid}", (Guid workerId, int? year, TimeOffQueries queries, TimeProvider clock, CancellationToken ct) =>
            queries.LedgerAsync(workerId, year ?? clock.Today().Year, ct)).WithSummary("One worker's balances with the ledger entries that explain them.");
        timeOff.MapGet("/policies", (ManageLeavePolicies useCase, CancellationToken ct) => useCase.ListAsync(ct));
        timeOff.MapPut("/policies", async (SaveLeavePolicyCommand command, ManageLeavePolicies useCase, CancellationToken ct) =>
        {
            await useCase.SaveAsync(command, ct);
            return Results.NoContent();
        });
        timeOff.MapPost("/years/{year:int}/open", async (int year, ManageLeavePolicies useCase, CancellationToken ct) =>
            Results.Ok(new { entriesWritten = await useCase.OpenYearAsync(year, ct) })).WithSummary("Grants the year's entitlement to every active employee who lacks it. Idempotent.");
        timeOff.MapPost("/adjustments", async (AdjustLeaveBalanceCommand command, ManageLeavePolicies useCase, CancellationToken ct) =>
        {
            await useCase.AdjustAsync(command, ct);
            return Results.NoContent();
        });
    }

    private static void MapExpenses(RouteGroupBuilder expenses)
    {
        expenses.MapGet("/", (ExpenseClaimStatus? status, int? page, int? pageSize, ExpenseQueries queries, CancellationToken ct) => queries.ListAsync(status, Page(page, pageSize), ct))
            .WithSummary("Claims the caller may review (people managers: direct reports only).");
        expenses.MapGet("/mine", (int? page, int? pageSize, ExpenseQueries queries, CancellationToken ct) => queries.MineAsync(Page(page, pageSize), ct));
        expenses.MapGet("/{claimId:guid}", (Guid claimId, ExpenseQueries queries, CancellationToken ct) => queries.GetAsync(claimId, ct));
        expenses.MapPost("/", async (SubmitExpenseClaimCommand command, SubmitExpenseClaim useCase, CancellationToken ct) =>
        {
            // Receipts are uploaded through the self-service page; the JSON API creates the claim without one.
            var id = await useCase.Handle(command, null, ct);
            return Results.Created($"/api/v1/expenses/{id}", new { id });
        });
        expenses.MapPost("/{claimId:guid}/approve", async (Guid claimId, HttpRequest request, DecideExpenseClaim useCase, CancellationToken ct) =>
        {
            // The body ({ "fxRate": … }) is only needed when the claim is not in the worker's pay currency.
            var body = await OptionalBodyAsync<ApproveExpenseBody>(request, ct);
            await useCase.ApproveAsync(new(claimId, body?.FxRate), ct);
            return Results.NoContent();
        });
        expenses.MapPost("/{claimId:guid}/reject", async (Guid claimId, ReasonBody body, DecideExpenseClaim useCase, CancellationToken ct) =>
        {
            await useCase.RejectAsync(new(claimId, body.Reason ?? ""), ct);
            return Results.NoContent();
        });
        expenses.MapPost("/{claimId:guid}/withdraw", async (Guid claimId, WithdrawExpenseClaim useCase, CancellationToken ct) =>
        {
            await useCase.Handle(claimId, ct);
            return Results.NoContent();
        });
        expenses.MapGet("/limits", (ManageExpenseLimits useCase, CancellationToken ct) => useCase.ListAsync(ct));
        expenses.MapPut("/limits", async (SaveExpenseLimitCommand command, ManageExpenseLimits useCase, CancellationToken ct) =>
        {
            await useCase.SaveAsync(command, ct);
            return Results.NoContent();
        });
    }

    private static void MapBenefits(RouteGroupBuilder benefits)
    {
        benefits.MapGet("/plans", (int? page, int? pageSize, BenefitQueries queries, CancellationToken ct) => queries.PlansAsync(Page(page, pageSize), ct));
        benefits.MapGet("/plans/{planId:guid}", (Guid planId, int? page, int? pageSize, BenefitQueries queries, CancellationToken ct) => queries.PlanAsync(planId, Page(page, pageSize), ct));
        benefits.MapPost("/plans", async (SaveBenefitPlanCommand command, ManageBenefitPlans useCase, CancellationToken ct) =>
        {
            var id = await useCase.CreateAsync(command, ct);
            return Results.Created($"/api/v1/benefits/plans/{id}", new { id });
        });
        benefits.MapPut("/plans/{planId:guid}", async (Guid planId, SaveBenefitPlanCommand command, ManageBenefitPlans useCase, CancellationToken ct) =>
        {
            await useCase.UpdateAsync(planId, command, ct);
            return Results.NoContent();
        });
        benefits.MapPost("/plans/{planId:guid}/archive", async (Guid planId, ManageBenefitPlans useCase, CancellationToken ct) =>
        {
            await useCase.ArchiveAsync(planId, ct);
            return Results.NoContent();
        });
        benefits.MapGet("/enrollments", (int? page, int? pageSize, BenefitQueries queries, CancellationToken ct) => queries.EnrollmentsAsync(Page(page, pageSize), ct));
        benefits.MapGet("/mine", (BenefitQueries queries, CancellationToken ct) => queries.MineAsync(ct));
        benefits.MapPost("/plans/{planId:guid}/enroll", async (Guid planId, HttpRequest request, BenefitEnrollments useCase, CancellationToken ct) =>
        {
            // With { "workerId": … }: HR enrolling someone. With no body: the caller enrolling themselves.
            var body = await OptionalBodyAsync<EnrollWorkerBody>(request, ct);
            var id = body is { WorkerId: var workerId } && workerId != Guid.Empty ? await useCase.EnrollWorkerAsync(planId, workerId, ct) : await useCase.EnrollAsync(planId, ct);
            return Results.Created($"/api/v1/benefits/enrollments/{id}", new { id });
        });
        benefits.MapPost("/plans/{planId:guid}/waive", async (Guid planId, BenefitEnrollments useCase, CancellationToken ct) =>
        {
            await useCase.WaiveAsync(planId, ct);
            return Results.NoContent();
        });
        benefits.MapPost("/enrollments/{enrollmentId:guid}/end", async (Guid enrollmentId, BenefitEnrollments useCase, CancellationToken ct) =>
        {
            await useCase.EndAsync(enrollmentId, ct);
            return Results.NoContent();
        });
    }

    private static void MapWebhooks(RouteGroupBuilder webhooks)
    {
        webhooks.MapGet("/", (ManageWebhooks useCase, CancellationToken ct) => useCase.ListAsync(ct));
        webhooks.MapPost("/", async (SaveWebhookCommand command, ManageWebhooks useCase, CancellationToken ct) =>
        {
            var issued = await useCase.CreateAsync(command, ct);
            return Results.Created($"/api/v1/webhooks/{issued.SubscriptionId}", issued);
        }).WithSummary("Creates a subscription. The signing secret is in this response and is never shown again.");
        webhooks.MapPut("/{subscriptionId:guid}", async (Guid subscriptionId, SaveWebhookCommand command, ManageWebhooks useCase, CancellationToken ct) =>
        {
            await useCase.UpdateAsync(subscriptionId, command, ct);
            return Results.NoContent();
        });
        webhooks.MapDelete("/{subscriptionId:guid}", async (Guid subscriptionId, ManageWebhooks useCase, CancellationToken ct) =>
        {
            await useCase.DeleteAsync(subscriptionId, ct);
            return Results.NoContent();
        });
        webhooks.MapPost("/{subscriptionId:guid}/pause", async (Guid subscriptionId, ManageWebhooks useCase, CancellationToken ct) =>
        {
            await useCase.PauseAsync(subscriptionId, ct);
            return Results.NoContent();
        });
        webhooks.MapPost("/{subscriptionId:guid}/resume", async (Guid subscriptionId, ManageWebhooks useCase, CancellationToken ct) =>
        {
            await useCase.ResumeAsync(subscriptionId, ct);
            return Results.NoContent();
        });
        webhooks.MapPost("/{subscriptionId:guid}/rotate-secret", (Guid subscriptionId, ManageWebhooks useCase, CancellationToken ct) => useCase.RotateSecretAsync(subscriptionId, ct));
        webhooks.MapPost("/{subscriptionId:guid}/test", async (Guid subscriptionId, ManageWebhooks useCase, CancellationToken ct) =>
            Results.Accepted(null, new { deliveryId = await useCase.SendTestAsync(subscriptionId, ct) }));
        webhooks.MapGet("/deliveries", (Guid? subscriptionId, WebhookDeliveryStatus? status, int? page, int? pageSize, ManageWebhooks useCase, CancellationToken ct) =>
            useCase.DeliveriesAsync(subscriptionId, status, Page(page, pageSize), ct));
        webhooks.MapPost("/deliveries/{deliveryId:guid}/redeliver", async (Guid deliveryId, ManageWebhooks useCase, CancellationToken ct) =>
            Results.Accepted(null, new { deliveryId = await useCase.RedeliverAsync(deliveryId, ct) }));
    }

    private static void MapAuditAndReports(RouteGroupBuilder api)
    {
        var audit = api.MapGroup("/audit-log").WithTags("Audit log");
        audit.MapGet("/", (string? actor, string? action, string? entityType, Guid? entityId, DateOnly? from, DateOnly? to, int? page, int? pageSize, SearchAuditLog useCase, CancellationToken ct) =>
            useCase.Handle(new AuditLogFilter(actor, action, entityType, entityId, from, to), Page(page, pageSize), ct));
        audit.MapGet("/export", async (string? actor, string? action, string? entityType, Guid? entityId, DateOnly? from, DateOnly? to, SearchAuditLog useCase, HttpContext context, CancellationToken ct) =>
            Csv(context, await useCase.ExportAsync(new AuditLogFilter(actor, action, entityType, entityId, from, to), ct)));

        var reports = api.MapGroup("/reports").WithTags("Reports");
        reports.MapGet("/headcount", (Reports useCase, CancellationToken ct) => useCase.HeadcountAsync(ct));
        reports.MapGet("/headcount/export", async (Reports useCase, HttpContext context, CancellationToken ct) => Csv(context, await useCase.HeadcountCsvAsync(ct)));
        reports.MapGet("/time-off", (int? year, Reports useCase, CancellationToken ct) => useCase.TimeOffAsync(year, ct));
        reports.MapGet("/time-off/export", async (int? year, Reports useCase, HttpContext context, CancellationToken ct) => Csv(context, await useCase.TimeOffCsvAsync(year, ct)));
        reports.MapGet("/expenses", (int? year, Reports useCase, CancellationToken ct) => useCase.ExpensesAsync(year, ct));
        reports.MapGet("/expenses/export", async (int? year, Reports useCase, HttpContext context, CancellationToken ct) => Csv(context, await useCase.ExpensesCsvAsync(year, ct)));
    }

    private static PageRequest Page(int? page, int? pageSize) => new(page ?? 1, pageSize ?? 25);

    /// <summary>
    /// Reads a JSON body that the caller may leave out entirely. Deliberately NOT a nullable body parameter on the
    /// handler: a body parameter adds "accepts application/json" to the endpoint, and a POST without a Content-Type
    /// then stops matching it and falls through to the catch-all API route, which answers 404. (Found by the tests —
    /// see docs/journal/31.)
    /// </summary>
    private static async Task<T?> OptionalBodyAsync<T>(HttpRequest request, CancellationToken ct)
        where T : class
    {
        if (!request.HasJsonContentType() || request.ContentLength == 0)
        {
            return null;
        }

        try
        {
            return await request.ReadFromJsonAsync<T>(ct);
        }
        catch (System.Text.Json.JsonException)
        {
            throw new BadHttpRequestException("The request body is not valid JSON.");
        }
    }

    /// <summary>CSV as a download. The UTF-8 byte-order mark makes Excel read accented names correctly.</summary>
    private static IResult Csv(HttpContext context, CsvExport export)
    {
        if (export.Truncated)
        {
            context.Response.Headers["Waypoint-Export-Truncated"] = "true";
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(export.Content)).ToArray();
        return Results.File(bytes, "text/csv; charset=utf-8", export.FileName);
    }
}
