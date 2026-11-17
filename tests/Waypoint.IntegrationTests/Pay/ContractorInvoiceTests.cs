using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Common;
using Waypoint.Application.Pay;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Pay;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.Pay;

[Collection("app")]
public sealed class ContractorInvoiceTests(WaypointFactory factory)
{
    private readonly PayHost _host = PayHost.For(factory);

    /// <summary>An organization whose people manager (linked to a worker record) manages one hourly contractor on USD 55.</summary>
    private async Task<(TestOrg Org, TestWorker Contractor, TestUser Manager)> SetUpAsync()
    {
        var org = await _host.CreateOrgAsync();
        var managerWorker = await _host.AddWorkerAsync(org, withLogin: false);
        var manager = await _host.LinkStaffToWorkerAsync(org, org.Manager, managerWorker.WorkerId);
        var contractor = await _host.AddWorkerAsync(org, WorkerType.Contractor, "BR", 55m, "USD", PayBasis.Hourly, managerWorkerId: managerWorker.WorkerId);
        return (org, contractor, manager);
    }

    private Task<List<Payment>> PaymentsAsync(TestOrg org) => _host.QueryAsync(org, db => db.Set<Payment>().OrderBy(p => p.Id).ToListAsync());

    [Fact]
    public async Task Submit_approve_pay_through_the_pages()
    {
        var (org, contractor, manager) = await SetUpAsync();
        var contractorClient = await _host.ClientForAsync(contractor.Login!);
        var managerClient = await _host.ClientForAsync(manager);
        var finance = await _host.ClientForAsync(org.Finance);

        // The contractor's page shows the contract rate and asks for hours only.
        var myPay = await contractorClient.GetPageAsync("/me/pay");
        Assert.Contains("55.00 USD per hour", myPay.Text());
        Assert.Null(myPay.QuerySelector("input[name='Input.Lines[0].UnitPrice']"));

        var detailUrl = await contractorClient.PostFormExpectingRedirectAsync("/me/pay", "submit-invoice", new()
        {
            ["Input.InvoiceNumber"] = "MS-2026-10",
            ["Input.PeriodStart"] = "2026-10-01",
            ["Input.PeriodEnd"] = "2026-10-31",
            ["Input.Lines[0].Description"] = "Mobile app — sprint 22",
            ["Input.Lines[0].Quantity"] = "64",
            ["Input.Lines[1].Description"] = "Bug fixes",
            ["Input.Lines[1].Quantity"] = "18.5",
            ["Input.Lines[1].UnitPrice"] = "999", // a rate typed (or forged) by an hourly contractor is ignored: the contract decides
            ["Input.Notes"] = "Thanks!",
        });
        Assert.StartsWith("/me/pay/invoices/", detailUrl);
        var invoiceId = Guid.Parse(detailUrl.Split('/')[^1]);
        Assert.Contains("4,537.50 USD", (await contractorClient.GetPageAsync(detailUrl)).Text()); // (64 + 18.5) × 55.00

        // Their manager is notified, sees it in the list and approves it on the page.
        Assert.Contains(await _host.QueryAsync(org, db => db.Set<Notification>().Where(n => n.UserId == manager.UserId).ToListAsync()), n => n.Title == "Contractor invoice to review");
        var list = await managerClient.GetPageAsync("/contractor-invoices?status=Submitted");
        Assert.Contains("MS-2026-10", list.Text());
        var staffUrl = $"/contractor-invoices/{invoiceId}";
        var review = await managerClient.GetPageAsync(staffUrl);
        Assert.NotNull(review.QuerySelector("input[name='_handler'][value='approve']"));
        Assert.Null(review.QuerySelector("input[name='_handler'][value='pay']")); // managers approve, finance pays
        Assert.Equal(staffUrl, await managerClient.PostFormExpectingRedirectAsync(staffUrl, "approve", []));

        // Finance pays; the payment is processed in the background.
        var toPay = await finance.GetPageAsync(staffUrl);
        Assert.Contains("Approved by", toPay.Text());
        await finance.PostFormExpectingRedirectAsync(staffUrl, "pay", []);
        Assert.Contains("The payment is being processed", (await finance.GetPageAsync(staffUrl)).Text());
        Assert.Null((await finance.GetPageAsync(staffUrl)).QuerySelector("input[name='_handler'][value='pay']")); // no second button while it is in flight
        await _host.DispatchOutboxAsync();

        var paid = await contractorClient.GetPageAsync(detailUrl);
        Assert.Contains("Paid", paid.QuerySelector(".page-actions .badge")!.TextContent);
        Assert.Contains("SIM-", paid.Text());
        Assert.Contains(await _host.QueryAsync(org, db => db.Set<Notification>().Where(n => n.UserId == contractor.Login!.UserId).ToListAsync()), n => n.Title == "Invoice paid");
        var payment = Assert.Single(await PaymentsAsync(org));
        Assert.Equal((4_537.50m, "USD", PaymentStatus.Succeeded), (payment.Amount.Amount, payment.Amount.Currency, payment.Status));
        Assert.Contains("MS-2026-10", (await contractorClient.GetPageAsync("/me/pay")).Text());
    }

    [Fact]
    public async Task The_same_invoice_number_cannot_be_submitted_twice_unless_the_first_was_rejected()
    {
        var (org, contractor, manager) = await SetUpAsync();
        var client = await _host.ClientForAsync(contractor.Login!);
        var first = await client.SubmitContractorInvoiceAsync("INV-7", 10m);

        // Sequential duplicate: a validation error on the field.
        var duplicate = await client.PostJsonAsync("/api/v1/contractor-invoices", new { invoiceNumber = " INV-7 ", periodStart = "2026-10-01", periodEnd = "2026-10-31", lines = new[] { new { description = "Again", quantity = 1 } } });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Contains("invoiceNumber", await duplicate.Content.ReadAsStringAsync());

        // Simultaneous duplicates (a double click): the unique index lets exactly one through.
        var burst = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostJsonAsync("/api/v1/contractor-invoices", new { invoiceNumber = "INV-8", periodStart = "2026-10-01", periodEnd = "2026-10-31", lines = new[] { new { description = "Work", quantity = 2 } } })));
        Assert.Single(burst, r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(burst.Where(r => r.StatusCode != HttpStatusCode.Created), r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.Conflict }));
        Assert.Equal(1, await _host.QueryAsync(org, db => db.Set<ContractorInvoice>().CountAsync(i => i.InvoiceNumber == "INV-8")));

        // After a rejection the number is free again.
        var managerClient = await _host.ClientForAsync(manager);
        Assert.Equal(HttpStatusCode.BadRequest, (await managerClient.PostJsonAsync($"/api/v1/contractor-invoices/{first}/reject", new { reason = "" })).StatusCode);
        await PayApi.Ok(managerClient.PostJsonAsync($"/api/v1/contractor-invoices/{first}/reject", new { reason = "Hours do not match the timesheet" }));
        var resubmitted = await client.SubmitContractorInvoiceAsync("INV-7", 8m);
        Assert.NotEqual(first, resubmitted);
        var rejected = await client.GetContractorInvoiceAsync(first);
        Assert.Equal((ContractorInvoiceStatus.Rejected, "Hours do not match the timesheet"), (rejected.Status, rejected.RejectionReason));
        Assert.Contains("Hours do not match the timesheet", (await client.GetPageAsync($"/me/pay/invoices/{first}")).Text());
    }

    [Fact]
    public async Task The_form_reports_every_problem_at_once_and_keeps_what_was_typed()
    {
        var (_, contractor, _) = await SetUpAsync();
        var client = await _host.ClientForAsync(contractor.Login!);

        var response = await client.PostFormAsync("/me/pay", "submit-invoice", new()
        {
            ["Input.InvoiceNumber"] = "",
            ["Input.PeriodStart"] = "2026-10-31",
            ["Input.PeriodEnd"] = "2026-10-01",
            ["Input.Lines[0].Description"] = "Design work",
            ["Input.Lines[0].Quantity"] = "lots",
            ["Input.Lines[1].Description"] = "",
            ["Input.Lines[1].Quantity"] = "3",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.ReadPageAsync();
        var errors = page.QuerySelectorAll(".field-error").Select(e => e.TextContent).ToList();
        Assert.Contains("Invoice number is required.", errors);
        Assert.Contains("The period end cannot be before its start.", errors);
        Assert.Contains("Enter the hours worked.", errors); // "lots" is not a number
        Assert.Contains("Description is required.", errors); // row 2 has hours but no description
        Assert.Equal("Design work", page.QuerySelector("input[name='Input.Lines[0].Description']")!.GetAttribute("value"));
        Assert.Equal("lots", page.QuerySelector("input[name='Input.Lines[0].Quantity']")!.GetAttribute("value"));
    }

    [Fact]
    public async Task A_monthly_contractor_bills_the_fee_plus_other_lines_in_the_contract_currency()
    {
        var org = await _host.CreateOrgAsync();
        var contractor = await _host.AddWorkerAsync(org, WorkerType.Contractor, "ES", 4_800m, "EUR", PayBasis.Monthly);
        var client = await _host.ClientForAsync(contractor.Login!);

        var page = await client.GetPageAsync("/me/pay");
        Assert.Equal("4800.00", page.QuerySelector("input[name='Input.Lines[0].UnitPrice']")!.GetAttribute("value")); // pre-filled with the contract fee
        var url = await client.PostFormExpectingRedirectAsync("/me/pay", "submit-invoice", new()
        {
            ["Input.InvoiceNumber"] = "SM-1",
            ["Input.PeriodStart"] = "2026-11-01",
            ["Input.PeriodEnd"] = "2026-11-30",
            ["Input.Lines[0].Description"] = "Monthly fee",
            ["Input.Lines[0].Quantity"] = "1",
            ["Input.Lines[0].UnitPrice"] = "4800",
            ["Input.Lines[1].Description"] = "Stock photos",
            ["Input.Lines[1].Quantity"] = "3",
            ["Input.Lines[1].UnitPrice"] = "45.50",
        });

        var invoice = await client.GetContractorInvoiceAsync(Guid.Parse(url.Split('/')[^1]));
        Assert.Equal(new Domain.Common.Money(4_936.50m, "EUR"), invoice.Total);
        Assert.Equal(2, invoice.Lines.Count);

        // Sub-cent prices are refused rather than silently rounded.
        var bad = await client.PostJsonAsync("/api/v1/contractor-invoices", new { invoiceNumber = "SM-2", periodStart = "2026-11-01", periodEnd = "2026-11-30", lines = new[] { new { description = "x", quantity = 1m, unitPrice = 10.999m } } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task A_people_manager_only_sees_and_reviews_invoices_of_their_own_reports()
    {
        var (org, contractor, manager) = await SetUpAsync();
        var unmanaged = await _host.AddWorkerAsync(org, WorkerType.Contractor, "ES", 4_800m, "EUR"); // reports to nobody
        var mine = await (await _host.ClientForAsync(contractor.Login!)).SubmitContractorInvoiceAsync("A-1");
        var notMine = await (await _host.ClientForAsync(unmanaged.Login!)).SubmitContractorInvoiceAsync("B-1", 1m, 4_800m);
        var managerClient = await _host.ClientForAsync(manager);
        var finance = await _host.ClientForAsync(org.Finance);

        var visible = await (await managerClient.GetAsync("/api/v1/contractor-invoices")).ReadJsonAsync<PagedResult<ContractorInvoiceSummaryDto>>();
        Assert.Equal(mine, Assert.Single(visible.Items).Id);
        Assert.Equal(HttpStatusCode.NotFound, (await managerClient.GetAsync($"/api/v1/contractor-invoices/{notMine}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await managerClient.PostAsync($"/api/v1/contractor-invoices/{notMine}/approve")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await managerClient.PostJsonAsync($"/api/v1/contractor-invoices/{notMine}/reject", new { reason = "Not mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await managerClient.GetAsync($"/contractor-invoices/{notMine}")).StatusCode);
        Assert.DoesNotContain("B-1", (await managerClient.GetPageAsync("/contractor-invoices")).Text());
        Assert.Equal(HttpStatusCode.Forbidden, (await managerClient.PostAsync($"/api/v1/contractor-invoices/{mine}/pay")).StatusCode); // approving is not paying

        // Finance sees both and may review either.
        Assert.Equal(2, (await (await finance.GetAsync("/api/v1/contractor-invoices")).ReadJsonAsync<PagedResult<ContractorInvoiceSummaryDto>>()).TotalCount);
        await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{notMine}/approve"));

        // A people manager with no worker record manages nobody.
        var other = await _host.CreateOrgAsync();
        var lonely = await _host.ClientForAsync(other.Manager);
        Assert.Empty((await (await lonely.GetAsync("/api/v1/contractor-invoices")).ReadJsonAsync<PagedResult<ContractorInvoiceSummaryDto>>()).Items);
    }

    [Fact]
    public async Task Contractors_see_only_their_own_invoices_and_employees_cannot_submit_any()
    {
        var (org, contractor, _) = await SetUpAsync();
        var another = await _host.AddWorkerAsync(org, WorkerType.Contractor, "ES", 4_800m, "EUR");
        var employee = await _host.AddWorkerAsync(org);
        var invoiceId = await (await _host.ClientForAsync(contractor.Login!)).SubmitContractorInvoiceAsync("A-1");
        var anotherClient = await _host.ClientForAsync(another.Login!);
        var employeeClient = await _host.ClientForAsync(employee.Login!);
        var hr = await _host.ClientForAsync(org.Hr); // no contractor-invoice permission

        Assert.Equal(HttpStatusCode.NotFound, (await anotherClient.GetAsync($"/api/v1/contractor-invoices/{invoiceId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anotherClient.GetAsync($"/me/pay/invoices/{invoiceId}")).StatusCode);
        Assert.Empty((await (await anotherClient.GetAsync("/api/v1/contractor-invoices/mine")).ReadJsonAsync<PagedResult<ContractorInvoiceSummaryDto>>()).Items);
        Assert.Equal(HttpStatusCode.Forbidden, (await anotherClient.GetAsync("/api/v1/contractor-invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anotherClient.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/approve")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await employeeClient.PostJsonAsync("/api/v1/contractor-invoices", new { invoiceNumber = "E-1", periodStart = "2026-10-01", periodEnd = "2026-10-31", lines = new[] { new { description = "x", quantity = 1 } } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.GetAsync("/api/v1/contractor-invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await hr.GetAsync($"/api/v1/contractor-invoices/{invoiceId}")).StatusCode);
        Assert.StartsWith("/forbidden", (await hr.GetAsync("/contractor-invoices")).RedirectPath());

        // Another organization: the id does not exist.
        var intruder = await _host.ClientForAsync((await _host.CreateOrgAsync()).Owner);
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.GetAsync($"/api/v1/contractor-invoices/{invoiceId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/approve")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await intruder.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/pay")).StatusCode);
    }

    [Fact]
    public async Task Nobody_reviews_their_own_invoice_even_with_the_permission()
    {
        // The people manager is themselves a contractor here and submits an invoice.
        var org = await _host.CreateOrgAsync();
        var self = await _host.AddWorkerAsync(org, WorkerType.Contractor, "ES", 4_800m, "EUR", withLogin: false);
        var manager = await _host.LinkStaffToWorkerAsync(org, org.Manager, self.WorkerId);
        var client = await _host.ClientForAsync(manager);
        var invoiceId = await client.SubmitContractorInvoiceAsync("SELF-1", 1m, 4_800m);

        var response = await client.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/approve");

        // Not one of "their reports" either, so the scope check already hides the action.
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.False((await client.GetContractorInvoiceAsync(invoiceId)).CanReview);
        Assert.Equal(ContractorInvoiceStatus.Submitted, (await client.GetContractorInvoiceAsync(invoiceId)).Status);
    }

    [Fact]
    public async Task Paying_twice_in_any_way_moves_money_once()
    {
        var (org, contractor, _) = await SetUpAsync();
        var finance = await _host.ClientForAsync(org.Finance);
        var invoiceId = await (await _host.ClientForAsync(contractor.Login!)).SubmitContractorInvoiceAsync("A-1", 10m);
        Assert.Equal("invalid_transition", await (await finance.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/pay")).ProblemCodeAsync()); // not approved yet
        await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/approve"));

        // Five simultaneous clicks.
        var burst = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => finance.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/pay")));
        Assert.Single(burst, r => r.StatusCode == HttpStatusCode.Accepted);
        Assert.Equal(4, burst.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        var payment = Assert.Single(await PaymentsAsync(org));

        // A sixth click while it is pending, then processing, then a click after it was paid.
        Assert.Equal(HttpStatusCode.Conflict, (await finance.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/pay")).StatusCode);
        await _host.DispatchOutboxAsync();
        await _host.DispatchOutboxAsync();
        Assert.Equal("invalid_transition", await (await finance.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/pay")).ProblemCodeAsync());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await finance.PostAsync($"/api/v1/payments/{payment.Id}/retry")).StatusCode);

        Assert.Single(await PaymentsAsync(org));
        Assert.Equal(1, _host.Ledger.CallCount(payment.IdempotencyKey));
        Assert.Equal(ContractorInvoiceStatus.Paid, (await finance.GetContractorInvoiceAsync(invoiceId)).Status);
        Assert.Equal(550.00m, (await PaymentsAsync(org)).Single().Amount.Amount);
    }

    [Fact]
    public async Task A_declined_payment_can_be_retried_and_a_lost_answer_does_not_pay_twice()
    {
        var (org, contractor, _) = await SetUpAsync();
        var finance = await _host.ClientForAsync(org.Finance);
        var invoiceId = await (await _host.ClientForAsync(contractor.Login!)).SubmitContractorInvoiceAsync("A-1", 10m);
        await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/approve"));
        var key = Payment.KeyFor(PaymentPurpose.ContractorInvoice, invoiceId);
        _host.Ledger.Script(key, SimulatedOutcome.Decline, SimulatedOutcome.SucceedThenLoseResponse);

        // 1st attempt: declined. The invoice stays approved and shows the failure.
        await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/pay"));
        await _host.DispatchOutboxAsync();
        var declined = await finance.GetContractorInvoiceAsync(invoiceId);
        Assert.Equal(ContractorInvoiceStatus.Approved, declined.Status);
        Assert.Equal((PaymentStatus.Failed, 1), (declined.Payment!.Status, declined.Payment.Attempts));
        Assert.True(declined.CanPay);
        Assert.Contains("The payment failed", (await finance.GetPageAsync($"/contractor-invoices/{invoiceId}")).Text());
        Assert.Contains(await _host.QueryAsync(org, db => db.Set<Notification>().Where(n => n.UserId == org.Finance.UserId).ToListAsync()), n => n.Title == "Contractor payment failed");

        // 2nd attempt: the provider pays but the answer is lost → still pending on our side, not payable again by hand.
        await PayApi.Ok(finance.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/pay"));
        await _host.DispatchOutboxAsync();
        Assert.True(_host.Ledger.WasExecuted(key));
        Assert.Equal(PaymentStatus.Pending, (await finance.GetContractorInvoiceAsync(invoiceId)).Payment!.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await finance.PostAsync($"/api/v1/contractor-invoices/{invoiceId}/pay")).StatusCode);

        // The outbox retries after its backoff with the same key; the provider replays its answer.
        _host.Clock.Advance(TimeSpan.FromSeconds(11));
        await _host.DispatchOutboxAsync();
        var paid = await finance.GetContractorInvoiceAsync(invoiceId);
        Assert.Equal(ContractorInvoiceStatus.Paid, paid.Status);
        Assert.Equal(PaymentStatus.Succeeded, paid.Payment!.Status);
        Assert.Single(await PaymentsAsync(org)); // one row through three attempts
        Assert.Equal(3, _host.Ledger.CallCount(key));
    }

    [Fact]
    public async Task An_attachment_is_stored_privately_and_wrong_file_types_are_refused()
    {
        var (org, contractor, manager) = await SetUpAsync();
        var client = await _host.ClientForAsync(contractor.Login!);
        var stranger = await _host.ClientForAsync((await _host.AddWorkerAsync(org, WorkerType.Contractor, "ES", 4_800m, "EUR")).Login!);

        async Task<HttpResponseMessage> SubmitWithFileAsync(string number, byte[] bytes, string fileName, string contentType)
        {
            var page = await client.GetPageAsync("/me/pay");
            var form = page.Forms.Single(f => f.QuerySelector("input[name='_handler'][value='submit-invoice']") is not null);
            var content = new MultipartFormDataContent();
            foreach (var hidden in form.QuerySelectorAll("input[type='hidden']"))
            {
                content.Add(new StringContent(hidden.GetAttribute("value") ?? ""), hidden.GetAttribute("name")!);
            }

            content.Add(new StringContent(number), "Input.InvoiceNumber");
            content.Add(new StringContent("2026-10-01"), "Input.PeriodStart");
            content.Add(new StringContent("2026-10-31"), "Input.PeriodEnd");
            content.Add(new StringContent("Sprint 22"), "Input.Lines[0].Description");
            content.Add(new StringContent("40"), "Input.Lines[0].Quantity");
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            content.Add(file, "Attachment", fileName);
            return await client.PostAsync("/me/pay", content);
        }

        var pdf = "%PDF-1.4\n1 0 obj<<>>endobj\ntrailer<<>>\n%%EOF"u8.ToArray();
        var executable = await SubmitWithFileAsync("F-0", [0x4D, 0x5A, 0x90, 0x00], "invoice.exe", "application/x-msdownload");
        Assert.Equal(HttpStatusCode.OK, executable.StatusCode);
        Assert.Contains("Attach a PDF, PNG or JPEG file.", (await executable.ReadPageAsync()).Text());
        var disguised = await SubmitWithFileAsync("F-0", [0x4D, 0x5A, 0x90, 0x00], "invoice.pdf", "application/pdf"); // an .exe renamed to .pdf
        Assert.Equal(HttpStatusCode.OK, disguised.StatusCode);
        Assert.Equal(0, await _host.QueryAsync(org, db => db.Set<ContractorInvoice>().CountAsync())); // nothing half-saved

        var ok = await SubmitWithFileAsync("F-1", pdf, "october.pdf", "application/pdf");
        Assert.Equal(HttpStatusCode.Found, ok.StatusCode);
        var invoice = await client.GetContractorInvoiceAsync(Guid.Parse(ok.RedirectPath().Split('/')[^1]));
        Assert.Equal("october.pdf", invoice.AttachmentFileName);

        var download = await client.GetAsync($"/files/{invoice.AttachmentFileId}");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(pdf, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.OK, (await (await _host.ClientForAsync(manager)).GetAsync($"/files/{invoice.AttachmentFileId}")).StatusCode); // staff with the read permission
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/files/{invoice.AttachmentFileId}")).StatusCode); // another contractor
    }
}
