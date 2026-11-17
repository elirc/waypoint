using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Common;
using Waypoint.Application.Pay;
using Waypoint.Domain.Common;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;
using Waypoint.Infrastructure.Seeding;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.Pay;

[Collection("app")]
public sealed class InvoiceNumberTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task Invoices_issued_at_the_same_moment_get_consecutive_numbers_without_gaps_or_duplicates()
    {
        var org = await _host.CreateOrgAsync();
        var countries = new (string Code, decimal Salary)[] { ("DE", 60_000m), ("FR", 72_000m), ("GB", 98_000m), ("JP", 9_200_000m), ("IN", 2_400_000m), ("NG", 21_600_000m) };
        foreach (var (code, salary) in countries)
        {
            await _host.AddWorkerAsync(org, country: code, amount: salary);
        }

        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var runs = new List<Guid>();
        foreach (var (code, _) in countries)
        {
            runs.Add(await finance.PendingRunAsync(code));
        }

        // Six approvals — six invoices — issued concurrently.
        var responses = await Task.WhenAll(runs.Select(runId => admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve")));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var numbers = await _host.QueryAsync(org, db => db.Set<ClientInvoice>().OrderBy(i => i.Sequence).Select(i => i.Number!).ToListAsync());
        Assert.Equal(new[] { "INV-0001", "INV-0002", "INV-0003", "INV-0004", "INV-0005", "INV-0006" }, numbers);

        // And the sequence simply continues afterwards.
        await _host.AddWorkerAsync(org, country: "ES", amount: 42_000m);
        var next = await PayApi.ApprovedRunAsync(finance, admin, "ES");
        Assert.Equal("INV-0007", next.InvoiceNumber);
    }

    [Fact]
    public async Task A_number_is_only_used_if_the_transaction_commits_and_each_organization_and_series_counts_separately()
    {
        var org = await _host.CreateOrgAsync();
        var other = await _host.CreateOrgAsync();

        await _host.InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var allocator = sp.GetRequiredService<IInvoiceNumberAllocator>();

            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                Assert.Equal(1, await allocator.NextAsync("INV", CancellationToken.None));
                Assert.Equal(2, await allocator.NextAsync("INV", CancellationToken.None));
                await transaction.RollbackAsync(); // the invoice was never saved …
            }

            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                Assert.Equal(1, await allocator.NextAsync("INV", CancellationToken.None)); // … so its number is handed out again: no gap
                Assert.Equal(1, await allocator.NextAsync("CN", CancellationToken.None)); // credit notes have their own series
                await transaction.CommitAsync();
            }

            // Outside a transaction a number could be burned by a later failure, so the allocator refuses.
            await Assert.ThrowsAsync<InvalidOperationException>(() => allocator.NextAsync("INV", CancellationToken.None));
        });

        await _host.InOrgAsync(other.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            Assert.Equal(1, await sp.GetRequiredService<IInvoiceNumberAllocator>().NextAsync("INV", CancellationToken.None)); // per organization
            await transaction.CommitAsync();
        });
    }
}

[Collection("app")]
public sealed class FxAndBillingTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task The_rate_is_captured_on_the_document_and_later_rates_never_change_it()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var admin = await _host.ClientForAsync(org.Admin);
        await PayApi.Ok(ops.PostJsonAsync("/api/v1/fx-rates", new { baseCurrency = "EUR", quoteCurrency = "USD", rate = 1.10m, effectiveFrom = "2026-11-01", note = "November" }));
        await PayApi.Ok(ops.PostJsonAsync("/api/v1/fx-rates", new { baseCurrency = "EUR", quoteCurrency = "USD", rate = 1.30m, effectiveFrom = "2026-12-01", note = "Not in effect yet" }));

        var october = await PayApi.ApprovedRunAsync(finance, admin, "DE", 2026, 10);
        var before = await finance.GetInvoiceAsync(october.ClientInvoiceId);
        var funding = before.Lines.Single(l => l.Kind == ClientInvoiceLineKind.PayrollFunding);
        Assert.Equal(1.10m, funding.FxRate); // the organization's rate in effect today, not the reference 1.08 and not December's 1.30
        Assert.Equal(FxQuote.SourceOrganization, funding.FxSource);
        Assert.Equal(new DateOnly(2026, 11, 1), funding.FxEffectiveFrom);
        Assert.Equal(new Money(6_107.50m, "EUR"), funding.SourceAmount);
        Assert.Equal(6_718.25m, funding.Amount.Amount); // 6,107.50 × 1.10

        // Finance enters a new rate effective today. New documents use it …
        await PayApi.Ok(ops.PostJsonAsync("/api/v1/fx-rates", new { baseCurrency = "EUR", quoteCurrency = "USD", rate = 1.20m, effectiveFrom = "2026-11-16" }));
        var september = await PayApi.ApprovedRunAsync(finance, admin, "DE", 2026, 9);
        Assert.Equal(1.20m, (await finance.GetInvoiceAsync(september.ClientInvoiceId)).Lines.Single(l => l.Kind == ClientInvoiceLineKind.PayrollFunding).FxRate);

        // … and the existing invoice, the run and the cost report keep the rate they were created with.
        var after = await finance.GetInvoiceAsync(october.ClientInvoiceId);
        Assert.Equal(before.Lines, after.Lines);
        Assert.Equal(before.Total, after.Total);
        Assert.Equal(1.10m, (await finance.GetRunAsync(october.RunId)).Invoice!.FxRate);
        var report = await (await finance.GetAsync("/api/v1/payroll-reports/cost?year=2026")).ReadJsonAsync<PayrollCostReportDto>();
        Assert.Equal(6_718.25m, report.Rows.Single(r => r.Month == 10).TotalCost.Amount);
        Assert.Equal(7_329.00m, report.Rows.Single(r => r.Month == 9).TotalCost.Amount); // 6,107.50 × 1.20
    }

    [Fact]
    public async Task Fx_rates_are_append_only_validated_and_restricted_to_billing_managers()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var hr = await _host.ClientForAsync(org.Hr);
        object Rate(string from, string to, decimal rate, string date) => new { baseCurrency = from, quoteCurrency = to, rate, effectiveFrom = date };

        // Before anything is entered, conversions fall back to the reference table.
        var initial = await (await finance.GetAsync("/api/v1/fx-rates")).ReadJsonAsync<FxRatesDto>();
        Assert.Equal((1.08m, FxQuote.SourceReference), (initial.InUse.Single(q => q.BaseCurrency == "EUR").Rate, initial.InUse.Single(q => q.BaseCurrency == "EUR").Source));
        Assert.Empty(initial.History.Items);

        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostJsonAsync("/api/v1/fx-rates", Rate("EUR", "USD", 1.1m, "2026-11-10"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await _host.ClientForAsync(org.Manager)).GetAsync("/api/v1/fx-rates")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await hr.GetAsync("/api/v1/fx-rates")).StatusCode); // payroll.read may look
        // The client's own finance team may read rates but not set them: they are the rates the client is billed at (review F2).
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostJsonAsync("/api/v1/fx-rates", Rate("EUR", "USD", 0.5m, "2026-11-10"))).StatusCode);

        await PayApi.Ok(ops.PostJsonAsync("/api/v1/fx-rates", Rate("eur", "usd", 1.1m, "2026-11-10")));
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync("/api/v1/fx-rates", Rate("EUR", "USD", 1.2m, "2026-11-10"))).StatusCode); // same pair and date: add a later one instead
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync("/api/v1/fx-rates", Rate("EUR", "EUR", 1m, "2026-11-10"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync("/api/v1/fx-rates", Rate("EUR", "USD", 0m, "2026-11-11"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync("/api/v1/fx-rates", Rate("EUR", "USD", 1.123456789m, "2026-11-11"))).StatusCode); // nine decimals
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync("/api/v1/fx-rates", Rate("EUR", "XXX", 1m, "2026-11-11"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync("/api/v1/fx-rates", Rate("EUR", "USD", 1.1m, "2026-09-01"))).StatusCode); // back-dated too far
        var future = await (await PayApi.Ok(ops.PostJsonAsync("/api/v1/fx-rates", Rate("JPY", "USD", 0.00661m, "2026-12-01")))).ReadJsonAsync<PayApi.IdResponse>();

        var rates = await (await finance.GetAsync("/api/v1/fx-rates")).ReadJsonAsync<FxRatesDto>();
        var inEffect = rates.History.Items.Single(r => r.BaseCurrency == "EUR");
        Assert.True(inEffect is { InEffect: true, Removable: false, Rate: 1.1m });
        Assert.True(rates.History.Items.Single(r => r.BaseCurrency == "JPY") is { InEffect: false, Removable: true });
        Assert.Equal(FxQuote.SourceOrganization, rates.InUse.Single(q => q.BaseCurrency == "EUR").Source);

        Assert.Equal("rate_in_effect", await (await ops.DeleteAsync($"/api/v1/fx-rates/{inEffect.Id}")).ProblemCodeAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.DeleteAsync($"/api/v1/fx-rates/{future.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ops.DeleteAsync($"/api/v1/fx-rates/{future.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ops.DeleteAsync($"/api/v1/fx-rates/{future.Id}")).StatusCode);
        var intruder = await _host.ClientForAsync((await _host.CreateOrgAsync()).Operator); // an operator, but seated in another organization
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.DeleteAsync($"/api/v1/fx-rates/{inEffect.Id}")).StatusCode);
    }

    [Fact]
    public async Task An_organization_billed_in_yen_gets_whole_yen_invoices()
    {
        var org = await _host.CreateOrgAsync("JPY");
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX

        var approval = await PayApi.ApprovedRunAsync(finance, await _host.ClientForAsync(org.Admin));

        var invoice = await finance.GetInvoiceAsync(approval.ClientInvoiceId);
        // EUR→JPY through USD: 1.08 / 0.0066 = 163.63636364; 6,107.50 × 163.63636364 = 999,409.09 → 999,409
        // USD→JPY: 1 / 0.0066 = 151.51515152; 599 × 151.51515152 = 90,757.58 → 90,758
        Assert.Equal("JPY", invoice.Currency);
        Assert.Equal(999_409m, invoice.Lines.Single(l => l.Kind == ClientInvoiceLineKind.PayrollFunding).Amount.Amount);
        Assert.Equal(90_758m, invoice.Lines.Single(l => l.Kind == ClientInvoiceLineKind.ManagementFee).Amount.Amount);
        Assert.Equal(1_090_167m, invoice.Total.Amount);
        Assert.DoesNotContain(".", (await finance.GetPageAsync($"/billing/invoices/{invoice.Id}")).QuerySelector("tfoot")!.TextContent);
        // A yen payment with decimals is not a yen amount.
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync($"/api/v1/invoices/{invoice.Id}/payments", new { amount = 1000.5m, receivedOn = "2026-11-16", reference = "X" })).StatusCode);
    }

    [Fact]
    public async Task Paid_contractor_invoices_are_passed_through_once_with_one_fee_per_contractor_and_month()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var contractor = await _host.AddWorkerAsync(org, WorkerType.Contractor, "ES", 4_800m, "EUR", PayBasis.Monthly);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var admin = await _host.ClientForAsync(org.Admin);
        var contractorClient = await _host.ClientForAsync(contractor.Login!);

        async Task<Guid> PaidInvoiceAsync(string number, decimal amount)
        {
            var id = await contractorClient.SubmitContractorInvoiceAsync(number, 1m, amount);
            await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{id}/approve"));
            await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{id}/pay"));
            await _host.DispatchOutboxAsync();
            return id;
        }

        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostAsync("/api/v1/invoices/contractor-billing")).StatusCode); // nothing to bill yet
        var first = await PaidInvoiceAsync("C-1", 4_800m);
        var approved = await contractorClient.SubmitContractorInvoiceAsync("C-0", 1m, 100m); // submitted only: never billed

        // The November payroll invoice picks up what was paid in November.
        var approval = await PayApi.ApprovedRunAsync(finance, admin, "DE", 2026, 11);
        var payrollInvoice = await finance.GetInvoiceAsync(approval.ClientInvoiceId);
        var passThrough = payrollInvoice.Lines.Single(l => l.Kind == ClientInvoiceLineKind.ContractorPassThrough);
        Assert.Equal((new Money(4_800m, "EUR"), 1.08m, 5_184.00m), (passThrough.SourceAmount, passThrough.FxRate, passThrough.Amount.Amount));
        Assert.Equal(49.00m, payrollInvoice.Lines.Single(l => l.Kind == ClientInvoiceLineKind.ContractorFee).Amount.Amount);
        Assert.True((await finance.GetContractorInvoiceAsync(first)).BilledToClient);
        Assert.False((await finance.GetContractorInvoiceAsync(approved)).BilledToClient);

        // A second payment to the same contractor in the same month: billed on a manual draft, without a second fee.
        var second = await PaidInvoiceAsync("C-2", 600m);
        var overview = await (await finance.GetAsync("/api/v1/invoices")).ReadJsonAsync<BillingOverviewDto>();
        Assert.Equal(1, overview.UnbilledContractorInvoices);
        var draftId = (await (await PayApi.Ok(ops.PostAsync("/api/v1/invoices/contractor-billing"))).ReadJsonAsync<PayApi.IdResponse>()).Id;
        var draft = await finance.GetInvoiceAsync(draftId);
        Assert.Equal((ClientInvoiceDisplayStatus.Draft, (string?)null), (draft.Status, draft.Number));
        Assert.Equal(ClientInvoiceLineKind.ContractorPassThrough, Assert.Single(draft.Lines).Kind);
        Assert.Equal(648.00m, draft.Total.Amount); // 600 × 1.08, no fee
        Assert.True(draft.Outstanding.IsZero); // a draft is not owed
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostAsync("/api/v1/invoices/contractor-billing")).StatusCode); // already on the draft

        // Deleting the draft puts the payment back in the queue; a new draft can be issued and gets the next number.
        Assert.Equal(HttpStatusCode.NoContent, (await ops.DeleteAsync($"/api/v1/invoices/{draftId}")).StatusCode);
        Assert.False((await finance.GetContractorInvoiceAsync(second)).BilledToClient);
        Assert.Equal(HttpStatusCode.NotFound, (await finance.GetAsync($"/api/v1/invoices/{draftId}")).StatusCode);
        var newDraft = (await (await PayApi.Ok(ops.PostAsync("/api/v1/invoices/contractor-billing"))).ReadJsonAsync<PayApi.IdResponse>()).Id;
        await PayApi.Ok(ops.PostAsync($"/api/v1/invoices/{newDraft}/issue"));
        var issued = await finance.GetInvoiceAsync(newDraft);
        Assert.Equal(("INV-0002", ClientInvoiceDisplayStatus.Issued, new DateOnly(2026, 11, 30)), (issued.Number, issued.Status, issued.DueDate!.Value));
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostAsync($"/api/v1/invoices/{newDraft}/issue")).StatusCode);
        Assert.Equal("invoice_issued", await (await ops.DeleteAsync($"/api/v1/invoices/{newDraft}")).ProblemCodeAsync()); // issued documents are never deleted, not even by Waypoint
        Assert.Equal("forbidden", await (await finance.DeleteAsync($"/api/v1/invoices/{newDraft}")).ProblemCodeAsync()); // and the client cannot touch Waypoint's invoices at all
    }

    [Fact]
    public async Task Client_payments_are_recorded_once_per_bank_reference_and_settle_the_invoice()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var approval = await PayApi.ApprovedRunAsync(finance, await _host.ClientForAsync(org.Admin));
        var url = $"/api/v1/invoices/{approval.ClientInvoiceId}/payments";
        object Payment(decimal amount, string reference, string date = "2026-11-16") => new { amount, receivedOn = date, reference };

        Assert.Equal(HttpStatusCode.Forbidden, (await (await _host.ClientForAsync(org.Hr)).PostJsonAsync(url, Payment(1m, "HR"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync(url, Payment(7_195.11m, "TOO-MUCH"))).StatusCode); // total is 7,195.10
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync(url, Payment(100m, "FUTURE", "2026-11-17"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync(url, Payment(100m, "TOO-EARLY", "2026-11-01"))).StatusCode); // before the invoice existed
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync(url, Payment(100.001m, "SUBCENT"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync(url, new { amount = 100m, receivedOn = "2026-11-16", reference = "" })).StatusCode);

        await PayApi.Ok(ops.PostJsonAsync(url, Payment(5_000m, "WIRE-1")));
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostJsonAsync(url, Payment(5_000m, "WIRE-1"))).StatusCode); // the same transfer typed in twice
        // … or posted twice at the same moment: the unique index lets one through.
        var burst = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ops.PostJsonAsync(url, Payment(1_000m, "WIRE-2"))));
        Assert.Single(burst, r => r.StatusCode == HttpStatusCode.NoContent);
        Assert.All(burst.Where(r => r.StatusCode != HttpStatusCode.NoContent), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));

        var partial = await finance.GetInvoiceAsync(approval.ClientInvoiceId);
        Assert.Equal((ClientInvoiceDisplayStatus.Issued, 6_000.00m, 1_195.10m), (partial.Status, partial.AmountPaid.Amount, partial.Outstanding.Amount));

        await PayApi.Ok(ops.PostJsonAsync(url, Payment(1_195.10m, "WIRE-3")));
        var paid = await finance.GetInvoiceAsync(approval.ClientInvoiceId);
        Assert.Equal((ClientInvoiceDisplayStatus.Paid, 3), (paid.Status, paid.Payments.Count));
        Assert.Equal("invalid_transition", await (await ops.PostJsonAsync(url, Payment(1m, "WIRE-4"))).ProblemCodeAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostJsonAsync($"/api/v1/invoices/{approval.ClientInvoiceId}/credit-notes", new { reason = "Too late" })).StatusCode); // a settled invoice is not credited
    }

    [Fact]
    public async Task Issued_invoices_are_corrected_with_numbered_credit_notes_and_a_full_credit_voids_them()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var contractor = await _host.AddWorkerAsync(org, WorkerType.Contractor, "ES", 4_800m, "EUR", PayBasis.Monthly);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var contractorInvoice = await (await _host.ClientForAsync(contractor.Login!)).SubmitContractorInvoiceAsync("C-1", 1m, 4_800m);
        await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{contractorInvoice}/approve"));
        await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{contractorInvoice}/pay"));
        await _host.DispatchOutboxAsync();
        var approval = await PayApi.ApprovedRunAsync(finance, await _host.ClientForAsync(org.Admin), "DE", 2026, 11);
        var url = $"/api/v1/invoices/{approval.ClientInvoiceId}/credit-notes";
        var total = (await finance.GetInvoiceAsync(approval.ClientInvoiceId)).Total.Amount;

        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync(url, new { amount = 100m, reason = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostJsonAsync(url, new { amount = total + 0.01m, reason = "Too much" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await _host.ClientForAsync(org.Hr)).PostJsonAsync(url, new { amount = 1m, reason = "x" })).StatusCode);

        // Partial credit: the invoice stays open for the rest.
        var partialId = (await (await PayApi.Ok(ops.PostJsonAsync(url, new { amount = 599m, reason = "Management fee waived this month" }))).ReadJsonAsync<PayApi.IdResponse>()).Id;
        var note = await finance.GetInvoiceAsync(partialId);
        Assert.Equal((ClientInvoiceKind.CreditNote, "CN-0001", 599.00m), (note.Kind, note.Number, note.Total.Amount));
        Assert.Equal(approval.InvoiceNumber, note.CreditedInvoice!.Number);
        var credited = await finance.GetInvoiceAsync(approval.ClientInvoiceId);
        Assert.Equal((ClientInvoiceDisplayStatus.Issued, total - 599m), (credited.Status, credited.Outstanding.Amount));
        Assert.Equal("CN-0001", Assert.Single(credited.CreditNotes).Number);
        Assert.Equal(new[] { approval.InvoiceNumber }, await _host.QueryAsync(org, db => db.Set<ClientInvoice>().Where(i => i.Kind == ClientInvoiceKind.Invoice).Select(i => i.Number!).ToListAsync())); // the invoice itself was not edited or renumbered

        // Crediting everything that is left (amount omitted) voids the invoice and frees the contractor payment to be billed again.
        Assert.True((await finance.GetContractorInvoiceAsync(contractorInvoice)).BilledToClient);
        await PayApi.Ok(ops.PostJsonAsync(url, new { reason = "Issued to the wrong legal entity" }));
        var voided = await finance.GetInvoiceAsync(approval.ClientInvoiceId);
        Assert.Equal((ClientInvoiceDisplayStatus.Void, 0m, 2), (voided.Status, voided.Outstanding.Amount, voided.CreditNotes.Count));
        Assert.Equal("CN-0002", voided.CreditNotes[1].Number);
        Assert.False((await finance.GetContractorInvoiceAsync(contractorInvoice)).BilledToClient);
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostJsonAsync(url, new { reason = "Again" })).StatusCode);
        // The run it funded can no longer be paid out through the normal path.
        Assert.Contains("voided", await (await finance.PostAsync($"/api/v1/payroll-runs/{approval.RunId}/pay")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_unpaid_invoice_becomes_overdue_when_its_due_date_passes()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var approval = await PayApi.ApprovedRunAsync(finance, await _host.ClientForAsync(org.Admin));

        // Sign in again after moving the clock: two weeks later the earlier session cookie has expired.
        async Task<(ClientInvoiceDisplayStatus Status, BillingOverviewDto Overdue)> ReadAsync()
        {
            finance = await _host.ClientForAsync(org.Finance);
            return ((await finance.GetInvoiceAsync(approval.ClientInvoiceId)).Status,
                await (await finance.GetAsync("/api/v1/invoices?status=overdue")).ReadJsonAsync<BillingOverviewDto>());
        }

        _host.Clock.Now = PayHost.DefaultNow.AddDays(14); // the due date itself
        var onDueDate = await ReadAsync();
        Assert.Equal(ClientInvoiceDisplayStatus.Issued, onDueDate.Status);
        Assert.Empty(onDueDate.Overdue.Invoices.Items);

        _host.Clock.Now = PayHost.DefaultNow.AddDays(15);
        var dayAfter = await ReadAsync();
        Assert.Equal(ClientInvoiceDisplayStatus.Overdue, dayAfter.Status);
        Assert.Equal(approval.ClientInvoiceId, Assert.Single(dayAfter.Overdue.Invoices.Items).Id);
        Assert.Equal((7_195.10m, 1), (dayAfter.Overdue.Overdue.Amount, dayAfter.Overdue.OverdueCount));

        // Overdue is not a dead end: paying it settles it.
        await PayApi.Ok((await _host.ClientForAsync(org.Operator)).PostJsonAsync($"/api/v1/invoices/{approval.ClientInvoiceId}/payments", new { amount = 7_195.10m, receivedOn = "2026-12-01", reference = "LATE-1" }));
        Assert.Equal(ClientInvoiceDisplayStatus.Paid, (await ReadAsync()).Status);
    }

    [Fact]
    public async Task Billing_pages_work_end_to_end()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var contractor = await _host.AddWorkerAsync(org, WorkerType.Contractor, "ES", 4_800m, "EUR", PayBasis.Monthly);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX
        var contractorInvoice = await (await _host.ClientForAsync(contractor.Login!)).SubmitContractorInvoiceAsync("C-1", 1m, 4_800m);
        await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{contractorInvoice}/approve"));
        await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{contractorInvoice}/pay"));
        await _host.DispatchOutboxAsync();

        // Empty state, then draft → issue through the pages.
        var empty = await ops.GetPageAsync("/billing");
        Assert.Contains("No invoices yet", empty.Text());
        Assert.Contains("1 paid contractor invoice(s) have not been passed through yet", empty.Text());
        var draftUrl = await ops.PostFormExpectingRedirectAsync("/billing", "draft-contractor-billing", []);
        var draft = await ops.GetPageAsync(draftUrl);
        Assert.Contains("Draft invoice", draft.Text());
        Assert.Contains("4,800.00 EUR at 1.08 (reference rate", draft.Text());
        Assert.Null(draft.QuerySelector("input[name='_handler'][value='record-payment']")); // a draft cannot be paid
        await ops.PostFormExpectingRedirectAsync(draftUrl, "issue", []);
        var issued = await ops.GetPageAsync(draftUrl);
        Assert.Contains("Issued as INV-0001.", issued.Text());
        Assert.Contains("Invoice INV-0001", issued.QuerySelector("h1")!.TextContent);

        // Record a payment: validation errors re-render; a valid partial payment redirects.
        var invalid = await ops.PostFormAsync(draftUrl, "record-payment", new() { ["Payment.Amount"] = "abc", ["Payment.ReceivedOn"] = "2026-11-16", ["Payment.Reference"] = "" });
        Assert.Equal(2, (await invalid.ReadPageAsync()).QuerySelectorAll(".field-error").Length);
        await ops.PostFormExpectingRedirectAsync(draftUrl, "record-payment", new() { ["Payment.Amount"] = "1,000.00", ["Payment.ReceivedOn"] = "2026-11-16", ["Payment.Reference"] = "WIRE-1" });
        var duplicate = await ops.PostFormAsync(draftUrl, "record-payment", new() { ["Payment.Amount"] = "10", ["Payment.ReceivedOn"] = "2026-11-16", ["Payment.Reference"] = "WIRE-1" });
        Assert.Contains("already recorded", (await duplicate.ReadPageAsync()).QuerySelector(".alert-danger")!.TextContent);

        // Credit the rest through the page: lands on the credit note; the invoice is settled (paid 1,000 + credited the rest).
        var unreadable = await ops.PostFormAsync(draftUrl, "credit-note", new() { ["Credit.Amount"] = "all of it", ["Credit.Reason"] = "Goodwill" });
        Assert.Contains("Enter the amount to credit.", (await unreadable.ReadPageAsync()).Text()); // not silently "credit everything"
        var outstanding = (await ops.GetPageAsync(draftUrl)).QuerySelector("#creditAmount")!.GetAttribute("value")!;
        Assert.Equal("4233.00", outstanding); // 5,184.00 + 49.00 − 1,000.00, pre-filled without thousands separators
        var noteUrl = await ops.PostFormExpectingRedirectAsync(draftUrl, "credit-note", new() { ["Credit.Amount"] = outstanding, ["Credit.Reason"] = "Goodwill" });
        Assert.Contains("Credit note CN-0001", (await ops.GetPageAsync(noteUrl)).QuerySelector("h1")!.TextContent);
        var settled = await ops.GetPageAsync(draftUrl);
        Assert.Contains("Paid", settled.QuerySelector(".page-actions .badge")!.TextContent);
        Assert.Null(settled.QuerySelector("input[name='_handler'][value='credit-note']"));

        // The list, its filters, and who may not see it.
        var list = await ops.GetPageAsync("/billing?status=paid");
        Assert.Contains("INV-0001", list.Text());
        Assert.DoesNotContain("CN-0001", (await ops.GetPageAsync("/billing?status=draft")).Text());
        Assert.StartsWith("/forbidden", (await (await _host.ClientForAsync(org.Hr)).GetAsync("/billing")).RedirectPath());
        Assert.StartsWith("/forbidden", (await (await _host.ClientForAsync(org.Manager)).GetAsync($"/billing/invoices/{draftUrl.Split('/')[^1]}")).RedirectPath());
    }

    [Fact]
    public async Task The_fx_rates_page_adds_and_removes_rates()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org, country: "JP", amount: 9_200_000m);
        var finance = await _host.ClientForAsync(org.Finance);
        var ops = await _host.ClientForAsync(org.Operator); // Waypoint operations: records payments, credits, FX

        var page = await ops.GetPageAsync("/billing/fx-rates");
        Assert.Contains("Waypoint reference rate", page.Text());
        Assert.Contains("No rates entered yet", page.Text());

        var invalid = await ops.PostFormAsync("/billing/fx-rates", "add-rate", new() { ["Input.BaseCurrency"] = "JPY", ["Input.QuoteCurrency"] = "JPY", ["Input.Rate"] = "zero", ["Input.EffectiveFrom"] = "2026-11-16" });
        Assert.Equal(2, (await invalid.ReadPageAsync()).QuerySelectorAll(".field-error").Length);
        await ops.PostFormExpectingRedirectAsync("/billing/fx-rates", "add-rate", new() { ["Input.BaseCurrency"] = "JPY", ["Input.QuoteCurrency"] = "USD", ["Input.Rate"] = "0.00661", ["Input.EffectiveFrom"] = "2026-11-16", ["Input.Note"] = "Bank fixing" });
        await ops.PostFormExpectingRedirectAsync("/billing/fx-rates", "add-rate", new() { ["Input.BaseCurrency"] = "JPY", ["Input.QuoteCurrency"] = "USD", ["Input.Rate"] = "0.0067", ["Input.EffectiveFrom"] = "2026-12-01" });

        var after = await ops.GetPageAsync("/billing/fx-rates");
        Assert.Contains("Your rate", after.Text());
        Assert.Contains("0.00661", after.Text());
        Assert.Contains("Scheduled", after.Text());
        var remove = after.QuerySelector("input[name='_handler'][value^='remove-']")!.GetAttribute("value")!; // only the scheduled rate has a button
        Assert.Single(after.QuerySelectorAll("input[name='_handler'][value^='remove-']"));
        await ops.PostFormExpectingRedirectAsync("/billing/fx-rates", remove, []);
        Assert.DoesNotContain("Scheduled", (await ops.GetPageAsync("/billing/fx-rates")).Text());

        // Read-only for people who may look but not manage.
        var hr = await (await _host.ClientForAsync(org.Hr)).GetAsync("/billing/fx-rates");
        Assert.StartsWith("/forbidden", hr.RedirectPath()); // the page needs billing.read
    }
}

[Collection("app")]
public sealed class PayrollReportTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task The_cost_report_counts_approved_payroll_only_agrees_with_the_invoices_and_exports_safe_csv()
    {
        var org = await _host.CreateOrgAsync();
        var german = await _host.AddWorkerAsync(org);
        var hostile = await _host.AddWorkerAsync(org);
        var french = await _host.AddWorkerAsync(org, country: "FR", amount: 72_000m);
        await _host.AddWorkerAsync(org, country: "JP", amount: 9_200_000m);
        // Department names are free text typed in the People module: one tries a spreadsheet formula, one needs quoting.
        await _host.ChangeWorkerAsync(org, hostile.WorkerId, w => w.UpdateProfile(w.FirstName, w.LastName, w.Email, w.JobTitle, "=HYPERLINK(\"http://evil.example\",\"Click\")", null));
        await _host.ChangeWorkerAsync(org, french.WorkerId, w => w.UpdateProfile(w.FirstName, w.LastName, w.Email, w.JobTitle, "Sales, EMEA", null));
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        var germany = await PayApi.ApprovedRunAsync(finance, admin, "DE");
        var france = await PayApi.ApprovedRunAsync(finance, admin, "FR");
        await finance.CalculatedRunAsync("JP"); // not approved: must not be counted

        var report = await (await finance.GetAsync("/api/v1/payroll-reports/cost?year=2026")).ReadJsonAsync<PayrollCostReportDto>();

        Assert.Equal(3, report.Rows.Count); // Germany × 2 departments, France × 1
        Assert.DoesNotContain(report.Rows, r => r.CountryCode == "JP");
        Assert.Equal(new[] { "DE", "FR" }, report.ByCountry.Select(t => t.Key).Order());
        Assert.Equal("2026-10", Assert.Single(report.ByMonth).Key);
        Assert.All(report.Rows, r => Assert.Equal("USD", r.TotalCost.Currency));
        var engineering = report.Rows.Single(r => r.Department == "Engineering");
        Assert.Equal((1, 6_107.50m, 1.08m, 6_596.10m), (engineering.Payslips, engineering.LocalTotalCost.Amount, engineering.FxRate, engineering.TotalCost.Amount));
        Assert.Equal(report.GrandTotal.Amount, report.Rows.Sum(r => r.TotalCost.Amount));

        // The French run has one department, so its row must equal the funding line of its invoice to the cent.
        var frenchFunding = (await finance.GetInvoiceAsync(france.ClientInvoiceId)).Lines.Single(l => l.Kind == ClientInvoiceLineKind.PayrollFunding).Amount;
        Assert.Equal(frenchFunding, report.Rows.Single(r => r.CountryCode == "FR").TotalCost);
        // Germany was converted once on the invoice and per department here: equal, or a cent apart by rounding.
        var germanFunding = (await finance.GetInvoiceAsync(germany.ClientInvoiceId)).Lines.Single(l => l.Kind == ClientInvoiceLineKind.PayrollFunding).Amount.Amount;
        Assert.InRange(report.ByCountry.Single(t => t.Key == "DE").TotalCost.Amount - germanFunding, -0.01m, 0.01m);

        var csv = await finance.GetAsync("/api/v1/payroll-reports/cost.csv?year=2026");
        Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
        Assert.Equal("payroll-cost-2026.csv", csv.Content.Headers.ContentDisposition!.FileNameStar ?? csv.Content.Headers.ContentDisposition.FileName);
        var lines = (await csv.Content.ReadAsStringAsync()).TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("Month,Country,Department,Payslips,", lines[0]);
        Assert.Contains("2026-10,Germany,Engineering,1,EUR,5000.00,1107.50,6107.50,1.08,USD,6596.10", lines);
        Assert.Contains(lines, l => l.Contains("\"'=HYPERLINK(\"\"http://evil.example\"\",\"\"Click\"\")\"")); // neutralised with a leading apostrophe, then quoted
        Assert.DoesNotContain(lines, l => l.Contains(",=HYPERLINK"));
        Assert.Contains(lines, l => l.Contains("France,\"Sales, EMEA\",1,EUR,"));
        Assert.NotEqual(Guid.Empty, german.WorkerId);

        // Who may read it: reports.read (HR, finance, admins) — not people managers, not workers.
        Assert.Equal(HttpStatusCode.OK, (await (await _host.ClientForAsync(org.Hr)).GetAsync("/api/v1/payroll-reports/cost")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await _host.ClientForAsync(org.Manager)).GetAsync("/api/v1/payroll-reports/cost")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await _host.ClientForAsync(german.Login!)).GetAsync("/api/v1/payroll-reports/cost.csv")).StatusCode);
        Assert.Empty((await (await (await _host.ClientForAsync((await _host.CreateOrgAsync()).Owner)).GetAsync("/api/v1/payroll-reports/cost?year=2026")).ReadJsonAsync<PayrollCostReportDto>()).Rows);
    }

    [Fact]
    public async Task The_reports_page_shows_totals_an_export_link_and_an_empty_state()
    {
        var org = await _host.CreateOrgAsync();
        await _host.AddWorkerAsync(org);
        var finance = await _host.ClientForAsync(org.Finance);

        var empty = await finance.GetPageAsync("/payroll/reports");
        Assert.Contains("No approved payroll in 2026", empty.Text());
        Assert.Null(empty.QuerySelector("a[href*='cost.csv']"));

        await PayApi.ApprovedRunAsync(finance, await _host.ClientForAsync(org.Admin));
        var page = await finance.GetPageAsync("/payroll/reports?year=2026");
        Assert.Contains("6,596.10 USD", page.Text());
        Assert.Contains("October 2026", page.Text());
        Assert.Equal("/api/v1/payroll-reports/cost.csv?year=2026", page.QuerySelector("a[href*='cost.csv']")!.GetAttribute("href"));
        Assert.Contains("No approved payroll in 2025", (await finance.GetPageAsync("/payroll/reports?year=2025")).Text());
        Assert.StartsWith("/forbidden", (await (await _host.ClientForAsync(org.Manager)).GetAsync("/payroll/reports")).RedirectPath());
    }
}

[Collection("app")]
public sealed class PayDashboardAndSeedTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    [Fact]
    public async Task Each_role_sees_only_the_pay_numbers_and_to_dos_it_may_act_on()
    {
        var org = await _host.CreateOrgAsync();
        var managerWorker = await _host.AddWorkerAsync(org, withLogin: false);
        var manager = await _host.LinkStaffToWorkerAsync(org, org.Manager, managerWorker.WorkerId);
        var employee = await _host.AddWorkerAsync(org);
        var report = await _host.AddWorkerAsync(org, WorkerType.Contractor, "BR", 55m, "USD", PayBasis.Hourly, managerWorkerId: managerWorker.WorkerId);
        var unmanaged = await _host.AddWorkerAsync(org, WorkerType.Contractor, "ES", 4_800m, "EUR");
        var finance = await _host.ClientForAsync(org.Finance);
        var admin = await _host.ClientForAsync(org.Admin);
        await PayApi.ApprovedRunAsync(finance, admin, "DE", 2026, 10); // history: a cost figure and an unpaid invoice
        await finance.PendingRunAsync("DE", 2026, 11); // waiting for a second person
        await (await _host.ClientForAsync(report.Login!)).SubmitContractorInvoiceAsync("R-1");
        await (await _host.ClientForAsync(unmanaged.Login!)).SubmitContractorInvoiceAsync("U-1", 1m, 4_800m);

        // Count shown next to a to-do on the dashboard: null = not listed, 1 = listed without a badge.
        static int? ToDo(AngleSharp.Dom.IDocument page, string title)
        {
            var item = page.QuerySelectorAll(".action-list li").FirstOrDefault(li => li.QuerySelector("a")!.TextContent.Trim() == title);
            return item is null ? null : int.Parse(item.QuerySelector(".count")?.TextContent ?? "1");
        }

        var adminPage = await admin.GetPageAsync("/dashboard");
        var adminDashboard = adminPage.Text();
        Assert.Contains("Next payroll cut-off 20 Nov 2026", adminDashboard);
        Assert.Contains("Payroll cost", adminDashboard);
        Assert.Contains("October 2026 · 2 employees in 1 country", adminDashboard);
        Assert.Contains("Invoices outstanding", adminDashboard);
        Assert.Equal(1, ToDo(adminPage, "Payroll runs waiting for your approval"));
        Assert.Equal(2, ToDo(adminPage, "Contractor invoices to review"));

        // Finance submitted the run, so (four-eyes) it is not on their to-do list.
        var financePage = await finance.GetPageAsync("/dashboard");
        Assert.Null(ToDo(financePage, "Payroll runs waiting for your approval"));
        Assert.Equal(2, ToDo(financePage, "Contractor invoices to review"));

        // The people manager: their own report's invoice only, and no payroll or billing figures.
        var managerPage = await (await _host.ClientForAsync(manager)).GetPageAsync("/dashboard");
        var managerDashboard = managerPage.Text();
        Assert.Equal(1, ToDo(managerPage, "Contractor invoices to review"));
        Assert.DoesNotContain("Payroll cost", managerDashboard);
        Assert.DoesNotContain("Invoices outstanding", managerDashboard);

        // HR may read payroll but approves nothing and sees no billing.
        var hrDashboard = (await (await _host.ClientForAsync(org.Hr)).GetPageAsync("/dashboard")).Text();
        Assert.Contains("Next payroll cut-off", hrDashboard);
        Assert.DoesNotContain("waiting for your approval", hrDashboard);
        Assert.DoesNotContain("Invoices outstanding", hrDashboard);

        // Workers: their own pay only.
        var employeeHome = (await (await _host.ClientForAsync(employee.Login!)).GetPageAsync("/me")).Text();
        Assert.Contains("Latest net pay 3,295.82 EUR", employeeHome);
        Assert.DoesNotContain("Payroll cost", employeeHome);
        var contractorHome = (await (await _host.ClientForAsync(report.Login!)).GetPageAsync("/me")).Text();
        Assert.Contains("Invoices in progress 1", contractorHome);
    }

    [Fact]
    public async Task The_demo_seeder_fills_every_pay_screen_for_every_demo_persona()
    {
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().SeedDemoAsync(CancellationToken.None);
        }

        async Task<HttpClient> DemoAsync(string email)
        {
            var client = _host.NewClient();
            var response = await client.PostFormAsync("/login", "login", new() { ["Input.Email"] = email, ["Input.Password"] = DatabaseInitializer.DemoPassword });
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            return client;
        }

        var finance = await DemoAsync("finance@acme.test");
        var payroll = (await finance.GetPageAsync("/payroll")).Text();
        Assert.Contains("Pending approval", payroll);
        Assert.Contains("Calculated", payroll);
        Assert.Contains("Not started", payroll);
        var overview = await (await finance.GetAsync("/api/v1/payroll-runs?pageSize=100")).ReadJsonAsync<PayrollOverviewDto>();
        Assert.Equal(16, overview.Runs.TotalCount); // 6 countries × 2 past months + 4 in progress
        Assert.Contains(overview.Runs.Items, r => r is { CountryCode: "JP", Status: PayrollRunStatus.Paid } && r.TotalNet.Amount == decimal.Truncate(r.TotalNet.Amount));
        foreach (var run in overview.Runs.Items)
        {
            await finance.GetPageAsync($"/payroll/runs/{run.Id}"); // every state renders
        }

        var billing = await (await finance.GetAsync("/api/v1/invoices?pageSize=100")).ReadJsonAsync<BillingOverviewDto>();
        Assert.Equal(Enumerable.Range(1, 12).Select(n => $"INV-{n:D4}"), billing.Invoices.Items.Select(i => i.Number).Order()); // gap-free from the seeder too
        Assert.Equal(1, billing.OverdueCount); // Nigeria, last month
        Assert.Equal(1, billing.UnbilledContractorInvoices);
        foreach (var invoice in billing.Invoices.Items.Take(3))
        {
            await finance.GetPageAsync($"/billing/invoices/{invoice.Id}");
        }

        Assert.Contains("Your rate", (await finance.GetPageAsync("/billing/fx-rates")).Text());
        Assert.Contains("Engineering", (await finance.GetPageAsync("/payroll/reports")).Text());
        var contractorInvoices = await (await finance.GetAsync("/api/v1/contractor-invoices?pageSize=100")).ReadJsonAsync<PagedResult<ContractorInvoiceSummaryDto>>();
        Assert.Equal(Enum.GetValues<ContractorInvoiceStatus>().Order(), contractorInvoices.Items.Select(i => i.Status).Distinct().Order()); // one of each status at least
        foreach (var invoice in contractorInvoices.Items)
        {
            await finance.GetPageAsync($"/contractor-invoices/{invoice.Id}");
        }

        Assert.Contains("Failed salary payments to retry", (await finance.GetPageAsync("/dashboard")).Text());
        Assert.Contains("Payroll runs waiting for your approval", (await (await DemoAsync("owner@acme.test")).GetPageAsync("/dashboard")).Text());

        var manager = await DemoAsync("emily.clarke@acme.test");
        var managed = (await manager.GetPageAsync("/contractor-invoices")).Text();
        Assert.Contains("Mateo Silva", managed);
        Assert.DoesNotContain("Sofia Marin", managed);
        Assert.Contains("GBP", (await manager.GetPageAsync("/me/pay")).Text()); // she is also an employee with payslips

        var employee = await DemoAsync("lukas.weber@acme.test");
        var myPay = await employee.GetPageAsync("/me/pay");
        Assert.Equal(2, myPay.QuerySelectorAll("table tbody tr").Length); // two final payslips; this month's is still with the approver
        Assert.Contains("Q3 performance bonus", (await employee.GetPageAsync(myPay.QuerySelector("table a")!.GetAttribute("href")!)).Text());

        var contractor = await DemoAsync("sofia.marin@acme.test");
        var contractorPay = (await contractor.GetPageAsync("/me/pay")).Text();
        Assert.Contains("4,800.00 EUR per month", contractorPay);
        Assert.Contains("Submitted", contractorPay);
        Assert.Contains("Paid", contractorPay);
        Assert.Contains("Last payment", (await contractor.GetPageAsync("/me")).Text());
    }
}
