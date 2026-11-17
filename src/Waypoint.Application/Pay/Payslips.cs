using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Pay;

public sealed record PayslipSummaryDto(Guid Id, Guid WorkerId, string WorkerName, string CountryCode, int Year, int Month, DateOnly PayDate, Money Gross, Money Net, bool IsFinal, PaymentStatus? PaymentStatus);

public sealed record PayslipLineDto(PayLineCategory Category, string Code, string Description, Money Amount, decimal? Quantity);

/// <summary>Calendar-year totals up to and including the payslip's month, from final payslips only.</summary>
public sealed record YearToDateDto(Money Gross, Money EmployeeContributions, Money IncomeTax, Money OtherDeductions, Money Reimbursements, Money Net, Money EmployerContributions, int Payslips);

public sealed record PayslipDetailDto(
    Guid Id, Guid PayrollRunId, Guid WorkerId, string WorkerName, string JobTitle, string? Department, string CountryCode, string EmployerName,
    int Year, int Month, DateOnly PeriodStart, DateOnly PeriodEnd, DateOnly PayDate, Money AnnualSalary, int WorkingDays, int PaidDays, decimal UnpaidLeaveDays,
    Money Gross, Money EmployeeContributions, Money IncomeTax, Money OtherDeductions, Money Reimbursements, Money Net, Money EmployerContributions, Money TotalCost,
    bool IsFinal, IReadOnlyList<PayslipLineDto> Lines, YearToDateDto YearToDate, PaymentStatus? PaymentStatus, DateTimeOffset? PaidAt, bool IsOwn);

/// <summary>
/// One payslip. The employee it belongs to may read it once it is final; staff with payroll.read may read any,
/// including working copies. Everyone else gets "not found" — including for ids in another organization.
/// </summary>
public sealed class GetPayslip(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<PayslipDetailDto> Handle(Guid payslipId, CancellationToken ct)
    {
        if (!currentUser.IsAuthenticated)
        {
            throw new ForbiddenException("Sign in to see payslips.");
        }

        var payslip = await db.Set<Payslip>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == payslipId, ct) ?? throw new NotFoundException("Payslip");
        var isStaff = currentUser.Can(Permissions.PayrollRead);
        var isOwn = currentUser.WorkerId == payslip.WorkerId;
        if (!isStaff && !(isOwn && payslip.IsFinal))
        {
            throw new NotFoundException("Payslip");
        }

        var lines = await db.Set<PayslipLine>().AsNoTracking().Where(l => l.PayslipId == payslip.Id).OrderBy(l => l.Sequence).ThenBy(l => l.Id).ToListAsync(ct);

        var currency = payslip.Gross.Currency;
        var history = await db.Set<Payslip>().AsNoTracking()
            .Where(p => p.WorkerId == payslip.WorkerId && p.Year == payslip.Year && p.Month <= payslip.Month && (p.IsFinal || p.Id == payslip.Id) && p.Gross.Currency == currency)
            .ToListAsync(ct); // at most 12 rows
        Money Sum(Func<Payslip, Money> pick) => Money.Sum(history.Select(pick), currency);
        var ytd = new YearToDateDto(Sum(p => p.Gross), Sum(p => p.EmployeeContributions), Sum(p => p.IncomeTax), Sum(p => p.OtherDeductions), Sum(p => p.Reimbursements), Sum(p => p.Net), Sum(p => p.EmployerContributions), history.Count);

        var key = Payment.KeyFor(PaymentPurpose.Payslip, payslip.Id);
        var payment = await db.Set<Payment>().AsNoTracking().Where(p => p.IdempotencyKey == key).Select(p => new { p.Status, p.CompletedAt }).FirstOrDefaultAsync(ct);
        var organizationId = payslip.OrganizationId;
        var employer = await db.Set<Organization>().Where(o => o.Id == organizationId).Select(o => o.LegalName).FirstAsync(ct);

        return new PayslipDetailDto(
            payslip.Id, payslip.PayrollRunId, payslip.WorkerId, payslip.WorkerName, payslip.JobTitle, payslip.Department, payslip.CountryCode, employer,
            payslip.Year, payslip.Month, payslip.PeriodStart, payslip.PeriodEnd, payslip.PayDate, payslip.AnnualSalary, payslip.WorkingDays, payslip.PaidDays, payslip.UnpaidLeaveDays,
            payslip.Gross, payslip.EmployeeContributions, payslip.IncomeTax, payslip.OtherDeductions, payslip.Reimbursements, payslip.Net, payslip.EmployerContributions, payslip.TotalCost,
            payslip.IsFinal, lines.Select(l => new PayslipLineDto(l.Category, l.Code, l.Description, l.Amount, l.Quantity)).ToList(), ytd,
            payment?.Status, payment?.Status == PaymentStatus.Succeeded ? payment.CompletedAt : null, isOwn);
    }
}

public sealed class ListPayslips(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    /// <summary>Staff view (payroll.read): every payslip, optionally for one worker and/or year.</summary>
    public async Task<PagedResult<PayslipSummaryDto>> Handle(Guid? workerId, int? year, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollRead);
        var query = db.Set<Payslip>().AsNoTracking();
        if (workerId is { } id)
        {
            query = query.Where(p => p.WorkerId == id);
        }

        if (year is { } y)
        {
            query = query.Where(p => p.Year == y);
        }

        return await PayslipQueries.PageAsync(db, query, page, ct);
    }

    /// <summary>Self-service: the caller's own FINAL payslips, newest first.</summary>
    public async Task<PagedResult<PayslipSummaryDto>> MineAsync(PageRequest page, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        return await PayslipQueries.PageAsync(db, db.Set<Payslip>().AsNoTracking().Where(p => p.WorkerId == workerId && p.IsFinal), page, ct);
    }
}

internal static class PayslipQueries
{
    public static async Task<PagedResult<PayslipSummaryDto>> PageAsync(IAppDb db, IQueryable<Payslip> query, PageRequest page, CancellationToken ct)
    {
        var paged = await query.OrderByDescending(p => p.Year).ThenByDescending(p => p.Month).ThenBy(p => p.WorkerName).ThenBy(p => p.Id).ToPagedAsync(page, ct);
        var ids = paged.Items.Select(p => p.Id).ToList();
        var payments = await db.Set<Payment>().Where(p => p.Purpose == PaymentPurpose.Payslip && ids.Contains(p.TargetId))
            .Select(p => new { p.TargetId, p.Status }).ToDictionaryAsync(p => p.TargetId, p => p.Status, ct);
        return new PagedResult<PayslipSummaryDto>(
            paged.Items.Select(p => new PayslipSummaryDto(p.Id, p.WorkerId, p.WorkerName, p.CountryCode, p.Year, p.Month, p.PayDate, p.Gross, p.Net, p.IsFinal, payments.TryGetValue(p.Id, out var status) ? status : null)).ToList(),
            paged.Page, paged.PageSize, paged.TotalCount);
    }
}

public sealed record MyPayDto(WorkerType WorkerType, string Name, string CountryCode, PagedResult<PayslipSummaryDto>? Payslips, ContractorTermsDto? ContractorTerms, PagedResult<ContractorInvoiceSummaryDto>? Invoices);

/// <summary>The data behind /me/pay: payslips for an employee, invoices for a contractor.</summary>
public sealed class GetMyPay(IAppDb db, ICurrentUser currentUser, ListPayslips payslips, ListMyContractorInvoices invoices, SubmitContractorInvoice submit) : IUseCase
{
    public async Task<MyPayDto> Handle(PageRequest page, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var worker = await db.Set<Worker>().AsNoTracking().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");
        return worker.Type == WorkerType.Contractor
            ? new MyPayDto(worker.Type, worker.FullName, worker.CountryCode, null, await submit.TermsAsync(ct), await invoices.Handle(page, ct))
            : new MyPayDto(worker.Type, worker.FullName, worker.CountryCode, await payslips.MineAsync(page, ct), null, null);
    }
}
