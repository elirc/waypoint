using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AngleSharp.Html.Dom;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.People;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.People;

public sealed record Hire(Guid WorkerId, Guid ContractId, string Email, string FullName);

/// <summary>Arrange helpers for People tests. They go through the real HTTP surface wherever a test is not specifically about the database.</summary>
internal static class PeopleSupport
{
    public static readonly byte[] Pdf = "%PDF-1.4\n% test document\n%%EOF\n"u8.ToArray();

    /// <summary>The business date the application uses (UTC).</summary>
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    public static string Iso(this DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Creates a hire through the API: a Draft worker with a draft agreement.</summary>
    public static async Task<Hire> HireAsync(this HttpClient staff, string country = "DE", decimal salary = 60_000m, WorkerType type = WorkerType.EorEmployee, Guid? managerWorkerId = null, string? email = null, DateOnly? startDate = null, string firstName = "Nora")
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var lastName = $"Hire{tag}";
        email ??= $"hire-{tag}@example.test";
        var response = await staff.PostJsonAsync("/api/v1/workers", new
        {
            type,
            countryCode = country,
            firstName,
            lastName,
            email,
            jobTitle = "Engineer",
            department = "Engineering",
            managerWorkerId,
            compensationAmount = salary,
            compensationCurrency = type == WorkerType.Contractor ? "USD" : null,
            payBasis = type == WorkerType.Contractor ? "Monthly" : null,
            startDate = (startDate ?? Today.AddDays(30)).Iso(),
            scopeOfWork = type == WorkerType.Contractor ? "Design services" : null,
        });
        var created = await response.ReadJsonAsync<HireCreated>();
        return new Hire(created.WorkerId, created.ContractId, email, $"{firstName} {lastName}");
    }

    /// <summary>Starts onboarding through the API and returns the single-use invitation path.</summary>
    public static async Task<string> StartOnboardingAsync(this HttpClient staff, Guid workerId)
    {
        var started = await (await staff.PostAsync($"/api/v1/workers/{workerId}/onboarding", null)).ReadJsonAsync<OnboardingStarted>();
        return started.InvitationPath ?? throw new Xunit.Sdk.XunitException("Expected an invitation link.");
    }

    /// <summary>Accepts a worker invitation and returns the signed-in worker client.</summary>
    public static async Task<HttpClient> AcceptInvitationAsync(this WaypointFactory factory, string invitationPath)
    {
        var client = factory.NewClient();
        await client.PostFormExpectingRedirectAsync(invitationPath, "accept", new() { ["Input.Password"] = WaypointFactory.Password });
        return client;
    }

    /// <summary>Hire → start onboarding → worker accepts the invitation. Returns the hire and the worker's client.</summary>
    public static async Task<(Hire Hire, HttpClient Worker)> HireAndInviteAsync(this WaypointFactory factory, HttpClient hr, string country = "DE", decimal salary = 60_000m, WorkerType type = WorkerType.EorEmployee, DateOnly? startDate = null)
    {
        var hire = await hr.HireAsync(country, salary, type, startDate: startDate);
        var worker = await factory.AcceptInvitationAsync(await hr.StartOnboardingAsync(hire.WorkerId));
        return (hire, worker);
    }

    /// <summary>Submits a multipart form (file upload) the way a browser would, carrying the page's hidden fields.</summary>
    public static async Task<HttpResponseMessage> PostFileAsync(this HttpClient client, string pageUrl, string formName, byte[] content, string fileName, string contentType, Dictionary<string, string>? fields = null)
    {
        var document = await client.GetPageAsync(pageUrl);
        var form = document.Forms.FirstOrDefault(f => f.QuerySelector($"input[name='_handler'][value='{formName}']") is not null)
            ?? throw new Xunit.Sdk.XunitException($"No form named '{formName}' on {pageUrl}.");
        Assert.Equal("multipart/form-data", form.GetAttribute("enctype"));

        var body = new MultipartFormDataContent();
        foreach (var hidden in form.QuerySelectorAll("input[type='hidden']").OfType<IHtmlInputElement>())
        {
            body.Add(new StringContent(hidden.Value), hidden.Name!);
        }

        foreach (var (name, value) in fields ?? [])
        {
            body.Add(new StringContent(value), name);
        }

        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        body.Add(file, "file", fileName);
        return await client.PostAsync(pageUrl, body);
    }

    public static async Task<JsonElement> GetJsonAsync(this HttpClient client, string url) =>
        await (await client.GetAsync(url)).ReadJsonAsync<JsonElement>();

    public static async Task<string[]> ErrorsAsync(this HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // a failed form post re-renders the page
        var page = await response.ReadPageAsync();
        return page.QuerySelectorAll(".alert-danger, .field-error").Select(e => e.TextContent.Trim()).ToArray();
    }

    public static async Task<string[]> ProblemFieldsAsync(this HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return problem.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
    }

    public static Task<T> DbAsync<T>(this WaypointFactory factory, TestOrg org, Func<AppDbContext, Task<T>> query) =>
        factory.InOrgAsync(org.OrganizationId, sp => query(sp.GetRequiredService<AppDbContext>()));

    public static Task<Worker> WorkerAsync(this WaypointFactory factory, TestOrg org, Guid workerId) =>
        factory.DbAsync(org, db => db.Set<Worker>().AsNoTracking().SingleAsync(w => w.Id == workerId));

    public static Task<Contract> ContractAsync(this WaypointFactory factory, TestOrg org, Guid workerId) =>
        factory.DbAsync(org, db => db.Set<Contract>().AsNoTracking().SingleAsync(c => c.WorkerId == workerId));

    /// <summary>Runs the People daily jobs for one organization as the system (no signed-in user), on a date of the test's choosing.</summary>
    public static Task<PeopleJobsResult> RunJobsAsync(this WaypointFactory factory, TestOrg org, DateOnly today) =>
        factory.InOrgAsync(org.OrganizationId, sp => sp.GetRequiredService<RunPeopleJobs>().Handle(today, CancellationToken.None));

    public static async Task<List<string>> EventsAsync(this WaypointFactory factory, TestOrg org)
    {
        await factory.DispatchOutboxAsync();
        return factory.DeliveredEvents.Where(e => e.OrganizationId == org.OrganizationId).Select(e => e.EventType).ToList();
    }

    /// <summary>
    /// Drives a hired worker all the way to Active through the real pages: details, bank, documents (uploaded by the
    /// worker, approved by HR), signature and countersignature. Used as the starting point of lifecycle tests.
    /// </summary>
    public static async Task<(Hire Hire, HttpClient Worker)> ActiveHireAsync(this WaypointFactory factory, TestOrg org, HttpClient hr, string country = "DE", decimal salary = 60_000m, WorkerType type = WorkerType.EorEmployee, DateOnly? startDate = null)
    {
        var (hire, worker) = await factory.HireAndInviteAsync(hr, country, salary, type, startDate);
        await worker.CompleteSelfServiceAsync(hire);
        await factory.ApproveAllDocumentsAsync(org, hr, hire.WorkerId);
        await hr.CountersignAsync(org, hire.ContractId);
        var activated = await hr.PostAsync($"/api/v1/workers/{hire.WorkerId}/activate", null);
        Assert.True(activated.StatusCode == HttpStatusCode.NoContent, $"Activation failed: {await activated.Content.ReadAsStringAsync()}");
        return (hire, worker);
    }

    public static async Task CompleteSelfServiceAsync(this HttpClient worker, Hire hire, string iban = "DE89370400440532013000")
    {
        await worker.PostFormExpectingRedirectAsync("/me/profile?tab=details", "details", new()
        {
            ["Details.Phone"] = "+49 30 901820", ["Details.DateOfBirth"] = "1991-11-02", ["Details.Nationality"] = "German", ["Details.HomeAddress"] = "Kastanienallee 12, 10435 Berlin",
        });
        await worker.PostFormExpectingRedirectAsync("/me/profile?tab=bank", "bank", new()
        {
            ["Bank.AccountHolderName"] = hire.FullName, ["Bank.BankName"] = "Commerzbank", ["Bank.BankCountryCode"] = "DE", ["Bank.Currency"] = "EUR", ["Bank.AccountNumber"] = iban, ["Bank.RoutingCode"] = "COBADEFFXXX",
        });

        var documents = await worker.GetPageAsync("/me/profile?tab=documents");
        var uploadForms = documents.QuerySelectorAll("input[name='_handler']").Select(i => i.GetAttribute("value")!).Where(v => v.StartsWith("upload-", StringComparison.Ordinal)).ToList();
        foreach (var form in uploadForms)
        {
            var uploaded = await worker.PostFileAsync("/me/profile?tab=documents", form, Pdf, "document.pdf", "application/pdf", new() { ["Upload.ExpiresOn"] = Today.AddYears(2).Iso() });
            Assert.True(uploaded.StatusCode == HttpStatusCode.Found, $"Upload {form} failed: {string.Join(" | ", uploaded.StatusCode == HttpStatusCode.OK ? await uploaded.ErrorsAsync() : [])}");
        }

        await worker.SignAsync(hire.FullName);
    }

    public static async Task SignAsync(this HttpClient worker, string fullName)
    {
        var page = await worker.GetPageAsync("/me/profile?tab=contract");
        Assert.True(page.QuerySelector("input[name='Sign.ContentHash']") is not null, "No agreement is waiting for this worker's signature.");
        // The hidden content hash is carried over by PostFormAsync, exactly as a browser would send it.
        await worker.PostFormExpectingRedirectAsync("/me/profile?tab=contract", "sign", new() { ["Sign.Agreed"] = "true", ["Sign.TypedName"] = fullName });
    }

    public static async Task CountersignAsync(this HttpClient staff, TestOrg org, Guid contractId, TestUser? signer = null)
    {
        var name = $"{(signer ?? org.Hr).Role} {org.Name["Test Org ".Length..]}"; // the display name CreateOrgAsync gives each login
        await staff.PostFormExpectingRedirectAsync($"/contracts/{contractId}", "countersign", new() { ["Sign.TypedName"] = name });
    }

    public static async Task ApproveAllDocumentsAsync(this WaypointFactory factory, TestOrg org, HttpClient reviewer, Guid workerId)
    {
        var pending = await factory.DbAsync(org, db => db.Set<WorkerDocument>().Where(d => d.WorkerId == workerId && d.Status == DocumentStatus.PendingReview).Select(d => d.Id).ToListAsync());
        foreach (var id in pending)
        {
            await reviewer.PostFormExpectingRedirectAsync($"/people/{workerId}?tab=documents", $"approve-{id}", new() { ["Review.ExpiresOn"] = Today.AddYears(2).Iso() });
        }
    }
}
