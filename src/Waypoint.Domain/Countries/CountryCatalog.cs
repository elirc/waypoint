using Waypoint.Domain.Common;

namespace Waypoint.Domain.Countries;

/// <summary>
/// The supported-country catalogue. Code, not database rows, on purpose: country rules change through
/// reviewed pull requests and ship with the tests that pin them. See docs/journal/03-architecture.md.
/// ILLUSTRATIVE DATA ONLY — simplified approximations, not legal or tax advice.
/// </summary>
public static class CountryCatalog
{
    private const decimal Top = decimal.MaxValue;

    private static readonly string[] BaseDocs = ["government_id", "tax_id", "bank_details", "proof_of_address"];
    private static readonly string[] BaseDocsWithPermit = [.. BaseDocs, "work_authorization"];

    private static readonly Dictionary<string, CountryProfile> Profiles = new CountryProfile[]
    {
        new("US", "United States", "USD", "Americas",
            [new("SS", "Social Security (OASDI)", 0.062m, 176_100m), new("MEDICARE", "Medicare", 0.0145m), new("FUTA", "Federal unemployment", 0.006m, 7_000m), new("SUTA", "State unemployment (avg.)", 0.027m, 12_000m)],
            [new("SS", "Social Security (OASDI)", 0.062m, 176_100m), new("MEDICARE", "Medicare", 0.0145m)],
            [new(11_925m, 0.10m), new(48_475m, 0.12m), new(103_350m, 0.22m), new(197_300m, 0.24m), new(250_525m, 0.32m), new(626_350m, 0.35m), new(Top, 0.37m)],
            15_000m, 0, 11, 90, 0, 12, PayFrequency.SemiMonthly, 40m, true, BaseDocsWithPermit,
            "At-will employment; no statutory paid leave at federal level. Benefits (health cover) are a market expectation."),
        new("GB", "United Kingdom", "GBP", "Europe",
            [new("NI", "Employer National Insurance", 0.15m), new("PENSION", "Workplace pension (min.)", 0.03m, 50_270m), new("LEVY", "Apprenticeship levy", 0.005m)],
            [new("NI", "Employee National Insurance", 0.08m, 50_270m), new("PENSION", "Workplace pension (min.)", 0.05m, 50_270m)],
            [new(37_700m, 0.20m), new(125_140m, 0.40m), new(Top, 0.45m)],
            12_570m, 28, 8, 180, 30, 12, PayFrequency.Monthly, 37.5m, true, BaseDocsWithPermit,
            "28 days statutory leave including bank holidays. Right-to-work check is mandatory before day one."),
        new("DE", "Germany", "EUR", "Europe",
            [new("PENSION", "Pension insurance", 0.093m, 96_600m), new("HEALTH", "Health insurance", 0.0855m, 66_150m), new("UNEMP", "Unemployment insurance", 0.013m, 96_600m), new("CARE", "Long-term care", 0.018m, 66_150m), new("ACCIDENT", "Accident insurance (avg.)", 0.012m)],
            [new("PENSION", "Pension insurance", 0.093m, 96_600m), new("HEALTH", "Health insurance", 0.0855m, 66_150m), new("UNEMP", "Unemployment insurance", 0.013m, 96_600m), new("CARE", "Long-term care", 0.018m, 66_150m)],
            [new(17_000m, 0.14m), new(66_000m, 0.30m), new(277_000m, 0.42m), new(Top, 0.45m)],
            12_096m, 20, 9, 180, 28, 12, PayFrequency.Monthly, 40m, true, BaseDocsWithPermit,
            "Strong dismissal protection after six months. Written contract terms required within one month of start."),
        new("FR", "France", "EUR", "Europe",
            [new("SOCIAL", "Social security contributions", 0.30m), new("PENSION", "Supplementary pension", 0.06m, 185_000m), new("UNEMP", "Unemployment insurance", 0.0405m, 185_000m), new("TRAINING", "Training and apprenticeship", 0.0168m)],
            [new("SOCIAL", "Social security contributions", 0.11m), new("PENSION", "Supplementary pension", 0.04m, 185_000m), new("CSG", "CSG / CRDS", 0.095m)],
            [new(17_000m, 0.11m), new(71_000m, 0.30m), new(166_000m, 0.41m), new(Top, 0.45m)],
            11_497m, 25, 11, 240, 30, 12, PayFrequency.Monthly, 35m, true, BaseDocsWithPermit,
            "35-hour week; collective bargaining agreements often add a 13th month and extra leave."),
        new("ES", "Spain", "EUR", "Europe",
            [new("SOCIAL", "Common contingencies", 0.236m, 58_914m), new("UNEMP", "Unemployment", 0.055m, 58_914m), new("FOGASA", "Wage guarantee fund", 0.002m, 58_914m), new("TRAINING", "Professional training", 0.006m, 58_914m)],
            [new("SOCIAL", "Common contingencies", 0.047m, 58_914m), new("UNEMP", "Unemployment", 0.0155m, 58_914m), new("TRAINING", "Professional training", 0.001m, 58_914m)],
            [new(12_450m, 0.19m), new(20_200m, 0.24m), new(35_200m, 0.30m), new(60_000m, 0.37m), new(300_000m, 0.45m), new(Top, 0.47m)],
            5_550m, 22, 14, 180, 15, 14, PayFrequency.Monthly, 40m, true, BaseDocsWithPermit,
            "Salary is customarily paid in 14 instalments (extra pay in June and December)."),
        new("NL", "Netherlands", "EUR", "Europe",
            [new("SOCIAL", "Employee insurance schemes", 0.115m, 75_864m), new("HEALTH", "Health care act (Zvw)", 0.0651m, 75_864m), new("PENSION", "Pension (typical)", 0.08m)],
            [new("PENSION", "Pension (typical)", 0.04m)],
            [new(38_441m, 0.3582m), new(76_817m, 0.3748m), new(Top, 0.495m)],
            0m, 20, 9, 60, 30, 12, PayFrequency.Monthly, 40m, true, BaseDocsWithPermit,
            "8% holiday allowance is statutory and usually paid in May; included in quoted annual salary here."),
        new("CA", "Canada", "CAD", "Americas",
            [new("CPP", "Canada Pension Plan", 0.0595m, 71_300m), new("EI", "Employment Insurance", 0.02296m, 65_700m), new("EHT", "Employer health tax (Ontario)", 0.0195m)],
            [new("CPP", "Canada Pension Plan", 0.0595m, 71_300m), new("EI", "Employment Insurance", 0.0164m, 65_700m)],
            [new(57_375m, 0.2005m), new(114_750m, 0.2965m), new(177_882m, 0.3716m), new(253_414m, 0.4341m), new(Top, 0.5353m)],
            16_129m, 10, 9, 90, 14, 12, PayFrequency.BiWeekly, 40m, true, BaseDocsWithPermit,
            "Rules vary by province; figures use Ontario combined federal + provincial rates."),
        new("AU", "Australia", "AUD", "Asia-Pacific",
            [new("SUPER", "Superannuation guarantee", 0.12m, 250_000m), new("PAYROLL_TAX", "Payroll tax (NSW)", 0.0545m), new("WORKCOVER", "Workers compensation (avg.)", 0.015m)],
            [],
            [new(26_800m, 0.16m), new(116_800m, 0.30m), new(171_800m, 0.37m), new(Top, 0.45m)],
            18_200m, 20, 8, 180, 28, 12, PayFrequency.Monthly, 38m, true, BaseDocsWithPermit,
            "National Employment Standards set minimum entitlements; modern awards may add more."),
        new("IN", "India", "INR", "Asia-Pacific",
            [new("EPF", "Provident fund", 0.12m, 180_000m), new("EDLI", "EPF admin and insurance", 0.01m, 180_000m), new("GRATUITY", "Gratuity accrual", 0.0481m)],
            [new("EPF", "Provident fund", 0.12m, 180_000m), new("PT", "Professional tax (flat approx.)", 0.002m, 1_250_000m)],
            [new(400_000m, 0.05m), new(800_000m, 0.10m), new(1_200_000m, 0.15m), new(1_600_000m, 0.20m), new(2_000_000m, 0.25m), new(Top, 0.30m)],
            400_000m, 15, 10, 180, 30, 12, PayFrequency.Monthly, 48m, true, BaseDocs,
            "Gratuity is payable after five years of service; many employers accrue it monthly."),
        new("PH", "Philippines", "PHP", "Asia-Pacific",
            [new("SSS", "Social Security System", 0.10m, 420_000m), new("PHILHEALTH", "PhilHealth", 0.025m, 1_200_000m), new("PAGIBIG", "Pag-IBIG fund", 0.02m, 120_000m)],
            [new("SSS", "Social Security System", 0.05m, 420_000m), new("PHILHEALTH", "PhilHealth", 0.025m, 1_200_000m), new("PAGIBIG", "Pag-IBIG fund", 0.02m, 120_000m)],
            [new(150_000m, 0.15m), new(550_000m, 0.20m), new(1_750_000m, 0.25m), new(7_750_000m, 0.30m), new(Top, 0.35m)],
            250_000m, 5, 18, 180, 30, 13, PayFrequency.SemiMonthly, 48m, true, BaseDocs,
            "13th-month pay is mandatory and due by 24 December."),
        new("BR", "Brazil", "BRL", "Americas",
            [new("INSS", "Social security (INSS)", 0.20m), new("FGTS", "Severance fund (FGTS)", 0.08m), new("RAT", "Work accident insurance (avg.)", 0.02m), new("SYSTEM_S", "Third-party contributions", 0.058m)],
            [new("INSS", "Social security (INSS)", 0.11m, 97_900m)],
            [new(33_919m, 0.075m), new(45_012m, 0.15m), new(55_976m, 0.225m), new(Top, 0.275m)],
            27_110m, 30, 12, 90, 30, 13, PayFrequency.Monthly, 44m, true, BaseDocs,
            "13th salary is mandatory; vacation carries an additional one-third bonus."),
        new("MX", "Mexico", "MXN", "Americas",
            [new("IMSS", "Social security (IMSS)", 0.175m, 1_030_000m), new("INFONAVIT", "Housing fund", 0.05m, 1_030_000m), new("SAR", "Retirement savings", 0.02m, 1_030_000m), new("PAYROLL_TAX", "State payroll tax", 0.03m)],
            [new("IMSS", "Social security (IMSS)", 0.0275m, 1_030_000m)],
            [new(8_952m, 0.0192m), new(75_985m, 0.064m), new(133_536m, 0.1088m), new(155_230m, 0.16m), new(185_853m, 0.1792m), new(374_838m, 0.2136m), new(590_796m, 0.2352m), new(1_127_927m, 0.30m), new(1_503_902m, 0.32m), new(4_511_707m, 0.34m), new(Top, 0.35m)],
            0m, 12, 7, 30, 0, 12, PayFrequency.SemiMonthly, 48m, true, BaseDocs,
            "Aguinaldo (at least 15 days' pay) is due before 20 December; quoted separately from base salary."),
        new("JP", "Japan", "JPY", "Asia-Pacific",
            [new("PENSION", "Employees' pension", 0.0915m, 7_800_000m), new("HEALTH", "Health insurance", 0.05m, 16_680_000m), new("EMPLOYMENT", "Employment insurance", 0.009m), new("ACCIDENT", "Workers' accident insurance", 0.003m), new("CHILD", "Child-rearing contribution", 0.0036m, 7_800_000m)],
            [new("PENSION", "Employees' pension", 0.0915m, 7_800_000m), new("HEALTH", "Health insurance", 0.05m, 16_680_000m), new("EMPLOYMENT", "Employment insurance", 0.0055m)],
            [new(1_950_000m, 0.05m), new(3_300_000m, 0.10m), new(6_950_000m, 0.20m), new(9_000_000m, 0.23m), new(18_000_000m, 0.33m), new(40_000_000m, 0.40m), new(Top, 0.45m)],
            580_000m, 10, 16, 180, 30, 12, PayFrequency.Monthly, 40m, true, BaseDocsWithPermit,
            "Yen has no minor unit: every amount is a whole number. Seasonal bonuses are customary, not statutory."),
        new("SG", "Singapore", "SGD", "Asia-Pacific",
            [new("CPF", "Central Provident Fund", 0.17m, 88_800m), new("SDL", "Skills development levy", 0.0025m, 54_000m)],
            [new("CPF", "Central Provident Fund", 0.20m, 88_800m)],
            [new(20_000m, 0.0m), new(30_000m, 0.02m), new(40_000m, 0.035m), new(80_000m, 0.07m), new(120_000m, 0.115m), new(160_000m, 0.15m), new(200_000m, 0.18m), new(240_000m, 0.19m), new(280_000m, 0.195m), new(320_000m, 0.20m), new(500_000m, 0.22m), new(1_000_000m, 0.23m), new(Top, 0.24m)],
            0m, 7, 11, 180, 7, 12, PayFrequency.Monthly, 44m, true, BaseDocsWithPermit,
            "CPF applies to citizens and permanent residents; foreign workers need an Employment Pass."),
        new("NG", "Nigeria", "NGN", "Africa",
            [new("PENSION", "Pension (PenCom)", 0.10m), new("NSITF", "Employee compensation (NSITF)", 0.01m), new("ITF", "Industrial training fund", 0.01m), new("NHF", "Group life insurance (approx.)", 0.005m)],
            [new("PENSION", "Pension (PenCom)", 0.08m), new("NHF", "National housing fund", 0.025m)],
            [new(300_000m, 0.07m), new(600_000m, 0.11m), new(1_100_000m, 0.15m), new(1_600_000m, 0.19m), new(3_200_000m, 0.21m), new(Top, 0.24m)],
            200_000m, 6, 12, 180, 30, 12, PayFrequency.Monthly, 40m, true, BaseDocs,
            "Consolidated relief allowance simplified to a flat tax-free amount for this demo."),
    }.ToDictionary(p => p.Code, StringComparer.Ordinal);

    public static IReadOnlyCollection<CountryProfile> All { get; } =
        Profiles.Values.OrderBy(p => p.Name, StringComparer.Ordinal).ToList();

    public static bool IsSupported(string? code) => code is not null && Profiles.ContainsKey(code.Trim().ToUpperInvariant());

    public static CountryProfile? Find(string? code) =>
        code is not null && Profiles.TryGetValue(code.Trim().ToUpperInvariant(), out var profile) ? profile : null;

    public static CountryProfile Get(string? code) =>
        Find(code) ?? throw new DomainException("unsupported_country", $"Country '{code}' is not supported.");
}
