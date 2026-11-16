using Waypoint.Application.Common;
using Waypoint.Application.People;
using Waypoint.Domain.Countries;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;

namespace Waypoint.Web.Api;

/// <summary>
/// The People slice of the JSON API. Thin by design: bind → one use case → DTO. Every permission, validation and
/// tenancy rule lives in the use case, so these endpoints and the Blazor pages cannot disagree.
/// </summary>
public sealed class PeopleEndpoints : IEndpointModule
{
    public void Map(RouteGroupBuilder api)
    {
        var workers = api.MapGroup("/workers").WithTags("Workers");
        workers.MapGet("/", (string? search, WorkerStatus? status, WorkerType? type, string? country, int? page, int? pageSize, ListWorkers useCase, CancellationToken ct) =>
            useCase.Handle(new WorkerFilter(search, status, type, country), new PageRequest(page ?? 1, pageSize ?? 25), ct))
            .WithSummary("List workers. People managers only see their direct reports.");
        workers.MapGet("/{workerId:guid}", (Guid workerId, GetWorkerProfile useCase, CancellationToken ct) => useCase.Handle(workerId, ct));
        workers.MapPost("/", async (HireWorkerCommand command, HireWorker useCase, CancellationToken ct) =>
        {
            var created = await useCase.Handle(command, ct);
            return Results.Created($"/api/v1/workers/{created.WorkerId}", created);
        }).WithSummary("Create a hire: a worker in Draft plus a draft agreement.");
        workers.MapPut("/{workerId:guid}", async (Guid workerId, UpdateWorkerBody body, UpdateWorker useCase, CancellationToken ct) =>
        {
            await useCase.Handle(new UpdateWorkerCommand(workerId, body.FirstName, body.LastName, body.Email, body.JobTitle, body.Department, body.ManagerWorkerId, body.PlannedStartDate), ct);
            return Results.NoContent();
        });
        workers.MapGet("/{workerId:guid}/timeline", (Guid workerId, int? page, int? pageSize, GetWorkerTimeline useCase, CancellationToken ct) =>
            useCase.Handle(workerId, new PageRequest(page ?? 1, pageSize ?? 25), ct));
        workers.MapGet("/{workerId:guid}/documents", (Guid workerId, GetWorkerDocuments useCase, CancellationToken ct) => useCase.Handle(workerId, ct));
        workers.MapGet("/{workerId:guid}/onboarding", (Guid workerId, GetOnboardingProgress useCase, CancellationToken ct) => useCase.Handle(workerId, ct));
        workers.MapPost("/{workerId:guid}/onboarding", (Guid workerId, StartOnboarding useCase, CancellationToken ct) => useCase.Handle(workerId, ct))
            .WithSummary("Start onboarding: sends the agreement, creates the checklist and invites the worker. Needs an interactive user.");
        workers.MapPost("/{workerId:guid}/activate", async (Guid workerId, ActivateWorker useCase, CancellationToken ct) =>
        {
            await useCase.Handle(workerId, ct);
            return Results.NoContent();
        });
        workers.MapGet("/{workerId:guid}/compensation", (Guid workerId, ListCompensationHistory useCase, CancellationToken ct) => useCase.Handle(workerId, ct));
        workers.MapPost("/{workerId:guid}/compensation", async (Guid workerId, ChangeCompensationBody body, ChangeCompensation useCase, CancellationToken ct) =>
        {
            var id = await useCase.Handle(new ChangeCompensationCommand(workerId, body.Amount, body.Currency, body.PayBasis, body.EffectiveFrom, body.Reason), ct);
            return Results.Created($"/api/v1/workers/{workerId}/compensation", new { id });
        });
        workers.MapGet("/{workerId:guid}/offboarding", async (Guid workerId, GetOffboarding useCase, CancellationToken ct) =>
            await useCase.Handle(workerId, ct) is { } offboarding ? Results.Ok(offboarding) : Results.NoContent());
        workers.MapPost("/{workerId:guid}/offboarding", async (Guid workerId, StartOffboardingBody body, StartOffboarding useCase, CancellationToken ct) =>
        {
            var id = await useCase.Handle(new StartOffboardingCommand(workerId, body.Reason, body.NoticeGivenOn, body.EndDate, body.NoticeWaived, body.Detail), ct);
            return Results.Created($"/api/v1/workers/{workerId}/offboarding", new { id });
        });
        workers.MapDelete("/{workerId:guid}/offboarding", async (Guid workerId, CancelOffboarding useCase, CancellationToken ct) =>
        {
            await useCase.Handle(workerId, ct);
            return Results.NoContent();
        });

        var contracts = api.MapGroup("/contracts").WithTags("Contracts");
        contracts.MapGet("/", (ContractStatus? status, string? search, int? page, int? pageSize, ListContracts useCase, CancellationToken ct) =>
            useCase.Handle(new ContractFilter(status, search), new PageRequest(page ?? 1, pageSize ?? 25), ct));
        contracts.MapGet("/{contractId:guid}", (Guid contractId, int? version, GetContract useCase, CancellationToken ct) => useCase.Handle(contractId, version, ct));
        contracts.MapPost("/{contractId:guid}/send", async (Guid contractId, SendContract useCase, CancellationToken ct) =>
        {
            await useCase.Handle(contractId, ct);
            return Results.NoContent();
        });
        contracts.MapPost("/{contractId:guid}/amend", async (Guid contractId, AmendContractBody body, AmendContract useCase, CancellationToken ct) =>
        {
            var version = await useCase.Handle(new AmendContractCommand(contractId, body.JobTitle, body.ProbationDays, body.NoticePeriodDays, body.PaidLeaveDays, body.ScopeOfWork, body.ChangeSummary), ct);
            return Results.Ok(new { version });
        });
        contracts.MapPost("/{contractId:guid}/terminate", async (Guid contractId, TerminateContractBody body, TerminateContract useCase, CancellationToken ct) =>
        {
            await useCase.Handle(new TerminateContractCommand(contractId, body.Reason), ct);
            return Results.NoContent();
        });
        // Signing and countersigning are deliberately NOT in the API: a signature needs a person looking at the text in a browser session.

        var quotes = api.MapGroup("/quotes").WithTags("Quotes");
        quotes.MapPost("/calculate", (CostQuery query, CalculateCost useCase, CancellationToken ct) => useCase.Handle(query, ct))
            .WithSummary("Price an employment without saving it.");
        quotes.MapGet("/", (bool? includeArchived, int? page, int? pageSize, ListQuotes useCase, CancellationToken ct) =>
            useCase.Handle(includeArchived ?? false, new PageRequest(page ?? 1, pageSize ?? 25), ct));
        quotes.MapGet("/{quoteId:guid}", (Guid quoteId, GetQuote useCase, CancellationToken ct) => useCase.Handle(quoteId, ct));
        quotes.MapPost("/", async (SaveQuoteCommand command, SaveQuote useCase, CancellationToken ct) =>
        {
            var quote = await useCase.Handle(command, ct);
            return Results.Created($"/api/v1/quotes/{quote.Id}", quote);
        });

        // Reference data from the in-code catalogue: no use case, no database, any authenticated caller.
        var countries = api.MapGroup("/countries").WithTags("Countries");
        countries.MapGet("/", () => CountryCatalog.All.Select(CountrySummary.From));
        countries.MapGet("/{code}", (string code) => CountryCatalog.Find(code) is { } country
            ? Results.Ok(new { summary = CountrySummary.From(country), country.EmployerContributions, country.EmployeeContributions, country.IncomeTaxBrackets, requiredDocuments = DocumentTypes.RequiredFor(country) })
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found"));
    }

    public sealed record UpdateWorkerBody(string? FirstName, string? LastName, string? Email, string? JobTitle, string? Department, Guid? ManagerWorkerId, DateOnly? PlannedStartDate);

    public sealed record ChangeCompensationBody(decimal? Amount, string? Currency, PayBasis? PayBasis, DateOnly? EffectiveFrom, string? Reason);

    public sealed record StartOffboardingBody(OffboardingReason? Reason, DateOnly? NoticeGivenOn, DateOnly? EndDate, bool NoticeWaived, string? Detail);

    public sealed record AmendContractBody(string? JobTitle, int? ProbationDays, int? NoticePeriodDays, int? PaidLeaveDays, string? ScopeOfWork, string? ChangeSummary);

    public sealed record TerminateContractBody(string? Reason);

    public sealed record CountrySummary(string Code, string Name, string Currency, string Region, bool EorSupported, int StatutoryAnnualLeaveDays, int PublicHolidays, int MaxProbationDays, int NoticePeriodDays, int SalaryMonthsPerYear, string PayFrequency, decimal StandardWeeklyHours, string Notes)
    {
        public static CountrySummary From(CountryProfile c) => new(c.Code, c.Name, c.Currency, c.Region, c.EorSupported, c.StatutoryAnnualLeaveDays, c.PublicHolidays, c.MaxProbationDays, c.NoticePeriodDays, c.SalaryMonthsPerYear, c.PayFrequency.ToString(), c.StandardWeeklyHours, c.Notes);
    }
}
