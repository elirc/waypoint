using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Pay;

namespace Waypoint.Application.Pay;

public sealed record PayrollCostRowDto(
    int Year, int Month, string CountryCode, string Department, int Payslips,
    Money LocalGross, Money LocalEmployerContributions, Money LocalTotalCost,
    decimal FxRate, Money TotalCost);

public sealed record PayrollCostTotalDto(string Key, int Payslips, Money TotalCost);

public sealed record PayrollCostReportDto(
    int Year, string BillingCurrency, IReadOnlyList<int> AvailableYears,
    IReadOnlyList<PayrollCostRowDto> Rows,
    IReadOnlyList<PayrollCostTotalDto> ByMonth, IReadOnlyList<PayrollCostTotalDto> ByCountry, IReadOnlyList<PayrollCostTotalDto> ByDepartment,
    Money GrandTotal, int ExcludedRows);

/// <summary>
/// Payroll cost by month, country and department, in the billing currency. Built from FINAL payslips only and
/// converted with the rate each run captured at approval — so the report agrees with the invoices and never
/// changes when today's FX rate does.
/// </summary>
public sealed class GetPayrollCostReport(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public const string NoDepartment = "(no department)";

    public async Task<PayrollCostReportDto> Handle(int? year, CancellationToken ct)
    {
        currentUser.RequireAny(Permissions.ReportsRead, Permissions.PayrollRead);
        var organizationId = currentUser.OrganizationId;
        var billingCurrency = await db.Set<Organization>().Where(o => o.Id == organizationId).Select(o => o.BillingCurrency).FirstAsync(ct);
        var years = await db.Set<PayrollRun>().Where(r => r.Status == PayrollRunStatus.Approved || r.Status == PayrollRunStatus.Paid).Select(r => r.Year).Distinct().OrderByDescending(y => y).ToListAsync(ct);
        var reportYear = year is >= 2000 and <= 2100 ? year.Value : years.FirstOrDefault(clock.Today().Year);

        // Aggregated in the database: one row per month × country × department, however many payslips there are.
        var groups = await (
            from payslip in db.Set<Payslip>()
            join run in db.Set<PayrollRun>() on payslip.PayrollRunId equals run.Id
            where payslip.IsFinal && run.Year == reportYear
            group payslip by new { run.Year, run.Month, run.CountryCode, payslip.Department, run.Currency, run.BillingCurrency, run.BillingFxRate } into g
            select new
            {
                g.Key.Year, g.Key.Month, g.Key.CountryCode, g.Key.Department, g.Key.Currency, g.Key.BillingCurrency, g.Key.BillingFxRate,
                Payslips = g.Count(),
                Gross = g.Sum(p => p.Gross.Amount),
                Employer = g.Sum(p => p.EmployerContributions.Amount),
                Total = g.Sum(p => p.TotalCost.Amount),
            }).ToListAsync(ct);

        var rows = new List<PayrollCostRowDto>();
        var excluded = 0;
        foreach (var g in groups.OrderBy(g => g.Month).ThenBy(g => g.CountryCode, StringComparer.Ordinal).ThenBy(g => g.Department ?? "", StringComparer.Ordinal))
        {
            // A run captured in another billing currency (the organization changed it since) cannot be added to these totals.
            if (g.BillingCurrency != billingCurrency || g.BillingFxRate is not { } rate)
            {
                excluded++;
                continue;
            }

            rows.Add(new PayrollCostRowDto(g.Year, g.Month, g.CountryCode, string.IsNullOrWhiteSpace(g.Department) ? NoDepartment : g.Department, g.Payslips,
                new Money(g.Gross, g.Currency), new Money(g.Employer, g.Currency), new Money(g.Total, g.Currency), rate,
                new Money(g.Total, g.Currency).ConvertTo(billingCurrency, rate)));
        }

        IReadOnlyList<PayrollCostTotalDto> Totals(Func<PayrollCostRowDto, string> key) => rows
            .GroupBy(key, StringComparer.Ordinal)
            .Select(g => new PayrollCostTotalDto(g.Key, g.Sum(r => r.Payslips), Money.Sum(g.Select(r => r.TotalCost), billingCurrency)))
            .ToList();

        return new PayrollCostReportDto(
            reportYear, billingCurrency, years, rows,
            Totals(r => new PayPeriod(r.Year, r.Month).ToString()).OrderBy(t => t.Key, StringComparer.Ordinal).ToList(),
            Totals(r => r.CountryCode).OrderByDescending(t => t.TotalCost.Amount).ToList(),
            Totals(r => r.Department).OrderByDescending(t => t.TotalCost.Amount).ToList(),
            Money.Sum(rows.Select(r => r.TotalCost), billingCurrency), excluded);
    }

    /// <summary>The same rows as CSV. Text cells go through <see cref="Csv.Text"/> (formula-injection guard).</summary>
    public async Task<(string FileName, string Content)> ExportCsvAsync(int? year, CancellationToken ct)
    {
        var report = await Handle(year, ct);
        var csv = new StringBuilder();
        csv.AppendCsvLine("Month", "Country", "Department", "Payslips", "Local currency", "Gross (local)", "Employer contributions (local)", "Total cost (local)", "FX rate", "Billing currency", "Total cost (billing)");
        foreach (var row in report.Rows)
        {
            csv.AppendCsvLine(
                Csv.Text(new PayPeriod(row.Year, row.Month).ToString()),
                Csv.Text(CountryCatalog.Find(row.CountryCode)?.Name ?? row.CountryCode),
                Csv.Text(row.Department),
                Csv.Number(row.Payslips),
                Csv.Text(row.LocalGross.Currency),
                Csv.Amount(row.LocalGross),
                Csv.Amount(row.LocalEmployerContributions),
                Csv.Amount(row.LocalTotalCost),
                Csv.Number(row.FxRate),
                Csv.Text(report.BillingCurrency),
                Csv.Amount(row.TotalCost));
        }

        return (string.Create(CultureInfo.InvariantCulture, $"payroll-cost-{report.Year}.csv"), csv.ToString());
    }
}
