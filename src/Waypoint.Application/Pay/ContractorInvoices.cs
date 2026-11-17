using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Pay;

public sealed record ContractorInvoiceSummaryDto(Guid Id, Guid WorkerId, string ContractorName, string InvoiceNumber, ContractorInvoiceStatus Status, DateOnly PeriodStart, DateOnly PeriodEnd, Money Total, DateTimeOffset SubmittedAt, DateTimeOffset? PaidAt, PaymentStatus? PaymentStatus);

public sealed record ContractorInvoiceLineDto(int Sequence, string Description, decimal Quantity, Money UnitPrice, Money Amount);

public sealed record ContractorInvoiceDetailDto(
    Guid Id, Guid WorkerId, string ContractorName, string InvoiceNumber, ContractorInvoiceStatus Status, DateOnly PeriodStart, DateOnly PeriodEnd, Money Total,
    string? Notes, Guid? AttachmentFileId, string? AttachmentFileName, DateTimeOffset SubmittedAt, string? ReviewedByName, DateTimeOffset? ReviewedAt, string? RejectionReason, DateTimeOffset? PaidAt,
    bool BilledToClient, IReadOnlyList<ContractorInvoiceLineDto> Lines, PaymentDto? Payment,
    bool IsOwn, bool CanReview, bool CanPay);

/// <summary>
/// Who may see or review which contractor invoice. Finance, admins and the owner: all of them.
/// A people manager: only invoices of contractors who report to them. Nobody reviews their own invoice.
/// </summary>
internal static class ContractorInvoiceAccess
{
    public static bool IsScopedToReports(ICurrentUser user) => user.Role == OrgRole.PeopleManager;

    /// <summary>Restricts a contractor-invoice query to what a staff reader may see.</summary>
    public static IQueryable<ContractorInvoice> VisibleTo(this IQueryable<ContractorInvoice> invoices, ICurrentUser user, IAppDb db)
    {
        if (!IsScopedToReports(user))
        {
            return invoices;
        }

        // A people manager without a worker record manages nobody: Guid.Empty matches no ManagerWorkerId.
        var managerWorkerId = user.WorkerId ?? Guid.Empty;
        var reports = db.Set<Worker>().Where(w => w.ManagerWorkerId == managerWorkerId).Select(w => w.Id);
        return invoices.Where(i => reports.Contains(i.WorkerId));
    }

    public static async Task<bool> ManagesAsync(ICurrentUser user, IAppDb db, Guid workerId, CancellationToken ct)
    {
        if (!IsScopedToReports(user))
        {
            return true;
        }

        return user.WorkerId is { } managerWorkerId && await db.Set<Worker>().AnyAsync(w => w.Id == workerId && w.ManagerWorkerId == managerWorkerId, ct);
    }
}

public sealed class ListContractorInvoices(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<PagedResult<ContractorInvoiceSummaryDto>> Handle(ContractorInvoiceStatus? status, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.ContractorInvoicesRead);
        var query = db.Set<ContractorInvoice>().AsNoTracking().VisibleTo(currentUser, db);
        if (status is { } s)
        {
            query = query.Where(i => i.Status == s);
        }

        return await ContractorInvoiceQueries.PageAsync(db, query, page, ct);
    }

    /// <summary>Counts per status for the tab strip (same visibility rule as the list).</summary>
    public async Task<IReadOnlyDictionary<ContractorInvoiceStatus, int>> CountsAsync(CancellationToken ct)
    {
        currentUser.Require(Permissions.ContractorInvoicesRead);
        var counts = await db.Set<ContractorInvoice>().VisibleTo(currentUser, db).GroupBy(i => i.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        return counts.ToDictionary(c => c.Key, c => c.Count);
    }
}

public sealed class ListMyContractorInvoices(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<PagedResult<ContractorInvoiceSummaryDto>> Handle(PageRequest page, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        return await ContractorInvoiceQueries.PageAsync(db, db.Set<ContractorInvoice>().AsNoTracking().Where(i => i.WorkerId == workerId), page, ct);
    }
}

internal static class ContractorInvoiceQueries
{
    public static async Task<PagedResult<ContractorInvoiceSummaryDto>> PageAsync(IAppDb db, IQueryable<ContractorInvoice> query, PageRequest page, CancellationToken ct)
    {
        var paged = await query.OrderByDescending(i => i.SubmittedAt).ThenByDescending(i => i.Id).ToPagedAsync(page, ct);
        var ids = paged.Items.Select(i => i.Id).ToList();
        var payments = await db.Set<Payment>().Where(p => p.Purpose == PaymentPurpose.ContractorInvoice && ids.Contains(p.TargetId))
            .Select(p => new { p.TargetId, p.Status }).ToDictionaryAsync(p => p.TargetId, p => p.Status, ct);
        return new PagedResult<ContractorInvoiceSummaryDto>(
            paged.Items.Select(i => new ContractorInvoiceSummaryDto(i.Id, i.WorkerId, i.ContractorName, i.InvoiceNumber, i.Status, i.PeriodStart, i.PeriodEnd, i.Total, i.SubmittedAt, i.PaidAt,
                payments.TryGetValue(i.Id, out var status) ? status : null)).ToList(),
            paged.Page, paged.PageSize, paged.TotalCount);
    }
}

public sealed class GetContractorInvoice(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<ContractorInvoiceDetailDto> Handle(Guid invoiceId, CancellationToken ct)
    {
        var invoice = await db.Set<ContractorInvoice>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId, ct) ?? throw new NotFoundException("Contractor invoice");
        var isOwn = currentUser.WorkerId == invoice.WorkerId;
        var staffAccess = currentUser.Can(Permissions.ContractorInvoicesRead) && await ContractorInvoiceAccess.ManagesAsync(currentUser, db, invoice.WorkerId, ct);
        if (!isOwn && !staffAccess)
        {
            // 404, not 403: an invoice outside your scope does not exist as far as you can tell.
            throw new NotFoundException("Contractor invoice");
        }

        var lines = await db.Set<ContractorInvoiceLine>().AsNoTracking().Where(l => l.ContractorInvoiceId == invoice.Id).OrderBy(l => l.Sequence).ThenBy(l => l.Id).ToListAsync(ct);
        var key = Payment.KeyFor(PaymentPurpose.ContractorInvoice, invoice.Id);
        var payment = await db.Set<Payment>().AsNoTracking().FirstOrDefaultAsync(p => p.IdempotencyKey == key, ct);
        var attachmentName = invoice.AttachmentFileId is { } fileId
            ? await db.Set<Domain.Platform.StoredFile>().Where(f => f.Id == fileId).Select(f => f.FileName).FirstOrDefaultAsync(ct)
            : null;

        var canReview = !isOwn && staffAccess && currentUser.Can(Permissions.ContractorInvoicesApprove) && invoice.Status == ContractorInvoiceStatus.Submitted;
        var canPay = currentUser.Can(Permissions.ContractorInvoicesPay) && invoice.Status == ContractorInvoiceStatus.Approved && payment?.Status != PaymentStatus.Pending;
        return new ContractorInvoiceDetailDto(
            invoice.Id, invoice.WorkerId, invoice.ContractorName, invoice.InvoiceNumber, invoice.Status, invoice.PeriodStart, invoice.PeriodEnd, invoice.Total,
            invoice.Notes, invoice.AttachmentFileId, attachmentName, invoice.SubmittedAt, invoice.ReviewedByName, invoice.ReviewedAt, invoice.RejectionReason, invoice.PaidAt,
            invoice.BilledOnInvoiceId is not null,
            lines.Select(l => new ContractorInvoiceLineDto(l.Sequence, l.Description, l.Quantity, l.UnitPrice, l.Amount)).ToList(),
            payment is null ? null : PaymentMapping.ToDto(payment),
            isOwn, canReview, canPay);
    }
}

public sealed record ContractorInvoiceLineInput(string? Description, decimal? Quantity, decimal? UnitPrice);

public sealed record SubmitContractorInvoiceCommand(string InvoiceNumber, DateOnly? PeriodStart, DateOnly? PeriodEnd, IReadOnlyList<ContractorInvoiceLineInput> Lines, string? Notes);

/// <summary>What the submit form needs to know about the signed-in contractor's contract.</summary>
public sealed record ContractorTermsDto(Guid WorkerId, string Name, PayBasis PayBasis, Money Rate, bool CanSubmit);

/// <summary>
/// Self-service: a contractor bills the client. Hourly contractors bill hours at their CONTRACT rate (a rate typed
/// into the form is ignored — the contract is the source of truth); monthly contractors bill their fee and may add other lines.
/// </summary>
public sealed class SubmitContractorInvoice(IAppDb db, ICurrentUser currentUser, IFileStorage files, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task<ContractorTermsDto?> TermsAsync(CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var worker = await db.Set<Worker>().AsNoTracking().FirstOrDefaultAsync(w => w.Id == workerId, ct);
        return worker is null || worker.Type != WorkerType.Contractor
            ? null
            : new ContractorTermsDto(worker.Id, worker.FullName, worker.PayBasis, worker.Compensation, worker.Status is WorkerStatus.Active or WorkerStatus.Offboarding or WorkerStatus.Ended);
    }

    public async Task<Guid> Handle(SubmitContractorInvoiceCommand command, FileUpload? attachment, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");
        if (worker.Type != WorkerType.Contractor)
        {
            throw new ForbiddenException("Only contractors submit invoices; employees are paid through payroll.");
        }

        var now = clock.GetUtcNow();
        var today = clock.Today();
        var currency = worker.Compensation.Currency;
        var hourly = worker.PayBasis == PayBasis.Hourly;
        var number = (command.InvoiceNumber ?? "").Trim();

        var validator = new Validator()
            .Required(number, "invoiceNumber", "Invoice number", 40)
            .Must(command.PeriodStart is not null, "periodStart", "Enter the first day the invoice covers.")
            .Must(command.PeriodEnd is not null, "periodEnd", "Enter the last day the invoice covers.")
            .MaxLength(command.Notes, "notes", "Notes", 1000);
        if (command.PeriodStart is { } start && command.PeriodEnd is { } end)
        {
            validator
                .Must(end >= start, "periodEnd", "The period end cannot be before its start.")
                .Must(end <= today.AddDays(31), "periodEnd", "The period cannot end more than a month from now.")
                .Must(worker.StartDate is null || end >= worker.StartDate, "periodEnd", "The period is before your engagement started.")
                .Must(end.DayNumber - start.DayNumber <= 366, "periodEnd", "An invoice can cover at most one year.");
        }

        // Rows the contractor left completely empty are ignored; a half-filled row is an error on that row.
        var drafts = new List<ContractorInvoiceLineDraft>();
        for (var index = 0; index < command.Lines.Count; index++)
        {
            var line = command.Lines[index];
            var empty = string.IsNullOrWhiteSpace(line.Description) && line.Quantity is null && (hourly || line.UnitPrice is null);
            if (empty)
            {
                continue;
            }

            var key = $"lines[{index}]";
            var unitPrice = hourly ? worker.Compensation.Amount : line.UnitPrice;
            validator
                .Required(line.Description, $"{key}.description", "Description", 200)
                .Must(line.Quantity is > 0m and <= 10_000m, $"{key}.quantity", hourly ? "Enter the hours worked." : "Enter a quantity greater than zero.")
                .Must(line.Quantity is null || decimal.Round(line.Quantity.Value, 2) == line.Quantity.Value, $"{key}.quantity", "Use at most two decimal places.")
                .Must(unitPrice is > 0m, $"{key}.unitPrice", "Enter a unit price greater than zero.")
                .Must(unitPrice is null || PayParsing.FitsCurrency(unitPrice.Value, currency), $"{key}.unitPrice", $"{currency} amounts cannot have that many decimal places.");
            drafts.Add(new ContractorInvoiceLineDraft(line.Description ?? "", line.Quantity ?? 0m, unitPrice ?? 0m));
        }

        validator
            .Must(drafts.Count > 0, "lines", "Add at least one line.")
            .Must(drafts.Count <= ContractorInvoice.MaxLines, "lines", $"An invoice can have at most {ContractorInvoice.MaxLines} lines.");
        if (number.Length > 0 && await db.Set<ContractorInvoice>().AnyAsync(i => i.WorkerId == worker.Id && i.InvoiceNumber == number && i.Status != ContractorInvoiceStatus.Rejected, ct))
        {
            validator.Add("invoiceNumber", $"You have already submitted invoice {number}. Use a new number.");
        }

        if (attachment is not null)
        {
            validator.Must(Domain.Platform.StoredFile.UploadableDocumentTypes.Contains(attachment.ContentType), "attachment", "Attach a PDF, PNG or JPEG file.");
        }

        validator.ThrowIfInvalid();

        var (invoice, lines) = ContractorInvoice.Submit(worker, number, command.PeriodStart!.Value, command.PeriodEnd!.Value, drafts, command.Notes, now);
        if (attachment is not null)
        {
            // Owner = the contractor (can always download their own file); staff need the read permission.
            var file = await files.SaveAsync(attachment.Content, attachment.FileName, attachment.ContentType, "contractor_invoice", worker.Id, Permissions.ContractorInvoicesRead, ct);
            invoice.AttachFile(file.Id);
        }

        db.Set<ContractorInvoice>().Add(invoice);
        db.Set<ContractorInvoiceLine>().AddRange(lines);
        audit.Record("contractor_invoice.submitted", nameof(ContractorInvoice), invoice.Id, $"{worker.FullName} submitted invoice {invoice.InvoiceNumber} for {invoice.Total}");
        var link = $"/contractor-invoices/{invoice.Id}";
        var body = $"{worker.FullName} submitted invoice {invoice.InvoiceNumber} for {invoice.Total}.";
        // Finance (pay permission) plus this contractor's own manager — not every people manager in the company.
        await notifier.NotifyPermissionAsync(Permissions.ContractorInvoicesPay, "Contractor invoice to review", body, link, ct);
        if (worker.ManagerWorkerId is { } managerWorkerId)
        {
            await notifier.NotifyWorkerAsync(managerWorkerId, "Contractor invoice to review", body, link, ct);
        }

        // contractor_invoices (organization, worker, number) is unique: a double submit cannot create two invoices.
        await db.SaveOrConflictAsync($"You have already submitted invoice {number}. Use a new number.", ct);
        return invoice.Id;
    }
}

public sealed record ReviewContractorInvoiceCommand(Guid InvoiceId, bool Approve, string? Reason = null);

public sealed class ReviewContractorInvoice(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(ReviewContractorInvoiceCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.ContractorInvoicesApprove);
        var userId = currentUser.RequireUserId();
        var invoice = await db.Set<ContractorInvoice>().FirstOrDefaultAsync(i => i.Id == command.InvoiceId, ct) ?? throw new NotFoundException("Contractor invoice");
        if (!await ContractorInvoiceAccess.ManagesAsync(currentUser, db, invoice.WorkerId, ct))
        {
            throw new NotFoundException("Contractor invoice");
        }

        if (currentUser.WorkerId == invoice.WorkerId)
        {
            throw new ForbiddenException("You cannot review your own invoice.");
        }

        var now = clock.GetUtcNow();
        if (command.Approve)
        {
            invoice.Approve(userId, currentUser.DisplayName, now);
            audit.Record("contractor_invoice.approved", nameof(ContractorInvoice), invoice.Id, $"Approved invoice {invoice.InvoiceNumber} from {invoice.ContractorName} ({invoice.Total})");
            await notifier.NotifyWorkerAsync(invoice.WorkerId, "Invoice approved", $"Your invoice {invoice.InvoiceNumber} was approved and is queued for payment.", $"/me/pay/invoices/{invoice.Id}", ct);
            await notifier.NotifyPermissionAsync(Permissions.ContractorInvoicesPay, "Contractor invoice ready to pay", $"{invoice.ContractorName}, invoice {invoice.InvoiceNumber}: {invoice.Total}.", $"/contractor-invoices/{invoice.Id}", ct);
        }
        else
        {
            new Validator().Required(command.Reason, "reason", "Reason", 500).ThrowIfInvalid();
            invoice.Reject(userId, currentUser.DisplayName, command.Reason!, now);
            audit.Record("contractor_invoice.rejected", nameof(ContractorInvoice), invoice.Id, $"Rejected invoice {invoice.InvoiceNumber} from {invoice.ContractorName}: {invoice.RejectionReason}");
            await notifier.NotifyWorkerAsync(invoice.WorkerId, "Invoice rejected", $"Your invoice {invoice.InvoiceNumber} was rejected: {invoice.RejectionReason}", $"/me/pay/invoices/{invoice.Id}", ct);
        }

        // Two reviewers at once: the second save fails on the invoice's Version token.
        await db.SaveChangesAsync(ct);
    }
}
