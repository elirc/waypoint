using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Identity;
using Waypoint.Domain.Identity;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Manage;
using Waypoint.IntegrationTests.Pay;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.CrossModule;

/// <summary>
/// One regression test per finding of the independent review (journal chapter 91). Each was a real, reachable
/// defect; each test failed against the code as it stood before its fix.
/// </summary>
[Collection("app")]
public sealed class ReviewFindingTests(WaypointFactory factory)
{
    [Fact]
    public async Task F1_a_worker_invitation_cannot_hijack_a_workers_identity()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var linked = await factory.AddWorkerAsync(org); // already has a portal login
        var unlinked = await factory.AddWorkerAsync(org, withLogin: false);

        // An address HR controls, for a worker who has a login: refused.
        var hijack = await hr.PostJsonAsync("/api/v1/team/invitations", new { email = $"hr-{Guid.NewGuid():N}@evil.test", fullName = "Not Lukas", role = "Worker", workerId = linked.WorkerId });
        Assert.Equal(HttpStatusCode.BadRequest, hijack.StatusCode);

        // Even at the worker's own address, a worker who already has a login cannot be given a second one.
        var second = await hr.PostJsonAsync("/api/v1/team/invitations", new { email = linked.Email, fullName = linked.FullName, role = "Worker", workerId = linked.WorkerId });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

        // A worker without a login can only be invited at the address on their record.
        var wrongAddress = await hr.PostJsonAsync("/api/v1/team/invitations", new { email = $"x-{Guid.NewGuid():N}@evil.test", fullName = "X", role = "Worker", workerId = unlinked.WorkerId });
        Assert.Equal(HttpStatusCode.BadRequest, wrongAddress.StatusCode);
        var right = await hr.PostJsonAsync("/api/v1/team/invitations", new { email = unlinked.Email, fullName = unlinked.FullName, role = "Worker", workerId = unlinked.WorkerId });
        Assert.Equal(HttpStatusCode.Created, right.StatusCode);
    }

    [Fact]
    public async Task F2_the_client_cannot_fund_its_own_payroll_or_credit_away_its_invoice()
    {
        var org = await factory.CreateOrgAsync();
        await factory.AddWorkerAsync(org);
        var finance = await factory.ClientForAsync(org.Finance);
        var owner = await factory.ClientForAsync(org.Owner);
        var today = ManageTestSupport.Today;
        var approval = await PayApi.ApprovedRunAsync(finance, await factory.ClientForAsync(org.Admin), "DE", today.Year, today.Month);
        var invoice = $"/api/v1/invoices/{approval.ClientInvoiceId}";

        var fakePayment = new { amount = 1_000_000m, receivedOn = today, reference = "trust me" };
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostJsonAsync($"{invoice}/payments", fakePayment)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostJsonAsync($"{invoice}/payments", fakePayment)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostJsonAsync($"{invoice}/credit-notes", new { amount = 1m, reason = "Discount" })).StatusCode);
        // Payout therefore stays blocked until Waypoint records a real payment.
        Assert.Equal(HttpStatusCode.Conflict, (await finance.PostAsync($"/api/v1/payroll-runs/{approval.RunId}/pay", null)).StatusCode);

        // Waypoint operations records the real payment (the full outstanding amount), which releases payout.
        var ops = await factory.ClientForAsync(org.Operator);
        var outstanding = (await ops.GetInvoiceAsync(approval.ClientInvoiceId)).Outstanding.Amount;
        await PayApi.Ok(ops.PostJsonAsync($"{invoice}/payments", new { amount = outstanding, receivedOn = today, reference = "WIRE-REAL" }));
        Assert.True((await finance.PostAsync($"/api/v1/payroll-runs/{approval.RunId}/pay", null)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task F4_changing_a_password_invalidates_every_other_session()
    {
        var org = await factory.CreateOrgAsync();
        var (membershipId, stampBefore) = await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var m = await sp.GetRequiredService<AppDbContext>().Set<Membership>().SingleAsync(x => x.UserId == org.Hr.UserId);
            return (m.Id, m.SecurityStamp);
        });

        var hr = await factory.ClientForAsync(org.Hr);
        await hr.PostFormExpectingRedirectAsync("/account", "change-password", new() { ["Input.CurrentPassword"] = WaypointFactory.Password, ["Input.NewPassword"] = "a-brand-new-password-2" });

        await using var scope = factory.Services.CreateAsyncScope();
        var validator = scope.ServiceProvider.GetRequiredService<SessionValidator>();
        Assert.False(await validator.IsCurrentAsync(membershipId, stampBefore, false, CancellationToken.None)); // a stolen cookie dies
        Assert.Equal(HttpStatusCode.OK, (await hr.GetAsync("/dashboard")).StatusCode); // the device that changed it stays signed in
    }

    [Fact]
    public async Task Staff_cannot_change_their_own_pay_or_leave_balance()
    {
        var org = await factory.CreateOrgAsync();
        var hrWorker = await factory.AddWorkerAsync(org, withLogin: false);
        var hrUser = await factory.LinkStaffToWorkerAsync(org, org.Hr, hrWorker.WorkerId);
        var hr = await factory.ClientForAsync(hrUser);

        var raise = await hr.PostJsonAsync($"/api/v1/workers/{hrWorker.WorkerId}/compensation",
            new { amount = 600_000m, currency = "EUR", payBasis = "Annual", effectiveFrom = ManageTestSupport.Today, reason = "Well deserved" });
        Assert.Equal(HttpStatusCode.Forbidden, raise.StatusCode);

        await factory.OpenLeaveYearsAsync(org);
        var extraLeave = await hr.PostJsonAsync("/api/v1/time-off/adjustments",
            new { workerId = hrWorker.WorkerId, type = "Annual", year = ManageTestSupport.Today.Year, days = 30m, reason = "Bonus holiday" });
        Assert.Equal(HttpStatusCode.Forbidden, extraLeave.StatusCode);
    }
}
