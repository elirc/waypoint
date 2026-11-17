using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Pay;

namespace Waypoint.Application.Pay;

/// <summary>
/// Builds and issues Waypoint's invoices to the client. No authorization here (see <see cref="PayrollCalculation"/> for why);
/// callers must already be inside <see cref="IAppDb.InTransactionAsync{T}"/> when a number is allocated.
/// </summary>
public sealed class ClientBilling(IAppDb db, FxRateLookup fx, IInvoiceNumberAllocator numbers) : IScoped
{
    public const int MaxContractorInvoicesPerDocument = 200;

    /// <summary>
    /// The invoice for an approved payroll run: funding (converted at a rate captured now), the management fee per
    /// employee, and any contractor payments not yet passed through. Issued immediately — the client must fund payroll before pay day.
    /// </summary>
    public async Task<ClientInvoice> IssueForRunAsync(PayrollRun run, DateOnly today, DateTimeOffset now, CancellationToken ct)
    {
        var organization = await db.Set<Organization>().FirstAsync(o => o.Id == run.OrganizationId, ct);
        var country = CountryCatalog.Get(run.CountryCode);
        var invoice = ClientInvoice.CreateDraft(organization.Id, organization.BillingCurrency, $"Payroll — {country.Name}, {run.Period.Label}",
            organization.LegalName, organization.Address, organization.TaxId, run.Id);
        var lines = new List<ClientInvoiceLine>();

        var quote = await fx.GetAsync(run.Currency, invoice.Currency, today, ct);
        // One conversion of the run total, not one per payslip: converting 200 rounded amounts drifts by cents.
        lines.Add(invoice.AddLine(ClientInvoiceLineKind.PayrollFunding,
            $"Payroll funding — {country.Name}, {run.Period.Label} ({Count(run.EmployeeCount, "employee")}: gross pay, reimbursements and employer contributions)",
            1m, quote.Convert(run.TotalCost), run.TotalCost, quote, payrollRunId: run.Id));

        var feeQuote = await fx.GetAsync(PlatformFees.EorManagementFee.Currency, invoice.Currency, today, ct);
        lines.Add(invoice.AddLine(ClientInvoiceLineKind.ManagementFee,
            $"Employer of Record management fee — {country.Name}, {run.Period.Label}",
            run.EmployeeCount, feeQuote.Convert(PlatformFees.EorManagementFee), PlatformFees.EorManagementFee * run.EmployeeCount, feeQuote, payrollRunId: run.Id));

        // "Paid in the period": everything paid up to the end of the run's month that has not been billed yet.
        var paidBefore = new DateTimeOffset(run.PeriodEnd.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        lines.AddRange(await AddContractorLinesAsync(invoice, paidBefore, today, ct));

        var sequence = await numbers.NextAsync(ClientInvoice.InvoiceSeries, ct);
        invoice.Issue(ClientInvoice.InvoiceSeries, sequence, today, today.AddDays(PlatformFees.PaymentTermsDays), now);
        run.CaptureBilling(invoice.Id, invoice.Currency, quote.Rate);
        db.Set<ClientInvoice>().Add(invoice);
        db.Set<ClientInvoiceLine>().AddRange(lines);
        return invoice;
    }

    /// <summary>Adds pass-through and fee lines for paid, not-yet-billed contractor invoices and marks them as billed on this document.</summary>
    /// <param name="paidBefore">Exclusive cut-off on the payment time; null = everything paid so far.</param>
    public async Task<IReadOnlyList<ClientInvoiceLine>> AddContractorLinesAsync(ClientInvoice invoice, DateTimeOffset? paidBefore, DateOnly today, CancellationToken ct)
    {
        var unbilled = await db.Set<ContractorInvoice>()
            .Where(i => i.Status == ContractorInvoiceStatus.Paid && i.BilledOnInvoiceId == null && i.PaidAt != null && (paidBefore == null || i.PaidAt < paidBefore))
            .OrderBy(i => i.PaidAt).ThenBy(i => i.Id)
            .Take(MaxContractorInvoicesPerDocument)
            .ToListAsync(ct);
        var lines = new List<ClientInvoiceLine>();
        if (unbilled.Count == 0)
        {
            return lines;
        }

        var quotes = new Dictionary<string, FxQuote>(StringComparer.Ordinal);
        async Task<FxQuote> QuoteAsync(string currency)
        {
            if (!quotes.TryGetValue(currency, out var quote))
            {
                quotes[currency] = quote = await fx.GetAsync(currency, invoice.Currency, today, ct);
            }

            return quote;
        }

        foreach (var contractorInvoice in unbilled)
        {
            var quote = await QuoteAsync(contractorInvoice.Total.Currency);
            lines.Add(invoice.AddLine(ClientInvoiceLineKind.ContractorPassThrough,
                $"Contractor payment — {contractorInvoice.ContractorName}, invoice {contractorInvoice.InvoiceNumber}",
                1m, quote.Convert(contractorInvoice.Total), contractorInvoice.Total, quote, contractorInvoiceId: contractorInvoice.Id, workerId: contractorInvoice.WorkerId));
            contractorInvoice.MarkBilled(invoice.Id);
        }

        // One fee per contractor per calendar month of payment — not per invoice, and never twice for the same month.
        var feeMonths = unbilled
            .Select(i => (i.WorkerId, i.ContractorName, Period: PayPeriod.Containing(DateOnly.FromDateTime(i.PaidAt!.Value.UtcDateTime))))
            .DistinctBy(x => (x.WorkerId, x.Period))
            .ToList();
        var workerIds = feeMonths.Select(f => f.WorkerId).Distinct().ToList();
        var alreadyCharged = (await (
                from line in db.Set<ClientInvoiceLine>()
                join document in db.Set<ClientInvoice>() on line.ClientInvoiceId equals document.Id
                where line.Kind == ClientInvoiceLineKind.ContractorFee && line.WorkerId != null && workerIds.Contains(line.WorkerId.Value)
                      && document.Status != ClientInvoiceStatus.Void
                select new { line.WorkerId, line.FeeYear, line.FeeMonth }).ToListAsync(ct))
            .Select(x => (x.WorkerId!.Value, x.FeeYear ?? 0, x.FeeMonth ?? 0))
            .ToHashSet();
        var feeQuote = await QuoteAsync(PlatformFees.ContractorFee.Currency);
        foreach (var fee in feeMonths.Where(f => !alreadyCharged.Contains((f.WorkerId, f.Period.Year, f.Period.Month))))
        {
            lines.Add(invoice.AddLine(ClientInvoiceLineKind.ContractorFee,
                $"Contractor management fee — {fee.ContractorName}, {fee.Period.Label}",
                1m, feeQuote.Convert(PlatformFees.ContractorFee), PlatformFees.ContractorFee, feeQuote, workerId: fee.WorkerId, feePeriod: fee.Period));
        }

        return lines;
    }

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
}

// ─────────────────────────────────────────────────────────────────────────────
// Queries
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>What the UI shows as the status: the stored status, except that an issued invoice past its due date reads "Overdue".</summary>
public enum ClientInvoiceDisplayStatus
{
    Draft,
    Issued,
    Overdue,
    Paid,
    Void,
}

public sealed record ClientInvoiceSummaryDto(Guid Id, ClientInvoiceKind Kind, string? Number, string Title, ClientInvoiceDisplayStatus Status, Money Total, Money Outstanding, DateOnly? IssueDate, DateOnly? DueDate);

public sealed record BillingOverviewDto(string BillingCurrency, Money Outstanding, Money Overdue, int OverdueCount, int DraftCount, int UnbilledContractorInvoices, PagedResult<ClientInvoiceSummaryDto> Invoices);

public sealed record ClientInvoiceLineDto(int Sequence, ClientInvoiceLineKind Kind, string Description, decimal Quantity, Money UnitAmount, Money Amount, Money SourceAmount, decimal FxRate, DateOnly? FxEffectiveFrom, string? FxSource);

public sealed record ClientInvoicePaymentDto(Guid Id, Money Amount, DateOnly ReceivedOn, string Reference);

public sealed record RelatedDocumentDto(Guid Id, string? Number, Money Total, DateOnly? IssueDate);

public sealed record ClientInvoiceDetailDto(
    Guid Id, ClientInvoiceKind Kind, string? Number, string Title, ClientInvoiceDisplayStatus Status, string Currency,
    Money Total, Money AmountPaid, Money AmountCredited, Money Outstanding,
    DateOnly? IssueDate, DateOnly? DueDate, string? Notes,
    string BillToName, string? BillToAddress, string? BillToTaxId,
    Guid? PayrollRunId, RelatedDocumentDto? CreditedInvoice,
    IReadOnlyList<ClientInvoiceLineDto> Lines, IReadOnlyList<ClientInvoicePaymentDto> Payments, IReadOnlyList<RelatedDocumentDto> CreditNotes, uint Version);

internal static class BillingMapping
{
    public static ClientInvoiceDisplayStatus Display(ClientInvoice invoice, DateOnly today) => invoice.Status switch
    {
        ClientInvoiceStatus.Draft => ClientInvoiceDisplayStatus.Draft,
        ClientInvoiceStatus.Paid => ClientInvoiceDisplayStatus.Paid,
        ClientInvoiceStatus.Void => ClientInvoiceDisplayStatus.Void,
        _ => invoice.IsOverdue(today) ? ClientInvoiceDisplayStatus.Overdue : ClientInvoiceDisplayStatus.Issued,
    };

    public static ClientInvoiceSummaryDto Summary(ClientInvoice i, DateOnly today) =>
        new(i.Id, i.Kind, i.Number, i.Title, Display(i, today), i.Total, i.Outstanding, i.IssueDate, i.DueDate);
}

public sealed class ListClientInvoices(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    /// <param name="status">Optional filter: draft, issued, overdue, paid, void.</param>
    public async Task<BillingOverviewDto> Handle(string? status, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.BillingRead);
        var today = clock.Today();
        var organizationId = currentUser.OrganizationId;
        var billingCurrency = await db.Set<Organization>().Where(o => o.Id == organizationId).Select(o => o.BillingCurrency).FirstAsync(ct);

        var open = db.Set<ClientInvoice>().Where(i => i.Kind == ClientInvoiceKind.Invoice && i.Status == ClientInvoiceStatus.Issued);
        // Grouped by currency because the billing currency of an organization can be changed between invoices.
        var outstanding = await open.GroupBy(i => i.Currency)
            .Select(g => new { Currency = g.Key, Amount = g.Sum(i => i.Total.Amount - i.AmountPaid.Amount - i.AmountCredited.Amount) }).ToListAsync(ct);
        var overdue = await open.Where(i => i.DueDate < today).GroupBy(i => i.Currency)
            .Select(g => new { Currency = g.Key, Amount = g.Sum(i => i.Total.Amount - i.AmountPaid.Amount - i.AmountCredited.Amount), Count = g.Count() }).ToListAsync(ct);
        var drafts = await db.Set<ClientInvoice>().CountAsync(i => i.Status == ClientInvoiceStatus.Draft, ct);
        var unbilled = await db.Set<ContractorInvoice>().CountAsync(i => i.Status == ContractorInvoiceStatus.Paid && i.BilledOnInvoiceId == null, ct);

        var query = db.Set<ClientInvoice>().AsNoTracking();
        query = (status ?? "").Trim().ToLowerInvariant() switch
        {
            "draft" => query.Where(i => i.Status == ClientInvoiceStatus.Draft),
            "issued" => query.Where(i => i.Status == ClientInvoiceStatus.Issued),
            "overdue" => query.Where(i => i.Kind == ClientInvoiceKind.Invoice && i.Status == ClientInvoiceStatus.Issued && i.DueDate < today),
            "paid" => query.Where(i => i.Status == ClientInvoiceStatus.Paid),
            "void" => query.Where(i => i.Status == ClientInvoiceStatus.Void),
            _ => query,
        };
        var invoices = await query.OrderByDescending(i => i.CreatedAt).ThenByDescending(i => i.Id).ToPagedAsync(page, ct);

        return new BillingOverviewDto(
            billingCurrency,
            new Money(outstanding.Where(o => o.Currency == billingCurrency).Sum(o => o.Amount), billingCurrency),
            new Money(overdue.Where(o => o.Currency == billingCurrency).Sum(o => o.Amount), billingCurrency),
            overdue.Sum(o => o.Count),
            drafts,
            unbilled,
            new PagedResult<ClientInvoiceSummaryDto>(invoices.Items.Select(i => BillingMapping.Summary(i, today)).ToList(), invoices.Page, invoices.PageSize, invoices.TotalCount));
    }
}

public sealed class GetClientInvoice(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<ClientInvoiceDetailDto> Handle(Guid invoiceId, CancellationToken ct)
    {
        currentUser.Require(Permissions.BillingRead);
        var today = clock.Today();
        var invoice = await db.Set<ClientInvoice>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId, ct) ?? throw new NotFoundException("Invoice");
        var lines = await db.Set<ClientInvoiceLine>().AsNoTracking().Where(l => l.ClientInvoiceId == invoice.Id).OrderBy(l => l.Sequence).ThenBy(l => l.Id).ToListAsync(ct);
        var payments = await db.Set<ClientInvoicePayment>().AsNoTracking().Where(p => p.ClientInvoiceId == invoice.Id).OrderBy(p => p.ReceivedOn).ThenBy(p => p.Id).ToListAsync(ct);
        var creditNotes = await db.Set<ClientInvoice>().AsNoTracking().Where(i => i.CreditedInvoiceId == invoice.Id).OrderBy(i => i.Sequence).ThenBy(i => i.Id).ToListAsync(ct);
        RelatedDocumentDto? credited = null;
        if (invoice.CreditedInvoiceId is { } creditedId)
        {
            var original = await db.Set<ClientInvoice>().AsNoTracking().FirstAsync(i => i.Id == creditedId, ct);
            credited = new RelatedDocumentDto(original.Id, original.Number, original.Total, original.IssueDate);
        }

        return new ClientInvoiceDetailDto(
            invoice.Id, invoice.Kind, invoice.Number, invoice.Title, BillingMapping.Display(invoice, today), invoice.Currency,
            invoice.Total, invoice.AmountPaid, invoice.AmountCredited, invoice.Outstanding,
            invoice.IssueDate, invoice.DueDate, invoice.Notes,
            invoice.BillToName, invoice.BillToAddress, invoice.BillToTaxId,
            invoice.PayrollRunId, credited,
            lines.Select(l => new ClientInvoiceLineDto(l.Sequence, l.Kind, l.Description, l.Quantity, l.UnitAmount, l.Amount, l.SourceAmount, l.FxRate, l.FxEffectiveFrom, l.FxSource)).ToList(),
            payments.Select(p => new ClientInvoicePaymentDto(p.Id, p.Amount, p.ReceivedOn, p.Reference)).ToList(),
            creditNotes.Select(n => new RelatedDocumentDto(n.Id, n.Number, n.Total, n.IssueDate)).ToList(),
            invoice.Version);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Commands
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Creates a DRAFT invoice for contractor payments that no payroll invoice has picked up (an organization with
/// contractors only never approves a payroll run). A draft has no number and can be deleted; issuing assigns the number.
/// </summary>
public sealed class DraftContractorBilling(IAppDb db, ICurrentUser currentUser, ClientBilling billing, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public async Task<Guid> Handle(CancellationToken ct)
    {
        currentUser.Require(Permissions.BillingManage);
        var today = clock.Today();
        var organizationId = currentUser.OrganizationId;
        var organization = await db.Set<Organization>().FirstAsync(o => o.Id == organizationId, ct);
        var invoice = ClientInvoice.CreateDraft(organization.Id, organization.BillingCurrency, $"Contractor payments to {PayText.Date(today)}", organization.LegalName, organization.Address, organization.TaxId);
        // No cut-off: "paid before now" would skip a payment recorded in this very instant.
        var lines = await billing.AddContractorLinesAsync(invoice, paidBefore: null, today, ct);
        if (lines.Count == 0)
        {
            throw new ConflictException("There are no paid contractor invoices waiting to be billed.");
        }

        db.Set<ClientInvoice>().Add(invoice);
        db.Set<ClientInvoiceLine>().AddRange(lines);
        audit.Record("client_invoice.drafted", nameof(ClientInvoice), invoice.Id, $"Drafted contractor billing for {invoice.Total}");
        await db.SaveChangesAsync(ct);
        return invoice.Id;
    }
}

public sealed class IssueClientInvoice(IAppDb db, ICurrentUser currentUser, IInvoiceNumberAllocator numbers, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public Task<string> Handle(Guid invoiceId, CancellationToken ct)
    {
        currentUser.Require(Permissions.BillingManage);
        var now = clock.GetUtcNow();
        var today = clock.Today();
        // The number is allocated and the invoice saved in ONE transaction: if the save fails, the number is released.
        return db.InTransactionAsync(async () =>
        {
            var invoice = await db.Set<ClientInvoice>().FirstOrDefaultAsync(i => i.Id == invoiceId, ct) ?? throw new NotFoundException("Invoice");
            if (invoice.Status != ClientInvoiceStatus.Draft)
            {
                throw new ConflictException("This invoice has already been issued.");
            }

            var series = invoice.Kind == ClientInvoiceKind.CreditNote ? ClientInvoice.CreditNoteSeries : ClientInvoice.InvoiceSeries;
            var sequence = await numbers.NextAsync(series, ct);
            invoice.Issue(series, sequence, today, today.AddDays(PlatformFees.PaymentTermsDays), now);
            audit.Record("client_invoice.issued", nameof(ClientInvoice), invoice.Id, $"Issued {invoice.Number} for {invoice.Total}");
            await notifier.NotifyPermissionAsync(Permissions.BillingManage, $"Invoice {invoice.Number} issued", $"{invoice.Title}: {invoice.Total}, due {PayText.Date(invoice.DueDate!.Value)}.", $"/billing/invoices/{invoice.Id}", ct);
            await db.SaveChangesAsync(ct);
            return invoice.Number!;
        }, ct);
    }
}

public sealed class DeleteDraftClientInvoice(IAppDb db, ICurrentUser currentUser, IAuditLog audit) : IUseCase
{
    public async Task Handle(Guid invoiceId, CancellationToken ct)
    {
        currentUser.Require(Permissions.BillingManage);
        var invoice = await db.Set<ClientInvoice>().FirstOrDefaultAsync(i => i.Id == invoiceId, ct) ?? throw new NotFoundException("Invoice");
        invoice.EnsureDeletable();
        var lines = await db.Set<ClientInvoiceLine>().Where(l => l.ClientInvoiceId == invoice.Id).ToListAsync(ct);
        var passedThrough = await db.Set<ContractorInvoice>().Where(i => i.BilledOnInvoiceId == invoice.Id).ToListAsync(ct);
        passedThrough.ForEach(i => i.ReleaseBilling()); // they become billable again
        db.Set<ClientInvoiceLine>().RemoveRange(lines);
        db.Set<ClientInvoice>().Remove(invoice);
        audit.Record("client_invoice.draft_deleted", nameof(ClientInvoice), invoice.Id, $"Deleted draft “{invoice.Title}”");
        await db.SaveChangesAsync(ct);
    }
}

public sealed record RecordClientPaymentCommand(Guid InvoiceId, decimal? Amount, DateOnly? ReceivedOn, string Reference);

/// <summary>
/// Records money received from the client. Safe to retry: (invoice, reference) is unique in the database, so the
/// same bank transfer cannot be booked twice even if two people post the form at the same moment.
/// </summary>
public sealed class RecordClientPayment(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(RecordClientPaymentCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.BillingManage);
        var now = clock.GetUtcNow();
        var today = clock.Today();
        var invoice = await db.Set<ClientInvoice>().FirstOrDefaultAsync(i => i.Id == command.InvoiceId, ct) ?? throw new NotFoundException("Invoice");

        // Checked before the amounts: someone re-entering a transfer should be told "already recorded",
        // not "more than is outstanding".
        var reference = (command.Reference ?? "").Trim();
        if (reference.Length > 0 && await db.Set<ClientInvoicePayment>().AnyAsync(p => p.ClientInvoiceId == invoice.Id && p.Reference == reference, ct))
        {
            throw new ConflictException($"A payment with reference “{reference}” is already recorded on this invoice.");
        }

        new Validator()
            .Must(command.Amount is > 0m, "amount", "Enter the amount received.")
            .Must(command.Amount is null || PayParsing.FitsCurrency(command.Amount.Value, invoice.Currency), "amount", $"{invoice.Currency} amounts cannot have that many decimal places.")
            .Must(command.Amount is null || invoice.Status != ClientInvoiceStatus.Issued || command.Amount <= invoice.Outstanding.Amount, "amount", $"Only {invoice.Outstanding} is outstanding.")
            .Must(command.ReceivedOn is not null, "receivedOn", "Enter the date the money arrived.")
            .Must(command.ReceivedOn is null || command.ReceivedOn <= today, "receivedOn", "The date cannot be in the future.")
            .Must(command.ReceivedOn is null || invoice.IssueDate is null || command.ReceivedOn >= invoice.IssueDate, "receivedOn", "The date cannot be before the invoice was issued.")
            .Required(reference, "reference", "Bank reference", 80)
            .ThrowIfInvalid();

        var payment = invoice.RecordPayment(new Money(command.Amount!.Value, invoice.Currency), command.ReceivedOn!.Value, reference, currentUser.UserId, now);
        db.Set<ClientInvoicePayment>().Add(payment);
        audit.Record("client_invoice.payment_recorded", nameof(ClientInvoice), invoice.Id, $"Recorded {payment.Amount} against {invoice.Number} ({reference})", new { amount = payment.Amount.Amount, payment.Reference, payment.ReceivedOn });
        if (invoice.Status == ClientInvoiceStatus.Paid && invoice.PayrollRunId is { } runId)
        {
            await notifier.NotifyPermissionAsync(Permissions.PayrollApprove, "Payroll funded", $"{invoice.Number} is paid in full. The payroll run can now be paid out.", $"/payroll/runs/{runId}", ct);
        }

        await db.SaveOrConflictAsync($"A payment with reference “{reference}” is already recorded on this invoice.", ct);
    }
}

public sealed record IssueCreditNoteCommand(Guid InvoiceId, decimal? Amount, string Reason);

/// <summary>
/// The only way to reduce or cancel an issued invoice. Creates a numbered credit note (its own gap-free series)
/// and applies it; crediting the whole amount of an unpaid invoice voids it.
/// </summary>
public sealed class IssueCreditNote(IAppDb db, ICurrentUser currentUser, IInvoiceNumberAllocator numbers, IAuditLog audit, TimeProvider clock) : IUseCase
{
    /// <param name="command">Amount null = credit everything that is still outstanding.</param>
    public Task<Guid> Handle(IssueCreditNoteCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.BillingManage);
        var now = clock.GetUtcNow();
        var today = clock.Today();
        return db.InTransactionAsync(async () =>
        {
            var invoice = await db.Set<ClientInvoice>().FirstOrDefaultAsync(i => i.Id == command.InvoiceId, ct) ?? throw new NotFoundException("Invoice");
            if (invoice.Kind != ClientInvoiceKind.Invoice || invoice.Status != ClientInvoiceStatus.Issued)
            {
                throw new ConflictException("Only an issued invoice with an outstanding balance can be credited.");
            }

            var amount = command.Amount ?? invoice.Outstanding.Amount;
            new Validator()
                .Must(amount > 0m, "amount", "Enter the amount to credit.")
                .Must(PayParsing.FitsCurrency(amount, invoice.Currency), "amount", $"{invoice.Currency} amounts cannot have that many decimal places.")
                .Must(amount <= invoice.Outstanding.Amount, "amount", $"Only {invoice.Outstanding} is outstanding.")
                .Required(command.Reason, "reason", "Reason", 500)
                .ThrowIfInvalid();

            var credit = new Money(amount, invoice.Currency);
            var (note, line) = invoice.DraftCreditNote(credit, command.Reason);
            var sequence = await numbers.NextAsync(ClientInvoice.CreditNoteSeries, ct);
            note.Issue(ClientInvoice.CreditNoteSeries, sequence, today, today, now);
            invoice.ApplyCredit(credit, now);
            db.Set<ClientInvoice>().Add(note);
            db.Set<ClientInvoiceLine>().Add(line);
            if (invoice.Status == ClientInvoiceStatus.Void)
            {
                // The pass-through never reached the client, so those contractor payments must be billable again.
                var passedThrough = await db.Set<ContractorInvoice>().Where(i => i.BilledOnInvoiceId == invoice.Id).ToListAsync(ct);
                passedThrough.ForEach(i => i.ReleaseBilling());
            }

            audit.Record("client_invoice.credited", nameof(ClientInvoice), invoice.Id, $"Credit note {note.Number} for {credit} against {invoice.Number}: {note.Notes}", new { creditNote = note.Number, amount });
            await db.SaveChangesAsync(ct);
            return note.Id;
        }, ct);
    }
}
