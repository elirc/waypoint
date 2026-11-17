using Waypoint.Domain.Common;
using Waypoint.Domain.Workforce;

namespace Waypoint.Domain.Pay;

/// <summary>
/// One employee's pay for one run. While the run is open it is a working copy that recalculation replaces.
/// At approval it is finalised and from then on it is a SNAPSHOT: it has no method that changes an amount,
/// and it copies the worker's name, title, department and salary so later HR changes cannot rewrite history.
/// </summary>
public sealed class Payslip : TenantEntity
{
    private Payslip()
    {
    }

    public Guid PayrollRunId { get; private set; }

    public Guid WorkerId { get; private set; }

    public string WorkerName { get; private set; } = "";

    public string JobTitle { get; private set; } = "";

    public string? Department { get; private set; }

    public string CountryCode { get; private set; } = "";

    public int Year { get; private set; }

    public int Month { get; private set; }

    public DateOnly PeriodStart { get; private set; }

    public DateOnly PeriodEnd { get; private set; }

    public DateOnly PayDate { get; private set; }

    public Money AnnualSalary { get; private set; }

    public int WorkingDays { get; private set; }

    public int PaidDays { get; private set; }

    public decimal UnpaidLeaveDays { get; private set; }

    public Money Gross { get; private set; }

    public Money EmployeeContributions { get; private set; }

    public Money IncomeTax { get; private set; }

    public Money OtherDeductions { get; private set; }

    public Money Reimbursements { get; private set; }

    public Money Net { get; private set; }

    public Money EmployerContributions { get; private set; }

    /// <summary>Gross + reimbursements + employer contributions.</summary>
    public Money TotalCost { get; private set; }

    public bool IsFinal { get; private set; }

    public DateTimeOffset? FinalizedAt { get; private set; }

    public bool IsProrated => PaidDays != WorkingDays || UnpaidLeaveDays > 0m;

    /// <summary>Builds the payslip and its lines from a calculation. The caller adds both to the unit of work.</summary>
    public static (Payslip Payslip, IReadOnlyList<PayslipLine> Lines) FromCalculation(PayrollRun run, Worker worker, GrossToNetResult result)
    {
        Guard.Against(run.IsFinal, "run_final", "Payslips cannot be added to an approved run.");
        Guard.Against(result.Currency != run.Currency, "currency_mismatch", $"Payslips on this run must be in {run.Currency}.");
        var payslip = new Payslip
        {
            OrganizationId = run.OrganizationId,
            PayrollRunId = run.Id,
            WorkerId = worker.Id,
            WorkerName = worker.FullName,
            JobTitle = worker.JobTitle,
            Department = worker.Department,
            CountryCode = run.CountryCode,
            Year = run.Year,
            Month = run.Month,
            PeriodStart = run.PeriodStart,
            PeriodEnd = run.PeriodEnd,
            PayDate = run.PayDate,
            AnnualSalary = worker.Compensation,
            WorkingDays = result.WorkingDays,
            PaidDays = result.PaidDays,
            UnpaidLeaveDays = result.UnpaidLeaveDays,
            Gross = result.Gross,
            EmployeeContributions = result.EmployeeContributions,
            IncomeTax = result.IncomeTax,
            OtherDeductions = result.OtherDeductions,
            Reimbursements = result.Reimbursements,
            Net = result.Net,
            EmployerContributions = result.EmployerContributions,
            TotalCost = result.TotalCost,
        };
        var lines = result.Lines.Select((line, index) => PayslipLine.Create(payslip, index + 1, line)).ToList();
        return (payslip, lines);
    }

    public void FinalizeSnapshot(DateTimeOffset now)
    {
        Guard.Against(IsFinal, "payslip_final", "This payslip is already final.");
        IsFinal = true;
        FinalizedAt = now;
    }

    /// <summary>Called before a recalculation deletes the working copy. A final payslip can never be removed.</summary>
    public void EnsureReplaceable() =>
        Guard.Against(IsFinal, "payslip_final", "A final payslip cannot be changed. Add a correction to the next run instead.");
}

public sealed class PayslipLine : TenantEntity
{
    private PayslipLine()
    {
    }

    public Guid PayslipId { get; private set; }

    /// <summary>Print order within the payslip (1-based).</summary>
    public int Sequence { get; private set; }

    public PayLineCategory Category { get; private set; }

    public string Code { get; private set; } = "";

    public string Description { get; private set; } = "";

    public Money Amount { get; private set; }

    public decimal? Quantity { get; private set; }

    /// <summary>Where the line came from (another module's record or a manual adjustment), if anywhere.</summary>
    public string? SourceType { get; private set; }

    public Guid? SourceId { get; private set; }

    internal static PayslipLine Create(Payslip payslip, int sequence, PayLine line) => new()
    {
        OrganizationId = payslip.OrganizationId,
        PayslipId = payslip.Id,
        Sequence = sequence,
        Category = line.Category,
        Code = line.Code.Length > 60 ? line.Code[..60] : line.Code,
        Description = line.Description.Length > 300 ? line.Description[..300] : line.Description,
        Amount = line.Amount,
        Quantity = line.Quantity,
        SourceType = line.SourceType,
        SourceId = line.SourceId,
    };
}
