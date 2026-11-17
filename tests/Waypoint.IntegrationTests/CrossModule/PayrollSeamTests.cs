using System.Text.Json;
using Waypoint.Application.Pay;
using Waypoint.Domain.Pay;
using Waypoint.Domain.TimeOff;
using Waypoint.IntegrationTests.Manage;
using Waypoint.IntegrationTests.Pay;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.CrossModule;

/// <summary>
/// The first place where the Manage module's real payroll inputs meet the Pay module's real engine.
/// Each module was built and tested against a fake of the other (journal chapters 33 and 22); this test is
/// the integration contract: inputs flow in, are paid once, and never come back.
/// </summary>
[Collection("app")]
public sealed class PayrollSeamTests(WaypointFactory factory)
{
    [Fact]
    public async Task Unpaid_leave_expenses_and_benefits_reach_the_payslip_exactly_once()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org); // Germany, EUR 60,000 a year, active since January 2025
        await factory.OpenLeaveYearsAsync(org);
        var me = await factory.ClientForAsync(worker.Login!);
        var hr = await factory.ClientForAsync(org.Hr);
        var finance = await factory.ClientForAsync(org.Finance);
        var admin = await factory.ClientForAsync(org.Admin);

        // Two days of unpaid leave inside one calendar month, approved by HR.
        var (leaveStart, leaveEnd) = TwoWorkingDaysInOneMonth("DE");
        var leaveId = await (await me.PostJsonAsync("/api/v1/time-off/requests",
            new { type = nameof(LeaveType.Unpaid), startDate = leaveStart, endDate = leaveEnd, startsAtMidday = false, endsAtMidday = false, note = "Moving house" })).CreatedIdAsync();
        await hr.PostAsync($"/api/v1/time-off/requests/{leaveId}/approve", null).OkAsync();

        // An expense in the worker's own currency, approved by finance.
        var claimId = await (await me.PostJsonAsync("/api/v1/expenses",
            new { category = "Travel", expenseDate = ManageTestSupport.Today.AddDays(-2), amount = 80.25m, currency = "EUR", description = "Train to the customer workshop" })).CreatedIdAsync();
        await finance.PostJsonAsync($"/api/v1/expenses/{claimId}/approve", new { fxRate = 1m }).OkAsync();

        // A benefit with a EUR 45 monthly employee contribution.
        var planId = await (await hr.PostJsonAsync("/api/v1/benefits/plans", new
        {
            name = "Private health top-up", kind = "Health", countryCode = "DE", provider = "Nordlicht", description = "Dental and vision",
            employerMonthlyCost = 180m, employeeMonthlyContribution = 45m, eligibility = "EmployeesOnly",
        })).CreatedIdAsync();
        await me.PostAsync($"/api/v1/benefits/plans/{planId}/enroll", null).OkAsync();

        // Payroll for the month of the leave: prepared by finance, approved by someone else (four-eyes).
        var approval = await PayApi.ApprovedRunAsync(finance, admin, "DE", leaveStart.Year, leaveStart.Month);
        var run = await finance.GetRunAsync(approval.RunId);
        var row = Assert.Single(run.Payslips.Items);
        var payslip = JsonDocument.Parse(await (await finance.GetAsync($"/api/v1/payslips/{row.Id}")).Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(2m, payslip.GetProperty("unpaidLeaveDays").GetDecimal());
        Assert.Equal(80.25m, row.Reimbursements.Amount);
        Assert.True(row.Gross.Amount < 5_000m, $"Two unpaid days must reduce the EUR 5,000 monthly gross; was {row.Gross}.");
        // Benefit cover starts on the first of the month AFTER enrolling, so there is no deduction yet.
        // (This assertion first expected 45 — the test was wrong, not the code; see journal chapter 90.)
        Assert.Equal(0m, row.OtherDeductions.Amount);

        // Approval told every provider which inputs were paid, inside the same transaction:
        // asking again for the same period returns nothing.
        var (periodStart, periodEnd) = FakePayroll.Month(leaveStart);
        var stillOffered = await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.CollectAsync(sp, [worker.WorkerId], periodStart, periodEnd));
        Assert.Empty(stillOffered);

        // And the leave can no longer be cancelled, because it has been paid for.
        Assert.False((await me.PostAsync($"/api/v1/time-off/requests/{leaveId}/cancel", null)).IsSuccessStatusCode);

        // Next month: the benefit deduction starts, and the leave and the expense are not paid a second time.
        var next = leaveStart.AddMonths(1);
        var nextApproval = await PayApi.ApprovedRunAsync(finance, admin, "DE", next.Year, next.Month);
        var nextRow = Assert.Single((await finance.GetRunAsync(nextApproval.RunId)).Payslips.Items);
        Assert.Equal(45m, nextRow.OtherDeductions.Amount);
        Assert.Equal(0m, nextRow.Reimbursements.Amount);
        Assert.Equal(5_000m, nextRow.Gross.Amount);
    }

    [Fact]
    public async Task An_input_withdrawn_after_calculation_blocks_approval_until_the_run_is_recalculated()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org);
        var me = await factory.ClientForAsync(worker.Login!);
        var finance = await factory.ClientForAsync(org.Finance);
        var admin = await factory.ClientForAsync(org.Admin);
        var today = ManageTestSupport.Today;

        var claimId = await (await me.PostJsonAsync("/api/v1/expenses",
            new { category = "Travel", expenseDate = today.AddDays(-2), amount = 30m, currency = "EUR", description = "Taxi" })).CreatedIdAsync();
        await finance.PostJsonAsync($"/api/v1/expenses/{claimId}/approve", new { fxRate = 1m }).OkAsync();
        var runId = await finance.PendingRunAsync("DE", today.Year, today.Month);
        Assert.Equal(30m, Assert.Single((await finance.GetRunAsync(runId)).Payslips.Items).Reimbursements.Amount);

        // The claim is rejected after the run captured it (a mistake spotted late).
        var rejected = await finance.PostJsonAsync($"/api/v1/expenses/{claimId}/reject", new { reason = "Duplicate of a corporate-card charge" });

        var approve = await admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve");
        if (rejected.IsSuccessStatusCode)
        {
            // Paying a rejected claim would be the bug; the snapshot check must refuse instead.
            Assert.Equal(System.Net.HttpStatusCode.Conflict, approve.StatusCode);
        }
        else
        {
            // Manage may legitimately refuse to reject an approved claim; then approval must simply work.
            Assert.True(approve.IsSuccessStatusCode, await approve.Content.ReadAsStringAsync());
        }
    }

    private static (DateOnly Start, DateOnly End) TwoWorkingDaysInOneMonth(string country)
    {
        var start = ManageTestSupport.NextWorkingDay(country, ManageTestSupport.Today.AddDays(1));
        while (true)
        {
            var end = ManageTestSupport.NextWorkingDay(country, start.AddDays(1));
            if (end.Month == start.Month)
            {
                return (start, end);
            }

            start = ManageTestSupport.NextWorkingDay(country, new DateOnly(end.Year, end.Month, 1));
        }
    }
}
