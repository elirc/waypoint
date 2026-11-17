using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.People;

/// <param name="BillingCurrency">Defaults to the organization's billing currency.</param>
/// <param name="CustomFxRate">Units of billing currency per one unit of local currency. Leave null to use the reference rate.</param>
public sealed record CostQuery(string? CountryCode, decimal? AnnualGross, string? BillingCurrency = null, decimal? CustomFxRate = null);

public sealed record CostQuoteDto(CostEstimate Estimate, string CountryName, DateOnly FxAsOf, bool FxIsCustom, string CountryNotes);

internal static class QuoteMath
{
    /// <summary>Validates the query and prices it. Shared by "calculate" and "save" so a saved quote can never differ from what was on screen.</summary>
    public static async Task<CostQuoteDto> BuildAsync(IAppDb db, ICurrentUser currentUser, IFxRates fxRates, TimeProvider clock, CostQuery query, Validator validator, CancellationToken ct)
    {
        var country = CountryCatalog.Find(query.CountryCode);
        validator
            .Must(country is { EorSupported: true }, "countryCode", "Choose a supported country.")
            .Must(query.AnnualGross is > 0m and <= EmploymentCostCalculator.MaxAnnualGross, "annualGross", "Enter an annual gross salary greater than zero.")
            .Must(string.IsNullOrWhiteSpace(query.BillingCurrency) || Currencies.IsKnown(query.BillingCurrency), "billingCurrency", "Choose a supported billing currency.")
            .Must(query.CustomFxRate is null or (> 0m and <= 1_000_000m), "customFxRate", "The FX rate must be greater than zero.");
        validator.ThrowIfInvalid();

        var organizationId = currentUser.OrganizationId;
        var billing = string.IsNullOrWhiteSpace(query.BillingCurrency)
            ? await db.Set<Organization>().Where(o => o.Id == organizationId).Select(o => o.BillingCurrency).FirstAsync(ct)
            : Currencies.Normalize(query.BillingCurrency);

        // A "custom rate" between a currency and itself is meaningless; ignore it rather than multiply by it.
        var custom = query.CustomFxRate is { } rate && billing != country!.Currency ? Math.Round(rate, 8, MidpointRounding.AwayFromZero) : (decimal?)null;
        // The organization's own rate when finance has entered one (Billing → FX rates), else the shared reference table.
        var standard = await fxRates.GetAsync(country!.Currency, billing, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), ct);
        var fx = custom ?? standard.Rate;
        var estimate = EmploymentCostCalculator.Calculate(country!, query.AnnualGross!.Value, billing, fx, FeeSchedule.MonthlyFee(WorkerType.EorEmployee, billing));
        return new CostQuoteDto(estimate, country!.Name, standard.EffectiveFrom, custom is not null, country.Notes);
    }
}

/// <summary>Prices one employment without saving anything. Any staff member may run numbers; saving needs <c>workers.manage</c>.</summary>
public sealed class CalculateCost(IAppDb db, ICurrentUser currentUser, IFxRates fxRates, TimeProvider clock) : IUseCase
{
    public Task<CostQuoteDto> Handle(CostQuery query, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersRead);
        return QuoteMath.BuildAsync(db, currentUser, fxRates, clock, query, new Validator(), ct);
    }
}

public sealed record SaveQuoteCommand(string? Label, string? CountryCode, decimal? AnnualGross, string? BillingCurrency = null, decimal? CustomFxRate = null);

public sealed record QuoteDto(
    Guid Id, string Label, string CountryCode, string CountryName, QuoteStatus Status,
    Money AnnualGross, Money AnnualContributions, Money AnnualEmploymentCost,
    string BillingCurrency, decimal FxRate, DateOnly FxAsOf, bool FxIsCustom,
    Money MonthlyFee, Money TotalMonthlyBilling, Money TotalAnnualBilling,
    IReadOnlyList<QuoteLine> Lines, Guid? ConvertedWorkerId, string CreatedByName, DateTimeOffset CreatedAt)
{
    internal static QuoteDto From(Quote q) => new(
        q.Id, q.Label, q.CountryCode, CountryCatalog.Find(q.CountryCode)?.Name ?? q.CountryCode, q.Status,
        q.AnnualGross, q.AnnualContributions, q.AnnualEmploymentCost,
        q.BillingCurrency, q.FxRate, q.FxAsOf, q.FxIsCustom,
        q.MonthlyFee, q.TotalMonthlyBilling, q.TotalAnnualBilling,
        q.Lines(), q.ConvertedWorkerId, q.CreatedByName, q.CreatedAt);
}

public sealed class SaveQuote(IAppDb db, ICurrentUser currentUser, IAuditLog audit, IFxRates fxRates, TimeProvider clock) : IUseCase
{
    public async Task<QuoteDto> Handle(SaveQuoteCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var validator = new Validator().Required(command.Label, "label", "Label", 120);
        var priced = await QuoteMath.BuildAsync(db, currentUser, fxRates, clock, new CostQuery(command.CountryCode, command.AnnualGross, command.BillingCurrency, command.CustomFxRate), validator, ct);

        var quote = Quote.Create(currentUser.OrganizationId, command.Label!, priced.Estimate, priced.FxAsOf, priced.FxIsCustom, currentUser.UserId, currentUser.DisplayName);
        db.Set<Quote>().Add(quote);
        audit.Record("quote.saved", nameof(Quote), quote.Id, $"Saved quote \"{quote.Label}\" ({quote.CountryCode}, {quote.TotalMonthlyBilling} per month)");
        await db.SaveChangesAsync(ct);
        return QuoteDto.From(quote);
    }
}

public sealed class ListQuotes(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<PagedResult<QuoteDto>> Handle(bool includeArchived, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var quotes = await db.Set<Quote>().AsNoTracking()
            .Where(q => includeArchived || q.Status != QuoteStatus.Archived)
            .OrderByDescending(q => q.CreatedAt).ThenBy(q => q.Id)
            .ToPagedAsync(page, ct);
        return new PagedResult<QuoteDto>(quotes.Items.Select(QuoteDto.From).ToList(), quotes.Page, quotes.PageSize, quotes.TotalCount);
    }
}

public sealed class GetQuote(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<QuoteDto> Handle(Guid quoteId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var quote = await db.Set<Quote>().AsNoTracking().FirstOrDefaultAsync(q => q.Id == quoteId, ct) ?? throw new NotFoundException("Quote");
        return QuoteDto.From(quote);
    }
}

public sealed class ArchiveQuote(IAppDb db, ICurrentUser currentUser, IAuditLog audit) : IUseCase
{
    public async Task Handle(Guid quoteId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var quote = await db.Set<Quote>().FirstOrDefaultAsync(q => q.Id == quoteId, ct) ?? throw new NotFoundException("Quote");
        quote.Archive();
        audit.Record("quote.archived", nameof(Quote), quote.Id, $"Archived quote \"{quote.Label}\"");
        await db.SaveChangesAsync(ct);
    }
}
