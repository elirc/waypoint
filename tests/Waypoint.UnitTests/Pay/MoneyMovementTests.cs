using Waypoint.Application.Pay;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.UnitTests.Pay;

public sealed class ContractorInvoiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid Reviewer = Guid.NewGuid();

    private static Worker Contractor(decimal rate = 55m, string currency = "USD", PayBasis basis = PayBasis.Hourly, bool active = true)
    {
        var worker = Worker.Create(Guid.NewGuid(), WorkerType.Contractor, "Mateo", "Silva", "mateo@example.test", "BR", "Developer", new Money(rate, currency), basis, new DateOnly(2025, 7, 7));
        if (active)
        {
            worker.StartOnboarding();
            worker.Activate(new DateOnly(2025, 7, 7));
        }

        return worker;
    }

    private static ContractorInvoice Submitted(Worker? contractor = null) =>
        ContractorInvoice.Submit(contractor ?? Contractor(), "MS-001", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), [new("Sprint 21", 64m, 55m)], null, Now).Invoice;

    [Fact]
    public void Hours_times_rate_are_rounded_per_line_and_summed()
    {
        // 18.5 h × 55.00 = 1,017.50; 0.33 h × 55.00 = 18.15; 64 h × 55.00 = 3,520.00 → 4,555.65
        var (invoice, lines) = ContractorInvoice.Submit(Contractor(), "MS-002", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31),
            [new("Sprint 21", 64m, 55m), new("Bug fixes", 18.5m, 55m), new("Call", 0.33m, 55m)], "  ", Now);

        Assert.Equal(new[] { 3_520.00m, 1_017.50m, 18.15m }, lines.Select(l => l.Amount.Amount));
        Assert.Equal(new Money(4_555.65m, "USD"), invoice.Total);
        Assert.Equal(ContractorInvoiceStatus.Submitted, invoice.Status);
        Assert.Null(invoice.Notes);
        Assert.Equal("contractor_invoice.submitted", Assert.Single(invoice.DomainEvents).EventType);
    }

    [Fact]
    public void A_yen_contractor_bills_whole_yen()
    {
        var contractor = Contractor(4_500m, "JPY");

        var (invoice, _) = ContractorInvoice.Submit(contractor, "JP-1", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), [new("Design", 10.25m, 4_500m)], null, Now);

        Assert.Equal(new Money(46_125m, "JPY"), invoice.Total);
        Assert.Equal("invalid_unit_price", Assert.Throws<DomainException>(() =>
            ContractorInvoice.Submit(contractor, "JP-2", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), [new("Design", 1m, 4_500.5m)], null, Now)).Code);
    }

    [Fact]
    public void Employees_inactive_contractors_and_malformed_invoices_are_rejected()
    {
        var employee = PayslipTests.Employee();
        var period = (Start: new DateOnly(2026, 10, 1), End: new DateOnly(2026, 10, 31));
        ContractorInvoiceLineDraft[] line = [new("Work", 1m, 55m)];

        Assert.Equal("not_a_contractor", Assert.Throws<DomainException>(() => ContractorInvoice.Submit(employee, "X", period.Start, period.End, line, null, Now)).Code);
        Assert.Equal("contractor_not_active", Assert.Throws<DomainException>(() => ContractorInvoice.Submit(Contractor(active: false), "X", period.Start, period.End, line, null, Now)).Code);
        Assert.Equal("invalid_period", Assert.Throws<DomainException>(() => ContractorInvoice.Submit(Contractor(), "X", period.End, period.Start, line, null, Now)).Code);
        Assert.Equal("no_lines", Assert.Throws<DomainException>(() => ContractorInvoice.Submit(Contractor(), "X", period.Start, period.End, [], null, Now)).Code);
        Assert.Equal("required", Assert.Throws<DomainException>(() => ContractorInvoice.Submit(Contractor(), " ", period.Start, period.End, line, null, Now)).Code);
        Assert.Equal("invalid_quantity", Assert.Throws<DomainException>(() => ContractorInvoice.Submit(Contractor(), "X", period.Start, period.End, [new("Work", 0m, 55m)], null, Now)).Code);
        Assert.Equal("invalid_quantity", Assert.Throws<DomainException>(() => ContractorInvoice.Submit(Contractor(), "X", period.Start, period.End, [new("Work", 1.234m, 55m)], null, Now)).Code);
        Assert.Equal("invalid_unit_price", Assert.Throws<DomainException>(() => ContractorInvoice.Submit(Contractor(), "X", period.Start, period.End, [new("Work", 1m, -5m)], null, Now)).Code);
        Assert.Equal("too_many_lines", Assert.Throws<DomainException>(() => ContractorInvoice.Submit(Contractor(), "X", period.Start, period.End,
            Enumerable.Range(0, ContractorInvoice.MaxLines + 1).Select(i => new ContractorInvoiceLineDraft($"Line {i}", 1m, 55m)).ToList(), null, Now)).Code);
    }

    [Fact]
    public void Approve_then_pay_is_the_only_road_to_paid()
    {
        var invoice = Submitted();
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(invoice.EnsurePayable).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => invoice.MarkPaid(Now)).Code);

        invoice.Approve(Reviewer, "Emily Clarke", Now);
        invoice.EnsurePayable();
        invoice.MarkPaid(Now);
        invoice.MarkPaid(Now.AddHours(1)); // the same success delivered twice

        Assert.Equal(ContractorInvoiceStatus.Paid, invoice.Status);
        Assert.Equal(Now, invoice.PaidAt);
        Assert.Single(invoice.DomainEvents, e => e.EventType == "contractor_invoice.paid");
        Assert.Contains("already been paid", Assert.Throws<DomainException>(invoice.EnsurePayable).Message);
    }

    [Fact]
    public void A_rejection_needs_a_reason_and_is_final_for_that_invoice()
    {
        var invoice = Submitted();
        Assert.Equal("required", Assert.Throws<DomainException>(() => invoice.Reject(Reviewer, "Emily Clarke", "", Now)).Code);

        invoice.Reject(Reviewer, "Emily Clarke", "Hours exceed the agreed cap", Now);

        Assert.Equal(ContractorInvoiceStatus.Rejected, invoice.Status);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => invoice.Approve(Reviewer, "Emily Clarke", Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(invoice.EnsurePayable).Code);
    }

    [Fact]
    public void Only_a_paid_invoice_is_passed_through_and_only_once()
    {
        var invoice = Submitted();
        invoice.Approve(Reviewer, "Emily Clarke", Now);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => invoice.MarkBilled(Guid.NewGuid())).Code);

        invoice.MarkPaid(Now);
        invoice.MarkBilled(Guid.NewGuid());
        Assert.Equal("already_billed", Assert.Throws<DomainException>(() => invoice.MarkBilled(Guid.NewGuid())).Code);

        invoice.ReleaseBilling(); // the draft client invoice was deleted
        invoice.MarkBilled(Guid.NewGuid());
        Assert.NotNull(invoice.BilledOnInvoiceId);
    }
}

public sealed class PaymentTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 10, 0, 0, TimeSpan.Zero);

    private static Payment ForInvoice(out ContractorInvoice invoice)
    {
        var worker = Worker.Create(Guid.NewGuid(), WorkerType.Contractor, "Sofia", "Marin", "sofia@example.test", "ES", "Designer", new Money(4_800m, "EUR"), PayBasis.Monthly, new DateOnly(2025, 5, 12));
        worker.StartOnboarding();
        worker.Activate(new DateOnly(2025, 5, 12));
        invoice = ContractorInvoice.Submit(worker, "SM-1", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), [new("Retainer", 1m, 4_800m)], null, Now).Invoice;
        invoice.Approve(Guid.NewGuid(), "Farid Haddad", Now);
        return Payment.ForContractorInvoice(invoice, "ES", Guid.NewGuid(), Now);
    }

    [Fact]
    public void The_idempotency_key_is_derived_from_what_is_paid_so_there_can_only_ever_be_one()
    {
        var payment = ForInvoice(out var invoice);

        Assert.Equal($"contractor_invoice:{invoice.Id:N}", payment.IdempotencyKey);
        Assert.Equal(Payment.KeyFor(PaymentPurpose.ContractorInvoice, invoice.Id), payment.IdempotencyKey);
        Assert.NotEqual(Payment.KeyFor(PaymentPurpose.Payslip, invoice.Id), payment.IdempotencyKey);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(new Money(4_800m, "EUR"), payment.Amount);
        Assert.Equal("payment.requested", Assert.Single(payment.DomainEvents).EventType);
    }

    [Fact]
    public void A_payment_cannot_be_created_for_an_invoice_that_is_not_approved()
    {
        var worker = Worker.Create(Guid.NewGuid(), WorkerType.Contractor, "Sofia", "Marin", "sofia@example.test", "ES", "Designer", new Money(4_800m, "EUR"), PayBasis.Monthly, new DateOnly(2025, 5, 12));
        worker.StartOnboarding();
        worker.Activate(new DateOnly(2025, 5, 12));
        var invoice = ContractorInvoice.Submit(worker, "SM-1", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), [new("Retainer", 1m, 4_800m)], null, Now).Invoice;

        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => Payment.ForContractorInvoice(invoice, "ES", null, Now)).Code);
    }

    [Fact]
    public void A_failed_payment_can_be_retried_with_the_same_key_and_counts_its_attempts()
    {
        var payment = ForInvoice(out _);
        var key = payment.IdempotencyKey;

        payment.RecordFailure("beneficiary_account_rejected", "Rejected by the bank", Now);
        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal(1, payment.Attempts);

        payment.Retry(Guid.NewGuid(), Now.AddHours(1), raiseRequest: true);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(key, payment.IdempotencyKey);
        Assert.Null(payment.CompletedAt);

        payment.RecordSuccess("SIM-123", Now.AddHours(2));
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
        Assert.Equal(2, payment.Attempts);
        Assert.Null(payment.FailureCode);
        Assert.Equal(2, payment.DomainEvents.Count(e => e.EventType == "payment.requested"));
    }

    [Fact]
    public void A_succeeded_payment_can_never_be_retried_failed_or_succeed_twice()
    {
        var payment = ForInvoice(out _);
        payment.RecordSuccess("SIM-123", Now);

        payment.RecordSuccess("SIM-OTHER", Now.AddHours(1)); // duplicate delivery: ignored

        Assert.Equal("SIM-123", payment.ProviderReference);
        Assert.Equal(1, payment.Attempts);
        Assert.Equal("already_paid", Assert.Throws<DomainException>(() => payment.Retry(null, Now, raiseRequest: true)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => payment.RecordFailure("x", "y", Now)).Code);
    }

    [Fact]
    public void A_malformed_provider_answer_leaves_the_payment_pending_instead_of_half_updated()
    {
        // Found the hard way: the first version set Status before validating the reference, so a failed call still changed state.
        var payment = ForInvoice(out _);

        Assert.Equal("required", Assert.Throws<DomainException>(() => payment.RecordSuccess(" ", Now)).Code);
        Assert.Equal("required", Assert.Throws<DomainException>(() => payment.RecordFailure("", "no code", Now)).Code);

        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(0, payment.Attempts);
    }

    [Fact]
    public void A_pending_payment_cannot_be_retried()
    {
        var payment = ForInvoice(out _);

        Assert.Equal("payment_in_progress", Assert.Throws<DomainException>(() => payment.Retry(null, Now, raiseRequest: true)).Code);
    }

    [Fact]
    public void Only_final_payslips_with_something_to_pay_get_a_payment()
    {
        var worker = PayslipTests.Employee();
        var run = PayrollRun.Create(worker.OrganizationId, CountryCatalog.Get("DE"), new PayPeriod(2026, 10));
        var result = GrossToNetCalculator.Calculate(new GrossToNetInput(CountryCatalog.Get("DE"), 60_000m, run.Period, worker.StartDate!.Value, null, []));
        var payslip = Payslip.FromCalculation(run, worker, result).Payslip;

        Assert.Equal("payslip_not_final", Assert.Throws<DomainException>(() => Payment.ForPayslip(payslip, null, Now)).Code);

        payslip.FinalizeSnapshot(Now);
        var payment = Payment.ForPayslip(payslip, null, Now);

        Assert.Equal($"payslip:{payslip.Id:N}", payment.IdempotencyKey);
        Assert.Equal(run.Id, payment.PayrollRunId);
        Assert.Equal(new Money(3_295.82m, "EUR"), payment.Amount);
        Assert.Equal("Salary October 2026", payment.Description);
        Assert.Empty(payment.DomainEvents); // payslip payments are sent by the run's payout request, not one event each
    }
}

public sealed class ClientInvoiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 11, 16);

    private static ClientInvoice Draft(string currency = "USD") => ClientInvoice.CreateDraft(Guid.NewGuid(), currency, "Payroll — Germany, October 2026", "Acme Robotics, Inc.", "500 Howard Street", "US-88");

    private static ClientInvoice Issued(decimal total = 7_195.10m)
    {
        var invoice = Draft();
        invoice.AddLine(ClientInvoiceLineKind.PayrollFunding, "Funding", 1m, new Money(total, "USD"));
        invoice.Issue(ClientInvoice.InvoiceSeries, 42, Today, Today.AddDays(14), Now);
        return invoice;
    }

    [Fact]
    public void Lines_keep_the_source_amount_and_the_rate_that_converted_it()
    {
        var invoice = Draft();
        var quote = new FxQuote("EUR", "USD", 1.08m, new DateOnly(2026, 11, 1), FxQuote.SourceOrganization);
        var source = new Money(6_107.50m, "EUR");

        var funding = invoice.AddLine(ClientInvoiceLineKind.PayrollFunding, "Payroll funding", 1m, quote.Convert(source), source, quote);
        var fee = invoice.AddLine(ClientInvoiceLineKind.ManagementFee, "Management fee", 3m, new Money(599m, "USD"));

        Assert.Equal(new Money(6_596.10m, "USD"), funding.Amount); // 6,107.50 × 1.08
        Assert.Equal(source, funding.SourceAmount);
        Assert.Equal(1.08m, funding.FxRate);
        Assert.Equal(new DateOnly(2026, 11, 1), funding.FxEffectiveFrom);
        Assert.Equal(new Money(1_797m, "USD"), fee.Amount);
        Assert.Equal(1m, fee.FxRate);
        Assert.Equal(new Money(8_393.10m, "USD"), invoice.Total);
        Assert.Equal(new[] { 1, 2 }, new[] { funding.Sequence, fee.Sequence });
    }

    [Fact]
    public void Issuing_assigns_the_number_and_freezes_the_document()
    {
        var invoice = Issued();

        Assert.Equal("INV-0042", invoice.Number);
        Assert.Equal(ClientInvoiceStatus.Issued, invoice.Status);
        Assert.Equal(new Money(7_195.10m, "USD"), invoice.Outstanding);
        Assert.Equal("invoice_issued", Assert.Throws<DomainException>(() => invoice.AddLine(ClientInvoiceLineKind.ManagementFee, "Late fee", 1m, new Money(10m, "USD"))).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => invoice.Issue(ClientInvoice.InvoiceSeries, 43, Today, Today, Now)).Code);
        Assert.Equal("invoice_issued", Assert.Throws<DomainException>(invoice.EnsureDeletable).Code);
        Assert.Equal("client_invoice.issued", Assert.Single(invoice.DomainEvents).EventType);
    }

    [Fact]
    public void An_empty_draft_or_a_wrong_currency_line_is_refused()
    {
        var invoice = Draft();

        Assert.Equal("empty_invoice", Assert.Throws<DomainException>(() => invoice.Issue(ClientInvoice.InvoiceSeries, 1, Today, Today, Now)).Code);
        Assert.Equal("currency_mismatch", Assert.Throws<DomainException>(() => invoice.AddLine(ClientInvoiceLineKind.ManagementFee, "Fee", 1m, new Money(599m, "EUR"))).Code);
        Assert.True(invoice.Outstanding.IsZero); // a draft is not owed
        invoice.EnsureDeletable();
    }

    [Fact]
    public void Numbers_are_padded_to_four_digits_and_keep_growing()
    {
        Assert.Equal("INV-0001", ClientInvoice.FormatNumber("INV", 1));
        Assert.Equal("CN-0012", ClientInvoice.FormatNumber("CN", 12));
        Assert.Equal("INV-12345", ClientInvoice.FormatNumber("INV", 12_345));
    }

    [Fact]
    public void Partial_payments_reduce_the_balance_and_the_last_one_settles_the_invoice()
    {
        var invoice = Issued();

        invoice.RecordPayment(new Money(5_000m, "USD"), Today, "WIRE-1", null, Now);
        Assert.Equal(ClientInvoiceStatus.Issued, invoice.Status);
        Assert.Equal(new Money(2_195.10m, "USD"), invoice.Outstanding);

        invoice.RecordPayment(new Money(2_195.10m, "USD"), Today, "WIRE-2", null, Now);
        Assert.Equal(ClientInvoiceStatus.Paid, invoice.Status);
        Assert.True(invoice.Outstanding.IsZero);
        Assert.Single(invoice.DomainEvents, e => e.EventType == "client_invoice.paid");
        Assert.Contains("already paid", Assert.Throws<DomainException>(() => invoice.RecordPayment(new Money(1m, "USD"), Today, "WIRE-3", null, Now)).Message);
    }

    [Fact]
    public void Overpayments_wrong_currencies_and_sub_cent_amounts_are_refused()
    {
        var invoice = Issued();

        Assert.Equal("overpayment", Assert.Throws<DomainException>(() => invoice.RecordPayment(new Money(7_195.11m, "USD"), Today, "W", null, Now)).Code);
        Assert.Equal("currency_mismatch", Assert.Throws<DomainException>(() => invoice.RecordPayment(new Money(100m, "EUR"), Today, "W", null, Now)).Code);
        Assert.Equal("invalid_amount", Assert.Throws<DomainException>(() => invoice.RecordPayment(new Money(0m, "USD"), Today, "W", null, Now)).Code);
        Assert.Equal("invalid_amount", Assert.Throws<DomainException>(() => invoice.RecordPayment(new Money(10.001m, "USD"), Today, "W", null, Now)).Code);
        Assert.Equal("required", Assert.Throws<DomainException>(() => invoice.RecordPayment(new Money(10m, "USD"), Today, " ", null, Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => Draft().RecordPayment(new Money(10m, "USD"), Today, "W", null, Now)).Code);
    }

    [Fact]
    public void Overdue_is_derived_from_the_due_date_not_stored()
    {
        var invoice = Issued();

        Assert.False(invoice.IsOverdue(Today.AddDays(14))); // due today is not overdue
        Assert.True(invoice.IsOverdue(Today.AddDays(15)));

        invoice.RecordPayment(invoice.Outstanding, Today, "WIRE-1", null, Now);
        Assert.False(invoice.IsOverdue(Today.AddDays(60)));
    }

    [Fact]
    public void A_partial_credit_note_reduces_the_balance_and_a_payment_of_the_rest_settles_it()
    {
        var invoice = Issued(1_000m);
        var (note, line) = invoice.DraftCreditNote(new Money(250m, "USD"), "One employee was billed twice");
        note.Issue(ClientInvoice.CreditNoteSeries, 1, Today, Today, Now);
        invoice.ApplyCredit(new Money(250m, "USD"), Now);

        Assert.Equal(ClientInvoiceKind.CreditNote, note.Kind);
        Assert.Equal("CN-0001", note.Number);
        Assert.Equal(invoice.Id, note.CreditedInvoiceId);
        Assert.Equal(new Money(250m, "USD"), line.Amount);
        Assert.True(note.Outstanding.IsZero); // nobody owes a credit note
        Assert.False(note.IsOverdue(Today.AddYears(1)));
        Assert.Equal(ClientInvoiceStatus.Issued, invoice.Status);
        Assert.Equal(new Money(750m, "USD"), invoice.Outstanding);

        invoice.RecordPayment(new Money(750m, "USD"), Today, "WIRE-1", null, Now);
        Assert.Equal(ClientInvoiceStatus.Paid, invoice.Status);
    }

    [Fact]
    public void Crediting_everything_on_an_unpaid_invoice_voids_it()
    {
        var invoice = Issued(1_000m);

        invoice.ApplyCredit(new Money(1_000m, "USD"), Now);

        Assert.Equal(ClientInvoiceStatus.Void, invoice.Status);
        Assert.True(invoice.Outstanding.IsZero);
        Assert.Single(invoice.DomainEvents, e => e.EventType == "client_invoice.voided");
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => invoice.RecordPayment(new Money(1m, "USD"), Today, "W", null, Now)).Code);
    }

    [Fact]
    public void A_credit_cannot_exceed_the_balance_and_paid_invoices_cannot_be_credited()
    {
        var invoice = Issued(1_000m);
        invoice.RecordPayment(new Money(400m, "USD"), Today, "WIRE-1", null, Now);

        Assert.Equal("over_credit", Assert.Throws<DomainException>(() => invoice.ApplyCredit(new Money(600.01m, "USD"), Now)).Code);

        invoice.ApplyCredit(new Money(600m, "USD"), Now); // paid 400 + credited 600 = settled, not void
        Assert.Equal(ClientInvoiceStatus.Paid, invoice.Status);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => invoice.ApplyCredit(new Money(1m, "USD"), Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => invoice.DraftCreditNote(new Money(1m, "USD"), "x")).Code);
    }
}

public sealed class FxTests
{
    [Fact]
    public void A_quote_converts_and_rounds_in_the_target_currency()
    {
        var toUsd = new FxQuote("JPY", "USD", 0.00661m, new DateOnly(2026, 10, 1), FxQuote.SourceOrganization);
        var toJpy = new FxQuote("USD", "JPY", 151.5151m, new DateOnly(2026, 10, 1), FxQuote.SourceOrganization);

        Assert.Equal(new Money(5_790.46m, "USD"), toUsd.Convert(new Money(876_015m, "JPY"))); // 5,790.45915 → 5,790.46
        Assert.Equal(new Money(90_758m, "JPY"), toJpy.Convert(new Money(599m, "USD"))); // 90,757.5449 → 90,758: no fraction of a yen
        Assert.Equal("currency_mismatch", Assert.Throws<DomainException>(() => toUsd.Convert(new Money(1m, "EUR"))).Code);
    }

    [Fact]
    public void The_identity_quote_changes_nothing()
    {
        var quote = FxQuote.Identity("USD", new DateOnly(2026, 11, 16));

        Assert.Equal(1m, quote.Rate);
        Assert.Equal(new Money(599m, "USD"), quote.Convert(new Money(599m, "USD")));
    }

    [Fact]
    public void Reference_rates_cross_through_usd_with_eight_decimals()
    {
        Assert.Equal(1.08m, ReferenceFxRates.Find("EUR", "USD"));
        Assert.Equal(1m, ReferenceFxRates.Find("EUR", "EUR"));
        Assert.Equal(0.92592593m, ReferenceFxRates.Find("USD", "EUR")); // 1 / 1.08
        Assert.Equal(0.85039370m, ReferenceFxRates.Find("EUR", "GBP")); // 1.08 / 1.27
        Assert.Null(ReferenceFxRates.Find("EUR", "XXX"));
        Assert.All(Currencies.All, currency => Assert.NotNull(ReferenceFxRates.Find(currency, "USD"))); // no supported currency is left without a fallback
    }

    [Fact]
    public void Rates_must_be_positive_precise_enough_and_between_two_currencies()
    {
        var organization = Guid.NewGuid();
        var date = new DateOnly(2026, 11, 1);

        Assert.Equal("same_currency", Assert.Throws<DomainException>(() => FxRate.Create(organization, "EUR", "eur", 1m, date, null, null)).Code);
        Assert.Equal("invalid_fx_rate", Assert.Throws<DomainException>(() => FxRate.Create(organization, "EUR", "USD", 0m, date, null, null)).Code);
        Assert.Equal("invalid_fx_rate", Assert.Throws<DomainException>(() => FxRate.Create(organization, "EUR", "USD", 1.123456789m, date, null, null)).Code);
        Assert.Equal("unknown_currency", Assert.Throws<DomainException>(() => FxRate.Create(organization, "EUR", "XXX", 1m, date, null, null)).Code);

        var rate = FxRate.Create(organization, "jpy", "usd", 0.00661m, date, "  ", null);
        Assert.Equal(("JPY", "USD", 0.00661m), (rate.BaseCurrency, rate.QuoteCurrency, rate.Rate));
        Assert.Null(rate.Note);
    }

    [Fact]
    public void Only_a_rate_that_has_not_started_can_be_removed()
    {
        var rate = FxRate.Create(Guid.NewGuid(), "EUR", "USD", 1.08m, new DateOnly(2026, 12, 1), null, null);

        rate.EnsureRemovable(new DateOnly(2026, 11, 30));
        Assert.Equal("rate_in_effect", Assert.Throws<DomainException>(() => rate.EnsureRemovable(new DateOnly(2026, 12, 1))).Code);
    }
}

public sealed class CsvAndParsingTests
{
    [Theory]
    [InlineData("=HYPERLINK(\"http://evil.example\")", "\"'=HYPERLINK(\"\"http://evil.example\"\")\"")]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+SUM(A1:A9)", "'+SUM(A1:A9)")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@cmd", "'@cmd")]
    [InlineData("\tTabbed", "'\tTabbed")]
    public void Text_cells_that_look_like_formulas_are_neutralised(string input, string expected) =>
        Assert.Equal(expected, Csv.Text(input));

    [Theory]
    [InlineData("Engineering", "Engineering")]
    [InlineData("Research, Development", "\"Research, Development\"")]
    [InlineData("The \"A\" team", "\"The \"\"A\"\" team\"")]
    [InlineData("Line\nbreak", "\"Line\nbreak\"")]
    [InlineData(" padded ", "\" padded \"")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Ordinary_text_is_quoted_only_when_it_has_to_be(string? input, string expected) =>
        Assert.Equal(expected, Csv.Text(input));

    [Fact]
    public void Numbers_and_amounts_are_culture_invariant_and_never_treated_as_text()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE"); // would print 1.234,50
            Assert.Equal("1234.5", Csv.Number(1_234.5000m));
            Assert.Equal("-12.25", Csv.Number(-12.25m)); // a negative NUMBER is not prefixed: it is not user text
            Assert.Equal("1.0712", Csv.Number(1.07120000m));
            Assert.Equal("1234.50", Csv.Amount(new Money(1_234.5m, "USD")));
            Assert.Equal("876015", Csv.Amount(new Money(876_015m, "JPY")));
            Assert.Equal("12", Csv.Number(12));
            Assert.Equal("a,b\r\n", Csv.Line("a", "b"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("1234.50", 1234.50)]
    [InlineData(" 1,234.5 ", 1234.5)]
    [InlineData("0.00661", 0.00661)]
    public void Amounts_typed_by_people_are_parsed_invariantly(string text, double expected) =>
        Assert.Equal((decimal)expected, PayParsing.Amount(text));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("12 EUR")]
    [InlineData(null)]
    public void Text_that_is_not_a_number_parses_to_nothing(string? text) =>
        Assert.Null(PayParsing.Amount(text));

    [Fact]
    public void Amounts_must_fit_the_currency_minor_unit()
    {
        Assert.True(PayParsing.FitsCurrency(10.25m, "EUR"));
        Assert.False(PayParsing.FitsCurrency(10.255m, "EUR"));
        Assert.True(PayParsing.FitsCurrency(1_000m, "JPY"));
        Assert.False(PayParsing.FitsCurrency(1_000.5m, "JPY"));
        Assert.True(PayParsing.FitsCurrency(1.125m, "KWD"));
        Assert.False(PayParsing.FitsCurrency(1m, "XXX"));
    }
}
