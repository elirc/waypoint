using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Application.Expenses;
using Waypoint.Domain.Common;
using Waypoint.Domain.Expenses;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;
using static Waypoint.IntegrationTests.Manage.ManageTestSupport;

namespace Waypoint.IntegrationTests.Manage;

[Collection("app")]
public sealed class ExpenseTests(WaypointFactory factory)
{
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj << /Type /Catalog >> endobj\n%%EOF\n");

    private static object Claim(decimal amount, string currency, ExpenseCategory category = ExpenseCategory.Travel, string? justification = null, int daysAgo = 2, string description = "Train to the customer workshop") =>
        new { category = category.ToString(), expenseDate = Today.AddDays(-daysAgo), amount, currency, description, justification };

    private Task<ExpenseClaim> LoadAsync(TestOrg org, Guid claimId) => factory.InOrgAsync(org.OrganizationId, sp =>
        sp.GetRequiredService<AppDbContext>().Set<ExpenseClaim>().SingleAsync(c => c.Id == claimId));

    [Fact]
    public async Task Worker_submits_a_claim_with_a_receipt_that_only_they_and_approvers_can_download()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        var colleague = await factory.AddWorkerAsync(org, country: "DE");
        var me = await factory.ClientForAsync(worker.Login!);
        var fields = new Dictionary<string, string>
        {
            ["Input.Category"] = "Travel", ["Input.ExpenseDate"] = Today.AddDays(-2).ToString("yyyy-MM-dd"), ["Input.Amount"] = "120.50",
            ["Input.Currency"] = "EUR", ["Input.Description"] = "Train Berlin–Munich",
        };

        // A file that claims to be a PDF but is not one is refused before anything is saved.
        var fake = await me.PostMultipartFormAsync("/me/expenses", "claim", fields, "receipt", "receipt.pdf", "application/pdf", Encoding.ASCII.GetBytes("MZ this is not a pdf"));
        Assert.Equal(HttpStatusCode.OK, fake.StatusCode);
        Assert.Contains("does not match its type", (await fake.ReadPageAsync()).QuerySelector(".alert-danger")!.TextContent);

        var response = await me.PostMultipartFormAsync("/me/expenses", "claim", fields, "receipt", "ticket.pdf", "application/pdf", Pdf);
        Assert.Equal("/me/expenses", response.RedirectPath());

        var (claim, file) = await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var saved = await db.Set<ExpenseClaim>().SingleAsync(c => c.WorkerId == worker.WorkerId);
            return (saved, await db.Set<StoredFile>().SingleAsync(f => f.Id == saved.ReceiptFileId));
        });
        Assert.Equal((ExpenseClaimStatus.Submitted, new Money(120.50m, "EUR")), (claim.Status, claim.Amount));
        Assert.Equal((worker.WorkerId, Permissions.ExpensesApprove, "expense_receipt"), (file.OwnerWorkerId!.Value, file.RequiredPermission, file.Purpose));

        Assert.Contains("Train Berlin", (await me.GetPageAsync("/me/expenses")).Text());
        Assert.Equal(HttpStatusCode.OK, (await me.GetAsync($"/files/{file.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await (await factory.ClientForAsync(org.Finance)).GetAsync($"/files/{file.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await (await factory.ClientForAsync(colleague.Login!)).GetAsync($"/files/{file.Id}")).StatusCode);
        // The claim itself is equally private.
        Assert.Equal(HttpStatusCode.NotFound, (await (await factory.ClientForAsync(colleague.Login!)).GetAsync($"/api/v1/expenses/{claim.Id}")).StatusCode);
    }

    [Fact]
    public async Task Submission_reports_every_invalid_field_and_rejects_fractions_of_a_yen()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "JP");
        var me = await factory.ClientForAsync(worker.Login!);

        var problem = await (await me.PostJsonAsync("/api/v1/expenses", new { category = "Meals", expenseDate = Today.AddDays(3), amount = 0, currency = "XXX", description = "" })).ProblemAsync(HttpStatusCode.BadRequest);
        var errors = problem.GetProperty("errors");
        Assert.All(new[] { "expenseDate", "amount", "currency", "description" }, key => Assert.True(errors.TryGetProperty(key, out _), key));

        var yen = await (await me.PostJsonAsync("/api/v1/expenses", Claim(1200.5m, "JPY"))).ProblemAsync(HttpStatusCode.BadRequest);
        Assert.Contains("0 decimal places", yen.GetProperty("errors").GetProperty("amount")[0].GetString());
        var old = await (await me.PostJsonAsync("/api/v1/expenses", Claim(1200m, "JPY", daysAgo: 120))).ProblemAsync(HttpStatusCode.BadRequest);
        Assert.True(old.GetProperty("errors").TryGetProperty("expenseDate", out _));
    }

    [Fact]
    public async Task Finance_approves_a_foreign_currency_claim_with_a_stored_rate_and_whole_yen_reimbursement()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "JP", amount: 9_000_000m);
        var me = await factory.ClientForAsync(worker.Login!);
        var claimId = await (await me.PostJsonAsync("/api/v1/expenses", Claim(19.99m, "USD", ExpenseCategory.Software))).CreatedIdAsync();
        var finance = await factory.ClientForAsync(org.Finance);

        var page = await finance.GetPageAsync($"/expenses/{claimId}");
        Assert.Contains("JPY for 1 USD", page.Text());
        Assert.StartsWith("151.5", page.QuerySelector("#fxRate")!.GetAttribute("value")); // pre-filled with the indicative rate

        // An inverted rate (USD per JPY) is the classic mistake: caught, nothing approved.
        var inverted = await finance.PostFormAsync($"/expenses/{claimId}", "approve", new() { ["Approval.FxRate"] = "0.0066" });
        Assert.Equal(HttpStatusCode.OK, inverted.StatusCode);
        Assert.Contains("Check the direction", (await inverted.ReadPageAsync()).Text());

        Assert.Equal("/expenses", await finance.PostFormExpectingRedirectAsync($"/expenses/{claimId}", "approve", new() { ["Approval.FxRate"] = "150" }));

        var claim = await LoadAsync(org, claimId);
        Assert.Equal(ExpenseClaimStatus.Approved, claim.Status);
        Assert.Equal(150m, claim.FxRate);
        Assert.Equal(new Money(2999m, "JPY"), claim.Reimbursement); // 19.99 × 150 = 2,998.5 → rounds to whole yen
        Assert.Equal(Today, claim.ApprovedOn);
        await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var audit = await sp.GetRequiredService<AppDbContext>().Set<AuditEntry>().SingleAsync(a => a.Action == "expense_claim.approved");
            Assert.Equal(150m, JsonDocument.Parse(audit.DataJson!).RootElement.GetProperty("fxRate").GetDecimal()); // the rate is part of the audit trail
        });
        // Same-currency claims need no rate and are reimbursed as claimed.
        var sameCurrency = await (await me.PostJsonAsync("/api/v1/expenses", Claim(3300m, "JPY", ExpenseCategory.Software, description: "Font licence"))).CreatedIdAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await finance.PostAsync($"/api/v1/expenses/{sameCurrency}/approve", null)).StatusCode);
        Assert.Equal((1m, new Money(3300m, "JPY")), ((await LoadAsync(org, sameCurrency)).FxRate, (await LoadAsync(org, sameCurrency)).Reimbursement));
    }

    [Fact]
    public async Task Over_limit_claims_need_a_justification_and_only_non_managers_set_limits()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        var finance = await factory.ClientForAsync(org.Finance);

        await finance.PostFormExpectingRedirectAsync("/expenses", "limit-Meals", new() { ["Limit.Amount"] = "50" });
        Assert.Equal(HttpStatusCode.Forbidden, (await (await factory.ClientForAsync(org.Manager)).PutJsonAsync("/api/v1/expenses/limits", new { category = "Meals", amount = 500 })).StatusCode);

        var me = await factory.ClientForAsync(worker.Login!);
        // The limit is 50 USD; 60 EUR is about 64.80 USD at the indicative rate.
        var refused = await (await me.PostJsonAsync("/api/v1/expenses", Claim(60m, "EUR", ExpenseCategory.Meals))).ProblemAsync(HttpStatusCode.BadRequest);
        Assert.Contains("above the meals limit", refused.GetProperty("errors").GetProperty("justification")[0].GetString());

        var claimId = await (await me.PostJsonAsync("/api/v1/expenses", Claim(60m, "EUR", ExpenseCategory.Meals, "Dinner with two customers"))).CreatedIdAsync();
        Assert.True((await LoadAsync(org, claimId)).OverLimit);
        var detail = await finance.GetPageAsync($"/expenses/{claimId}");
        Assert.Contains("Above the policy limit", detail.Text());
        Assert.Contains("Dinner with two customers", detail.Text());
        // Under the limit: no flag, no justification needed.
        var small = await (await me.PostJsonAsync("/api/v1/expenses", Claim(20m, "EUR", ExpenseCategory.Meals, description: "Lunch"))).CreatedIdAsync();
        Assert.False((await LoadAsync(org, small)).OverLimit);

        // Clearing the field removes the limit.
        await finance.PostFormExpectingRedirectAsync("/expenses", "limit-Meals", new() { ["Limit.Amount"] = "" });
        Assert.Empty(await factory.InOrgAsync(org.OrganizationId, sp => sp.GetRequiredService<AppDbContext>().Set<ExpenseLimit>().ToListAsync()));
    }

    [Fact]
    public async Task Same_worker_date_category_and_amount_is_flagged_to_the_approver_as_a_possible_duplicate()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        var me = await factory.ClientForAsync(worker.Login!);
        var first = await (await me.PostJsonAsync("/api/v1/expenses", Claim(42m, "EUR", description: "Taxi"))).CreatedIdAsync();
        var second = await (await me.PostJsonAsync("/api/v1/expenses", Claim(42m, "EUR", description: "Taxi again"))).CreatedIdAsync();
        var different = await (await me.PostJsonAsync("/api/v1/expenses", Claim(43m, "EUR", description: "Other taxi"))).CreatedIdAsync();
        var finance = await factory.ClientForAsync(org.Finance);

        var list = await (await finance.GetAsync("/api/v1/expenses?status=Submitted")).ReadJsonAsync<PagedResult<ExpenseClaimDto>>();
        Assert.True(list.Items.Single(c => c.Id == first).PossibleDuplicate);
        Assert.True(list.Items.Single(c => c.Id == second).PossibleDuplicate);
        Assert.False(list.Items.Single(c => c.Id == different).PossibleDuplicate);
        Assert.Contains("Possible duplicate", (await finance.GetPageAsync("/expenses")).Text());
        var detail = await finance.GetPageAsync($"/expenses/{first}");
        Assert.NotNull(detail.QuerySelector($"a[href='/expenses/{second}']"));

        // It is a warning, not a block — and once the twin is withdrawn the flag goes away.
        Assert.Equal(HttpStatusCode.NoContent, (await me.PostAsync($"/api/v1/expenses/{second}/withdraw", null)).StatusCode);
        Assert.False((await (await finance.GetAsync($"/api/v1/expenses/{first}")).ReadJsonAsync<ExpenseClaimDetailDto>()).Claim.PossibleDuplicate);
    }

    [Fact]
    public async Task Declined_claim_is_corrected_and_resubmitted_by_the_worker_keeping_its_history()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        var me = await factory.ClientForAsync(worker.Login!);
        var claimId = await (await me.PostJsonAsync("/api/v1/expenses", Claim(96m, "EUR", description: "Parking"))).CreatedIdAsync();
        var finance = await factory.ClientForAsync(org.Finance);

        var noReason = await finance.PostFormAsync($"/expenses/{claimId}", "reject", new() { ["Rejection.Reason"] = "" });
        Assert.Equal(HttpStatusCode.OK, noReason.StatusCode);
        await finance.PostFormExpectingRedirectAsync($"/expenses/{claimId}", "reject", new() { ["Rejection.Reason"] = "The receipt is missing." });

        var editPage = await me.GetPageAsync($"/me/expenses?edit={claimId}");
        Assert.Contains("The receipt is missing.", editPage.Text());
        Assert.Equal("Parking", editPage.QuerySelector("#description")!.GetAttribute("value"));
        var resubmitted = await me.PostMultipartFormAsync($"/me/expenses?edit={claimId}", "claim", new()
        {
            ["Input.Category"] = "Travel", ["Input.ExpenseDate"] = Today.AddDays(-2).ToString("yyyy-MM-dd"), ["Input.Amount"] = "96",
            ["Input.Currency"] = "EUR", ["Input.Description"] = "Parking, Lyon trade fair",
        }, "receipt", "parking.pdf", "application/pdf", Pdf);
        Assert.Equal("/me/expenses", resubmitted.RedirectPath());

        var claim = await LoadAsync(org, claimId);
        Assert.Equal((ExpenseClaimStatus.Submitted, 2, "Parking, Lyon trade fair"), (claim.Status, claim.SubmissionCount, claim.Description));
        Assert.NotNull(claim.ReceiptFileId);
        Assert.Contains("Resubmitted", (await finance.GetPageAsync("/expenses")).Text());
        // An approved claim is final for the worker: it can be neither edited nor withdrawn.
        await finance.PostAsync($"/api/v1/expenses/{claimId}/approve", null).OkAsync();
        await (await me.PostAsync($"/api/v1/expenses/{claimId}/withdraw", null)).ProblemAsync(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task People_manager_reviews_only_direct_reports_claims_and_never_their_own()
    {
        var org = await factory.CreateOrgAsync();
        var managerWorker = await factory.AddWorkerAsync(org, country: "DE", withLogin: false);
        var manager = await factory.LinkStaffToWorkerAsync(org, org.Manager, managerWorker.WorkerId);
        var report = await factory.AddWorkerAsync(org, country: "DE", managerWorkerId: managerWorker.WorkerId);
        var stranger = await factory.AddWorkerAsync(org, country: "DE");
        var reportClaim = await (await (await factory.ClientForAsync(report.Login!)).PostJsonAsync("/api/v1/expenses", Claim(10m, "EUR"))).CreatedIdAsync();
        var strangerClaim = await (await (await factory.ClientForAsync(stranger.Login!)).PostJsonAsync("/api/v1/expenses", Claim(11m, "EUR"))).CreatedIdAsync();
        var managerClient = await factory.ClientForAsync(manager);
        var ownClaim = await (await managerClient.PostJsonAsync("/api/v1/expenses", Claim(12m, "EUR"))).CreatedIdAsync();

        var visible = await (await managerClient.GetAsync("/api/v1/expenses")).ReadJsonAsync<PagedResult<ExpenseClaimDto>>();
        Assert.Equal([reportClaim], visible.Items.Select(c => c.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await managerClient.GetAsync($"/api/v1/expenses/{strangerClaim}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await managerClient.PostAsync($"/api/v1/expenses/{strangerClaim}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await managerClient.PostAsync($"/api/v1/expenses/{ownClaim}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await managerClient.PostAsync($"/api/v1/expenses/{reportClaim}/approve", null)).StatusCode);
        // The manager was notified about the report's claim when it was submitted.
        await factory.InOrgAsync(org.OrganizationId, async sp =>
            Assert.Contains(await sp.GetRequiredService<AppDbContext>().Set<Notification>().Where(n => n.UserId == manager.UserId).ToListAsync(), n => n.Link == $"/expenses/{reportClaim}"));
    }

    [Fact]
    public async Task Contractors_and_other_organizations_are_kept_out()
    {
        var a = await factory.CreateOrgAsync();
        var b = await factory.CreateOrgAsync();
        var contractor = await factory.AddWorkerAsync(a, type: WorkerType.Contractor, country: "ES");
        var employee = await factory.AddWorkerAsync(a, country: "DE");

        var contractorClient = await factory.ClientForAsync(contractor.Login!);
        await (await contractorClient.PostJsonAsync("/api/v1/expenses", Claim(10m, "EUR"))).ProblemAsync(HttpStatusCode.Conflict);
        Assert.Contains("add expenses to your invoice", (await contractorClient.GetPageAsync("/me/expenses")).Text());

        var claimId = await (await (await factory.ClientForAsync(employee.Login!)).PostJsonAsync("/api/v1/expenses", Claim(10m, "EUR"))).CreatedIdAsync();
        var financeB = await factory.ClientForAsync(b.Finance);
        Assert.Equal(HttpStatusCode.NotFound, (await financeB.GetAsync($"/api/v1/expenses/{claimId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await financeB.PostAsync($"/api/v1/expenses/{claimId}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await financeB.GetAsync($"/expenses/{claimId}")).StatusCode);
        Assert.Equal(0, (await (await financeB.GetAsync("/api/v1/expenses?status=Submitted")).ReadJsonAsync<JsonElement>()).GetProperty("totalCount").GetInt32());
        // HR has expenses.approve; a plain worker does not.
        Assert.Equal(HttpStatusCode.Forbidden, (await (await factory.ClientForAsync(employee.Login!)).GetAsync("/api/v1/expenses")).StatusCode);
    }

    [Fact]
    public async Task Approved_claims_reach_payroll_as_reimbursements_in_pay_currency_exactly_once()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        var me = await factory.ClientForAsync(worker.Login!);
        var finance = await factory.ClientForAsync(org.Finance);
        var approved = await (await me.PostJsonAsync("/api/v1/expenses", Claim(100m, "USD", description: "Conference ticket"))).CreatedIdAsync();
        var pending = await (await me.PostJsonAsync("/api/v1/expenses", Claim(55.40m, "EUR", description: "Hotel breakfast"))).CreatedIdAsync();
        await finance.PostJsonAsync($"/api/v1/expenses/{approved}/approve", new { fxRate = 0.92m }).OkAsync();
        Guid[] workers = [worker.WorkerId];
        var thisMonth = FakePayroll.Month(Today);
        var lastMonth = FakePayroll.Month(Today.AddMonths(-1));
        var nextMonth = FakePayroll.Month(Today.AddMonths(1));

        // Approved today, so a period that ended last month does not see it; this month's does.
        Assert.Empty(await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.CollectAsync(sp, workers, lastMonth.Start, lastMonth.End)));
        var inputs = await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.CollectAsync(sp, workers, thisMonth.Start, thisMonth.End));
        var input = Assert.Single(inputs);
        Assert.Equal((PayrollInputKind.Reimbursement, new Money(92m, "EUR"), "expense_claim", approved), (input.Kind, input.Amount, input.SourceType, input.SourceId));

        var run1 = Guid.NewGuid();
        await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.FinaliseAsync(sp, inputs, run1));
        var claim = await LoadAsync(org, approved);
        Assert.Equal((ExpenseClaimStatus.Reimbursed, run1), (claim.Status, claim.PayrollRunId!.Value));
        Assert.Empty(await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.CollectAsync(sp, workers, thisMonth.Start, thisMonth.End)));
        Assert.Contains("Reimbursed", (await me.GetPageAsync("/me/expenses")).Text());

        // The second claim is approved after run 1 was finalised: the next run picks up that one and only that one.
        await finance.PostAsync($"/api/v1/expenses/{pending}/approve", null).OkAsync();
        var later = await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.CollectAsync(sp, workers, nextMonth.Start, nextMonth.End));
        Assert.Equal([pending], later.Select(i => i.SourceId));
        Assert.Equal(new Money(55.40m, "EUR"), later[0].Amount);

        // Paying a reimbursed claim again from another run is refused; a claim that was never approved cannot be marked.
        await Assert.ThrowsAnyAsync<Exception>(() => factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.FinaliseAsync(sp, inputs, Guid.NewGuid())));
        Assert.Equal(ExpenseClaimStatus.Approved, (await LoadAsync(org, pending)).Status);
        var events = await factory.InOrgAsync(org.OrganizationId, sp =>
            sp.GetRequiredService<AppDbContext>().Set<OutboxMessage>().Where(m => m.OrganizationId == org.OrganizationId && m.EventType == "expense_claim.reimbursed").CountAsync());
        Assert.Equal(1, events);
    }
}
