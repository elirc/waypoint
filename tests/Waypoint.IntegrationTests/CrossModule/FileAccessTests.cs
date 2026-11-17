using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Domain.Expenses;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Manage;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.CrossModule;

/// <summary>
/// A people manager holds expenses.approve, but only for their direct reports. File downloads used to check the
/// permission alone, so a manager who learned another team's receipt id could download it (reported by the Manage
/// agent at handoff; fixed in DownloadFile during integration — journal chapter 90).
/// </summary>
[Collection("app")]
public sealed class FileAccessTests(WaypointFactory factory)
{
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj << /Type /Catalog >> endobj\n%%EOF\n");

    [Fact]
    public async Task A_people_manager_can_download_receipts_of_their_reports_only()
    {
        var org = await factory.CreateOrgAsync();
        var managerWorker = await factory.AddWorkerAsync(org, withLogin: false);
        var manager = await factory.LinkStaffToWorkerAsync(org, org.Manager, managerWorker.WorkerId);
        var report = await factory.AddWorkerAsync(org, managerWorkerId: managerWorker.WorkerId);
        var stranger = await factory.AddWorkerAsync(org);

        var reportFile = await UploadReceiptAsync(org, report);
        var strangerFile = await UploadReceiptAsync(org, stranger);
        var managerClient = await factory.ClientForAsync(manager);

        Assert.Equal(HttpStatusCode.OK, (await managerClient.GetAsync($"/files/{reportFile}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await managerClient.GetAsync($"/files/{strangerFile}")).StatusCode);
        // Finance is organization-wide and still sees both.
        var finance = await factory.ClientForAsync(org.Finance);
        Assert.Equal(HttpStatusCode.OK, (await finance.GetAsync($"/files/{strangerFile}")).StatusCode);
    }

    private async Task<Guid> UploadReceiptAsync(TestOrg org, TestWorker worker)
    {
        var client = await factory.ClientForAsync(worker.Login!);
        var fields = new Dictionary<string, string>
        {
            ["Input.Category"] = "Travel", ["Input.ExpenseDate"] = ManageTestSupport.Today.AddDays(-2).ToString("yyyy-MM-dd"),
            ["Input.Amount"] = "42.00", ["Input.Currency"] = "EUR", ["Input.Description"] = "Taxi to the airport",
        };
        var response = await client.PostMultipartFormAsync("/me/expenses", "claim", fields, "receipt", "taxi.pdf", "application/pdf", Pdf);
        Assert.Equal("/me/expenses", response.RedirectPath());
        return await factory.InOrgAsync(org.OrganizationId, async sp =>
            (await sp.GetRequiredService<AppDbContext>().Set<ExpenseClaim>().SingleAsync(c => c.WorkerId == worker.WorkerId)).ReceiptFileId!.Value);
    }
}
