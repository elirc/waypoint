using System.Text.Json;
using Waypoint.Domain.Common;

namespace Waypoint.Domain.People;

public enum QuoteStatus
{
    Open,
    /// <summary>A hire was created from this quote.</summary>
    Converted,
    Archived,
}

public sealed record QuoteLine(string Code, string Name, decimal Amount);

/// <summary>
/// A saved employment cost quote. It is a SNAPSHOT: every number (and the FX rate) is copied at save time,
/// so the quote a client approved in March still shows March's numbers after the country rules change.
/// </summary>
public sealed class Quote : TenantEntity
{
    private Quote()
    {
    }

    /// <summary>What the quote is for, e.g. "Senior designer, Tokyo".</summary>
    public string Label { get; private set; } = "";

    public string CountryCode { get; private set; } = "";

    public Money AnnualGross { get; private set; }

    public Money AnnualContributions { get; private set; }

    /// <summary>Gross + employer contributions, local currency.</summary>
    public Money AnnualEmploymentCost { get; private set; }

    public string BillingCurrency { get; private set; } = "";

    /// <summary>Units of billing currency per one unit of local currency, as used for this quote.</summary>
    public decimal FxRate { get; private set; }

    public DateOnly FxAsOf { get; private set; }

    /// <summary>True when the user typed their own rate instead of the reference rate.</summary>
    public bool FxIsCustom { get; private set; }

    public Money MonthlyFee { get; private set; }

    public Money TotalMonthlyBilling { get; private set; }

    public Money TotalAnnualBilling { get; private set; }

    /// <summary>The contribution lines as JSON (see <see cref="Lines"/>). Stored inline because they are only ever read with the quote.</summary>
    public string LinesJson { get; private set; } = "[]";

    public QuoteStatus Status { get; private set; }

    public Guid? ConvertedWorkerId { get; private set; }

    public Guid? CreatedByUserId { get; private set; }

    public string CreatedByName { get; private set; } = "";

    public static Quote Create(Guid organizationId, string label, CostEstimate estimate, DateOnly fxAsOf, bool fxIsCustom, Guid? createdByUserId, string createdByName) => new()
    {
        OrganizationId = organizationId,
        Label = Guard.NotBlank(label, "Label", 120),
        CountryCode = estimate.CountryCode,
        AnnualGross = estimate.AnnualGross,
        AnnualContributions = estimate.AnnualContributions,
        AnnualEmploymentCost = estimate.AnnualEmploymentCost,
        BillingCurrency = estimate.BillingCurrency,
        FxRate = estimate.FxRate,
        FxAsOf = fxAsOf,
        FxIsCustom = fxIsCustom,
        MonthlyFee = estimate.MonthlyFee,
        TotalMonthlyBilling = estimate.TotalMonthlyBilling,
        TotalAnnualBilling = estimate.TotalAnnualBilling,
        LinesJson = JsonSerializer.Serialize(estimate.Contributions.Select(c => new QuoteLine(c.Code, c.Name, c.Amount.Amount))),
        Status = QuoteStatus.Open,
        CreatedByUserId = createdByUserId,
        CreatedByName = createdByName.Length > 160 ? createdByName[..160] : createdByName,
    };

    public IReadOnlyList<QuoteLine> Lines() => JsonSerializer.Deserialize<List<QuoteLine>>(LinesJson) ?? [];

    public void Archive()
    {
        Guard.Against(Status == QuoteStatus.Converted, "quote_converted", "A quote that became a hire cannot be archived.");
        Status = QuoteStatus.Archived;
    }

    /// <summary>Idempotent: converting an already-converted quote keeps the first worker.</summary>
    public void MarkConverted(Guid workerId)
    {
        if (Status == QuoteStatus.Converted)
        {
            return;
        }

        Status = QuoteStatus.Converted;
        ConvertedWorkerId = workerId;
    }
}
