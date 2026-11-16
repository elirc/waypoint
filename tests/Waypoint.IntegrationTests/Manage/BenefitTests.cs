using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Benefits;
using Waypoint.Domain.Common;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;
using static Waypoint.IntegrationTests.Manage.ManageTestSupport;

namespace Waypoint.IntegrationTests.Manage;

[Collection("app")]
public sealed class BenefitTests(WaypointFactory factory)
{
    private static object Plan(string country = "DE", decimal employer = 180m, decimal employee = 45m, string eligibility = "EmployeesOnly", DateOnly? opens = null, DateOnly? closes = null, string name = "Private health top-up") =>
        new { name, kind = "Health", countryCode = country, provider = "Nordlicht", description = "Dental and vision", employerMonthlyCost = employer, employeeMonthlyContribution = employee, eligibility, enrollmentOpensOn = opens, enrollmentClosesOn = closes };

    private async Task<Guid> CreatePlanAsync(TestOrg org, object plan) =>
        await (await (await factory.ClientForAsync(org.Hr)).PostJsonAsync("/api/v1/benefits/plans", plan)).CreatedIdAsync();

    private Task<List<BenefitEnrollment>> EnrollmentsAsync(TestOrg org, Guid workerId) => factory.InOrgAsync(org.OrganizationId, sp =>
        sp.GetRequiredService<AppDbContext>().Set<BenefitEnrollment>().Where(e => e.WorkerId == workerId).ToListAsync());

    [Fact]
    public async Task Hr_adds_a_plan_on_the_page_and_an_eligible_worker_enrolls_from_the_portal()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        var elsewhere = await factory.AddWorkerAsync(org, country: "GB");
        var hr = await factory.ClientForAsync(org.Hr);

        var location = await hr.PostFormExpectingRedirectAsync("/benefits", "save-plan", new()
        {
            ["Input.Name"] = "Private health top-up", ["Input.Kind"] = "Health", ["Input.CountryCode"] = "DE", ["Input.EmployerMonthlyCost"] = "180",
            ["Input.EmployeeMonthlyContribution"] = "45", ["Input.Eligibility"] = "EmployeesOnly", ["Input.NewHireWindowDays"] = "30", ["Input.Description"] = "Dental and vision",
        });
        Assert.StartsWith("/benefits?plan=", location);
        var planId = Guid.Parse(location["/benefits?plan=".Length..]);
        Assert.Contains("Private health top-up", (await hr.GetPageAsync("/benefits")).Text());

        var me = await factory.ClientForAsync(worker.Login!);
        var portal = await me.GetPageAsync("/me/benefits");
        Assert.Contains("Private health top-up", portal.Text());
        Assert.Contains("45.00 EUR a month", portal.Text());
        await me.PostFormExpectingRedirectAsync("/me/benefits", $"enroll-{planId}", []);

        var enrollment = Assert.Single(await EnrollmentsAsync(org, worker.WorkerId));
        Assert.Equal(EnrollmentStatus.Enrolled, enrollment.Status);
        Assert.Equal(new DateOnly(Today.Year, Today.Month, 1).AddMonths(1), enrollment.EffectiveFrom); // cover starts on the first of next month
        Assert.Equal(new Money(45m, "EUR"), enrollment.EmployeeMonthlyContribution);
        Assert.Contains(worker.FullName, (await hr.GetPageAsync($"/benefits?plan={planId}")).Text());
        Assert.Contains("Benefit enrollments", (await hr.GetPageAsync("/dashboard")).Text());

        // Someone working in another country never sees the plan and cannot enroll by guessing its id.
        var elsewhereClient = await factory.ClientForAsync(elsewhere.Login!);
        Assert.DoesNotContain("Private health top-up", (await elsewhereClient.GetPageAsync("/me/benefits")).Text());
        await (await elsewhereClient.PostAsync($"/api/v1/benefits/plans/{planId}/enroll", null)).ProblemAsync(HttpStatusCode.Conflict);
        // Enrolling twice is a conflict, not a second row.
        await (await me.PostAsync($"/api/v1/benefits/plans/{planId}/enroll", null)).ProblemAsync(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Plan_validation_reports_fields_and_respects_zero_decimal_currencies()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);

        var problem = await (await hr.PostJsonAsync("/api/v1/benefits/plans", new { name = "", kind = "Health", countryCode = "ZZ", employerMonthlyCost = -1, employeeMonthlyContribution = (decimal?)null, eligibility = "Everyone", enrollmentOpensOn = Today }))
            .ProblemAsync(HttpStatusCode.BadRequest);
        var errors = problem.GetProperty("errors");
        Assert.All(new[] { "name", "countryCode", "employerMonthlyCost", "employeeMonthlyContribution", "enrollmentClosesOn" }, key => Assert.True(errors.TryGetProperty(key, out _), key));

        var yen = await (await hr.PostJsonAsync("/api/v1/benefits/plans", Plan("JP", 10_000.5m, 0m))).ProblemAsync(HttpStatusCode.BadRequest);
        Assert.Contains("JPY amounts have 0 decimal places", yen.GetProperty("errors").GetProperty("employerMonthlyCost")[0].GetString());

        // Finance may not manage benefits; the page and the API agree.
        var finance = await factory.ClientForAsync(org.Finance);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostJsonAsync("/api/v1/benefits/plans", Plan())).StatusCode);
        Assert.StartsWith("/forbidden", (await finance.GetAsync("/benefits")).RedirectPath());
    }

    [Fact]
    public async Task Eligibility_and_enrollment_windows_are_enforced_for_workers_while_hr_can_enroll_outside_the_window()
    {
        var org = await factory.CreateOrgAsync();
        var veteran = await factory.AddWorkerAsync(org, country: "DE");
        var newHire = await factory.AddWorkerAsync(org, country: "DE", startDate: Today.AddDays(-5));
        var contractor = await factory.AddWorkerAsync(org, type: WorkerType.Contractor, country: "DE", currency: "EUR");
        var closedPlan = await CreatePlanAsync(org, Plan(opens: Today.AddDays(-60), closes: Today.AddDays(-30), name: "Company pension"));

        var veteranClient = await factory.ClientForAsync(veteran.Login!);
        var closed = await (await veteranClient.PostAsync($"/api/v1/benefits/plans/{closedPlan}/enroll", null)).ProblemAsync(HttpStatusCode.Conflict);
        Assert.Contains("Enrollment closed on", closed.GetProperty("detail").GetString());
        var portal = await veteranClient.GetPageAsync("/me/benefits");
        Assert.Contains("Closed", portal.Text());
        Assert.Null(portal.QuerySelector($"input[name='_handler'][value='enroll-{closedPlan}']"));

        // Within 30 days of starting, the window does not apply.
        Assert.Equal(HttpStatusCode.Created, (await (await factory.ClientForAsync(newHire.Login!)).PostAsync($"/api/v1/benefits/plans/{closedPlan}/enroll", null)).StatusCode);
        // Employees-only plan: a contractor in the same country is refused.
        await (await (await factory.ClientForAsync(contractor.Login!)).PostAsync($"/api/v1/benefits/plans/{closedPlan}/enroll", null)).ProblemAsync(HttpStatusCode.Conflict);

        // HR handles the exception (a qualifying life event) from the plan page…
        var hr = await factory.ClientForAsync(org.Hr);
        await hr.PostFormExpectingRedirectAsync($"/benefits?plan={closedPlan}", "enroll-worker", new() { ["Enroll.WorkerId"] = veteran.WorkerId.ToString() });
        Assert.Equal(EnrollmentStatus.Enrolled, Assert.Single(await EnrollmentsAsync(org, veteran.WorkerId)).Status);
        // …but cannot enroll someone the plan does not cover.
        await (await hr.PostJsonAsync($"/api/v1/benefits/plans/{closedPlan}/enroll", new { workerId = contractor.WorkerId })).ProblemAsync(HttpStatusCode.Conflict);

        // Archiving stops new enrollments and keeps existing ones.
        await hr.PostFormExpectingRedirectAsync($"/benefits?plan={closedPlan}", "archive", []);
        await (await hr.PostJsonAsync($"/api/v1/benefits/plans/{closedPlan}/enroll", new { workerId = newHire.WorkerId })).ProblemAsync(HttpStatusCode.Conflict);
        Assert.Equal(EnrollmentStatus.Enrolled, Assert.Single(await EnrollmentsAsync(org, veteran.WorkerId)).Status);
    }

    [Fact]
    public async Task Worker_can_decline_then_enroll_then_opt_out()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        var planId = await CreatePlanAsync(org, Plan());
        var me = await factory.ClientForAsync(worker.Login!);

        await me.PostFormExpectingRedirectAsync("/me/benefits", $"waive-{planId}", []);
        Assert.Equal(EnrollmentStatus.Waived, Assert.Single(await EnrollmentsAsync(org, worker.WorkerId)).Status);
        Assert.Contains("Declined", (await me.GetPageAsync("/me/benefits")).Text());

        await me.PostFormExpectingRedirectAsync("/me/benefits", $"enroll-{planId}", []);
        var enrolled = Assert.Single(await EnrollmentsAsync(org, worker.WorkerId)); // the waiver was replaced, not kept beside it
        Assert.Equal(EnrollmentStatus.Enrolled, enrolled.Status);

        await me.PostFormExpectingRedirectAsync("/me/benefits", $"opt-out-{enrolled.Id}", []);
        var ended = Assert.Single(await EnrollmentsAsync(org, worker.WorkerId));
        Assert.Equal(EnrollmentStatus.Ended, ended.Status);
        Assert.Equal(ended.EffectiveFrom!.Value.AddDays(-1), ended.EffectiveTo); // opted out before cover began: no covered month at all
        Assert.Contains("Past cover", (await me.GetPageAsync("/me/benefits")).Text());

        // Nobody else can end it, and another organization cannot even see the plan.
        var other = await factory.AddWorkerAsync(org, country: "DE");
        var again = await (await me.PostAsync($"/api/v1/benefits/plans/{planId}/enroll", null)).CreatedIdAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await (await factory.ClientForAsync(other.Login!)).PostAsync($"/api/v1/benefits/enrollments/{again}/end", null)).StatusCode);
        var b = await factory.CreateOrgAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await (await factory.ClientForAsync(b.Hr)).GetAsync($"/api/v1/benefits/plans/{planId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await (await factory.ClientForAsync(b.Hr)).PostAsync($"/api/v1/benefits/enrollments/{again}/end", null)).StatusCode);
    }

    [Fact]
    public async Task Contributions_reach_payroll_once_per_enrolled_month_and_stop_when_cover_ends()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE", withLogin: false);
        var freeRider = await factory.AddWorkerAsync(org, country: "DE", withLogin: false);
        // Enrolled on 20 January 2026 → cover (and contributions) from 1 February 2026.
        var enrollmentId = await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var paid = BenefitPlan.Create(org.OrganizationId, "Health", BenefitKind.Health, "DE", null, null, 180m, 45m, BenefitEligibility.EmployeesOnly, null, null);
            var free = BenefitPlan.Create(org.OrganizationId, "Wellness", BenefitKind.Wellness, "DE", null, null, 30m, 0m, BenefitEligibility.EmployeesOnly, null, null);
            var enrollment = BenefitEnrollment.Enroll(paid, worker.WorkerId, new DateOnly(2026, 1, 20), DateTimeOffset.UtcNow);
            db.Set<BenefitPlan>().AddRange(paid, free);
            db.Set<BenefitEnrollment>().AddRange(enrollment, BenefitEnrollment.Enroll(free, freeRider.WorkerId, new DateOnly(2026, 1, 20), DateTimeOffset.UtcNow),
                BenefitEnrollment.Waive(paid, freeRider.WorkerId, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            return enrollment.Id;
        });
        Guid[] workers = [worker.WorkerId, freeRider.WorkerId];
        Task<IReadOnlyList<PayrollInput>> Collect(int month) => factory.InOrgAsync(org.OrganizationId, sp =>
            FakePayroll.CollectAsync(sp, workers, new DateOnly(2026, month, 1), new DateOnly(2026, month, 1).AddMonths(1).AddDays(-1)));

        Assert.Empty(await Collect(1)); // cover has not started
        var february = await Collect(2);
        var input = Assert.Single(february); // the zero-contribution plan and the waiver produce nothing
        Assert.Equal((worker.WorkerId, PayrollInputKind.Deduction, new Money(45m, "EUR"), "benefit_contribution"), (input.WorkerId, input.Kind, input.Amount, input.SourceType));
        Assert.Equal(BenefitContribution.IdFor(enrollmentId, new DateOnly(2026, 2, 1)), input.SourceId);
        Assert.Equal(2, (await Collect(3)).Count); // nothing finalised yet: March's run would catch February up

        var (run1, run2) = (Guid.NewGuid(), Guid.NewGuid());
        await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.FinaliseAsync(sp, february, run1));
        await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.FinaliseAsync(sp, february, run1)); // retry of the same run: no-op
        Assert.Empty(await Collect(2));
        var march = await Collect(3);
        Assert.Equal([BenefitContribution.IdFor(enrollmentId, new DateOnly(2026, 3, 1))], march.Select(i => i.SourceId)); // only the new month

        await Assert.ThrowsAnyAsync<Exception>(() => factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.FinaliseAsync(sp, february, run2))); // February twice = double deduction

        // Cover ends on 31 March: no contribution is ever due for April or later.
        await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            (await db.Set<BenefitEnrollment>().SingleAsync(e => e.Id == enrollmentId)).End(new DateOnly(2026, 3, 10), DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        });
        await factory.InOrgAsync(org.OrganizationId, sp => FakePayroll.FinaliseAsync(sp, march, run2));
        Assert.Empty(await Collect(4));
        Assert.Empty(await Collect(12));

        var rows = await factory.InOrgAsync(org.OrganizationId, sp => sp.GetRequiredService<AppDbContext>().Set<BenefitContribution>().OrderBy(c => c.Month).ToListAsync());
        Assert.Equal([(new DateOnly(2026, 2, 1), run1), (new DateOnly(2026, 3, 1), run2)], rows.Select(c => (c.Month, c.PayrollRunId)));
    }

    [Fact]
    public async Task Worker_dashboard_points_at_plans_that_are_open_to_them()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        await CreatePlanAsync(org, Plan());
        var me = await factory.ClientForAsync(worker.Login!);

        var home = await me.GetPageAsync("/me");
        Assert.Contains("Benefit plans you can enroll in", home.Text());
        var plans = await (await me.GetAsync("/api/v1/benefits/mine")).ReadJsonAsync<JsonElement>();
        Assert.Equal(1, plans.GetProperty("plans").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, plans.GetProperty("plans")[0].GetProperty("blocker").ValueKind);
    }
}
