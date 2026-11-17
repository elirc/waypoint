using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Pay;

/// <summary>
/// Finds the rate to use for a conversion on a date: the organization's newest rate that is already in effect,
/// otherwise the built-in reference rate. The caller STORES the returned quote on its document; nothing ever
/// looks a rate up again for a document that exists.
/// </summary>
public sealed class FxRateLookup(IAppDb db) : IFxRates, IScoped
{
    async Task<FxRateQuote> IFxRates.GetAsync(string from, string to, DateOnly on, CancellationToken ct)
    {
        var quote = await GetAsync(from, to, on, ct);
        return new FxRateQuote(quote.BaseCurrency, quote.QuoteCurrency, quote.Rate, quote.EffectiveFrom, quote.Source);
    }

    public async Task<FxQuote> GetAsync(string baseCurrency, string quoteCurrency, DateOnly on, CancellationToken ct)
    {
        if (baseCurrency == quoteCurrency)
        {
            return FxQuote.Identity(baseCurrency, on);
        }

        var own = await db.Set<FxRate>()
            .Where(r => r.BaseCurrency == baseCurrency && r.QuoteCurrency == quoteCurrency && r.EffectiveFrom <= on)
            .OrderByDescending(r => r.EffectiveFrom).ThenByDescending(r => r.Id)
            .Select(r => new { r.Rate, r.EffectiveFrom })
            .FirstOrDefaultAsync(ct);
        if (own is not null)
        {
            return new FxQuote(baseCurrency, quoteCurrency, own.Rate, own.EffectiveFrom, FxQuote.SourceOrganization);
        }

        return ReferenceFxRates.Find(baseCurrency, quoteCurrency) is { } reference
            ? new FxQuote(baseCurrency, quoteCurrency, reference, ReferenceFxRates.AsOf, FxQuote.SourceReference)
            : throw new ConflictException($"There is no FX rate from {baseCurrency} to {quoteCurrency}. Add one under Billing → FX rates.");
    }
}

public sealed record FxRateDto(Guid Id, string BaseCurrency, string QuoteCurrency, decimal Rate, DateOnly EffectiveFrom, string? Note, bool InEffect, bool Removable);

public sealed record FxQuoteDto(string BaseCurrency, string QuoteCurrency, decimal Rate, DateOnly EffectiveFrom, string Source);

public sealed record FxRatesDto(string BillingCurrency, IReadOnlyList<FxQuoteDto> InUse, PagedResult<FxRateDto> History);

public sealed class ListFxRates(IAppDb db, ICurrentUser currentUser, FxRateLookup lookup, TimeProvider clock) : IUseCase
{
    public async Task<FxRatesDto> Handle(PageRequest page, CancellationToken ct)
    {
        currentUser.RequireAny(Permissions.BillingRead, Permissions.PayrollRead);
        var today = clock.Today();
        var organizationId = currentUser.OrganizationId;
        var billingCurrency = await db.Set<Organization>().Where(o => o.Id == organizationId).Select(o => o.BillingCurrency).FirstAsync(ct);

        // "In use": what a conversion made today would get, for every currency this organization actually pays in.
        var currencies = await db.Set<Worker>()
            .Where(w => w.Status != WorkerStatus.Ended)
            .Select(w => w.Compensation.Currency)
            .Distinct()
            .ToListAsync(ct);
        currencies.Add("USD"); // Waypoint's fees are priced in USD.
        var inUse = new List<FxQuoteDto>();
        foreach (var currency in currencies.Distinct(StringComparer.Ordinal).Where(c => c != billingCurrency).Order(StringComparer.Ordinal))
        {
            var quote = await lookup.GetAsync(currency, billingCurrency, today, ct);
            inUse.Add(new FxQuoteDto(quote.BaseCurrency, quote.QuoteCurrency, quote.Rate, quote.EffectiveFrom, quote.Source));
        }

        var latest = db.Set<FxRate>()
            .Where(r => r.EffectiveFrom <= today)
            .GroupBy(r => new { r.BaseCurrency, r.QuoteCurrency })
            .Select(g => new { g.Key.BaseCurrency, g.Key.QuoteCurrency, EffectiveFrom = g.Max(r => r.EffectiveFrom) });
        var inEffectIds = await (
            from r in db.Set<FxRate>()
            join l in latest on new { r.BaseCurrency, r.QuoteCurrency, r.EffectiveFrom } equals new { l.BaseCurrency, l.QuoteCurrency, l.EffectiveFrom }
            select r.Id).ToListAsync(ct);

        var history = await db.Set<FxRate>()
            .OrderBy(r => r.BaseCurrency).ThenBy(r => r.QuoteCurrency).ThenByDescending(r => r.EffectiveFrom).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.BaseCurrency, r.QuoteCurrency, r.Rate, r.EffectiveFrom, r.Note })
            .ToPagedAsync(page, ct);

        return new FxRatesDto(
            billingCurrency,
            inUse,
            new PagedResult<FxRateDto>(
                history.Items.Select(r => new FxRateDto(r.Id, r.BaseCurrency, r.QuoteCurrency, r.Rate, r.EffectiveFrom, r.Note, inEffectIds.Contains(r.Id), r.EffectiveFrom > today)).ToList(),
                history.Page, history.PageSize, history.TotalCount));
    }
}

public sealed record AddFxRateCommand(string BaseCurrency, string QuoteCurrency, decimal? Rate, DateOnly? EffectiveFrom, string? Note);

/// <summary>Adds a dated rate. Existing documents are unaffected: they carry the rate they were converted with.</summary>
public sealed class AddFxRate(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public async Task<Guid> Handle(AddFxRateCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.BillingManage);
        var today = clock.Today();
        var validator = new Validator()
            .Must(Domain.Common.Currencies.IsKnown(command.BaseCurrency), "baseCurrency", "Choose the currency to convert from.")
            .Must(Domain.Common.Currencies.IsKnown(command.QuoteCurrency), "quoteCurrency", "Choose the currency to convert to.")
            .Must(command.Rate is > 0m and <= 1_000_000m, "rate", "Enter a rate greater than zero.")
            .Must(command.Rate is null || decimal.Round(command.Rate.Value, FxRate.Scale) == command.Rate.Value, "rate", $"Use at most {FxRate.Scale} decimal places.")
            .Must(command.EffectiveFrom is not null, "effectiveFrom", "Enter the date the rate takes effect.")
            .Must(command.EffectiveFrom is null || command.EffectiveFrom >= today.AddDays(-31), "effectiveFrom", "A rate cannot be back-dated by more than 31 days.")
            .Must(command.EffectiveFrom is null || command.EffectiveFrom <= today.AddYears(1), "effectiveFrom", "A rate cannot start more than a year from now.")
            .MaxLength(command.Note, "note", "Note", 200);
        if (Domain.Common.Currencies.IsKnown(command.BaseCurrency) && Domain.Common.Currencies.IsKnown(command.QuoteCurrency))
        {
            validator.Must(Domain.Common.Currencies.Normalize(command.BaseCurrency) != Domain.Common.Currencies.Normalize(command.QuoteCurrency), "quoteCurrency", "Choose two different currencies.");
        }

        validator.ThrowIfInvalid();

        var rate = FxRate.Create(currentUser.OrganizationId, command.BaseCurrency, command.QuoteCurrency, command.Rate!.Value, command.EffectiveFrom!.Value, command.Note, currentUser.UserId);
        if (await db.Set<FxRate>().AnyAsync(r => r.BaseCurrency == rate.BaseCurrency && r.QuoteCurrency == rate.QuoteCurrency && r.EffectiveFrom == rate.EffectiveFrom, ct))
        {
            throw new ValidationException(new Dictionary<string, string[]> { ["effectiveFrom"] = ["There is already a rate for this pair on that date. Choose another date."] });
        }

        db.Set<FxRate>().Add(rate);
        audit.Record("fx_rate.added", nameof(FxRate), rate.Id, $"FX rate {rate.BaseCurrency}→{rate.QuoteCurrency} {rate.Rate} effective {PayText.IsoDate(rate.EffectiveFrom)}", new { rate.BaseCurrency, rate.QuoteCurrency, rate.Rate, rate.EffectiveFrom });
        await db.SaveOrConflictAsync("There is already a rate for this pair on that date.", ct);
        return rate.Id;
    }
}

public sealed class RemoveFxRate(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public async Task Handle(Guid rateId, CancellationToken ct)
    {
        currentUser.Require(Permissions.BillingManage);
        var rate = await db.Set<FxRate>().FirstOrDefaultAsync(r => r.Id == rateId, ct) ?? throw new NotFoundException("FX rate");
        rate.EnsureRemovable(clock.Today());
        db.Set<FxRate>().Remove(rate);
        audit.Record("fx_rate.removed", nameof(FxRate), rate.Id, $"Removed future FX rate {rate.BaseCurrency}→{rate.QuoteCurrency} effective {PayText.IsoDate(rate.EffectiveFrom)}");
        await db.SaveChangesAsync(ct);
    }
}
