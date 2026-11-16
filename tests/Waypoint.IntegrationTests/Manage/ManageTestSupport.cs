using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using AngleSharp.Html.Dom;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Identity;
using Waypoint.Domain.TimeOff;
using Waypoint.Infrastructure.Manage;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.Manage;

internal static class ManageTestSupport
{
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    /// <summary>
    /// A run of <paramref name="workingDays"/> working days starting at least <paramref name="offsetDays"/> from today,
    /// kept inside one calendar year. The application reads the real clock, so tests derive their dates from it
    /// instead of hard-coding them — they must pass on 30 December as well as in June.
    /// </summary>
    public static (DateOnly Start, DateOnly End) LeaveDates(string country, int workingDays, int offsetDays = 7)
    {
        var start = NextWorkingDay(country, Today.AddDays(offsetDays));
        while (true)
        {
            var end = start;
            for (var counted = 1; counted < workingDays;)
            {
                end = end.AddDays(1);
                if (LeaveCalculator.IsWorkingDay(country, end))
                {
                    counted++;
                }
            }

            if (end.Year == start.Year)
            {
                return (start, end);
            }

            start = NextWorkingDay(country, new DateOnly(start.Year + 1, 1, 1));
        }
    }

    public static DateOnly NextWorkingDay(string country, DateOnly from)
    {
        while (!LeaveCalculator.IsWorkingDay(country, from))
        {
            from = from.AddDays(1);
        }

        return from;
    }

    /// <summary>Delivers worker.activated (which grants this year's leave) and opens next year too, so date helpers may land in either.</summary>
    public static async Task OpenLeaveYearsAsync(this WaypointFactory factory, TestOrg org)
    {
        await factory.DispatchOutboxAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        (await hr.PostAsync($"/api/v1/time-off/years/{Today.Year}/open", null)).EnsureSuccessStatusCode();
        (await hr.PostAsync($"/api/v1/time-off/years/{Today.Year + 1}/open", null)).EnsureSuccessStatusCode();
    }

    /// <summary>For ARRANGE steps: fails the test at once if the call did not succeed, instead of letting a later assertion fail mysteriously.</summary>
    public static async Task OkAsync(this Task<HttpResponseMessage> pending)
    {
        var response = await pending;
        Assert.True(response.IsSuccessStatusCode, $"Arrange step failed with {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    public static async Task<Guid> CreatedIdAsync(this HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"Expected 201, got {(int)response.StatusCode}: {body}");
        return System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
    }

    public static async Task<System.Text.Json.JsonElement> ProblemAsync(this HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {body}");
        return System.Text.Json.JsonDocument.Parse(body).RootElement;
    }

    /// <summary>Like <see cref="HttpHelpers.PostFormAsync"/>, but as multipart/form-data with one file — how a browser posts a form that has a file input.</summary>
    public static async Task<HttpResponseMessage> PostMultipartFormAsync(this HttpClient client, string pageUrl, string formName, Dictionary<string, string> fields, string fileField, string fileName, string contentType, byte[] bytes)
    {
        var document = await client.GetPageAsync(pageUrl);
        var form = document.Forms.FirstOrDefault(f => f.QuerySelector($"input[name='_handler'][value='{formName}']") is not null)
            ?? throw new Xunit.Sdk.XunitException($"No form named '{formName}' on {pageUrl}.");
        Assert.Equal("multipart/form-data", form.GetAttribute("enctype"));
        var content = new MultipartFormDataContent();
        foreach (var hidden in form.QuerySelectorAll("input[type='hidden']").OfType<IHtmlInputElement>())
        {
            content.Add(new StringContent(hidden.Value), hidden.Name!);
        }

        foreach (var (name, value) in fields)
        {
            content.Add(new StringContent(value), name);
        }

        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(file, fileField, fileName);
        return await client.PostAsync(pageUrl, content);
    }

    /// <summary>A login that is a Waypoint platform administrator, with a membership in a fresh organization whose name sorts first.</summary>
    public static async Task<(TestUser User, Guid OrganizationId, string OrganizationName)> CreatePlatformAdminAsync(this WaypointFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var organization = Organization.Create($"AAA Ops {tag}", "US", "USD");
        var user = User.Create($"ops-{tag}@example.test", $"Ops {tag}", scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(WaypointFactory.Password), isPlatformAdmin: true);
        db.Set<Organization>().Add(organization);
        db.Set<User>().Add(user);
        db.Set<Membership>().Add(Membership.Create(user.Id, organization.Id, OrgRole.Admin));
        await db.SaveChangesAsync();
        return (new TestUser(user.Id, user.Email, OrgRole.Admin, null), organization.Id, organization.Name);
    }
}

/// <summary>
/// Plays the part of the Pay module, which is not in this worktree: ask every registered provider for inputs, then —
/// when the "run" is finalised — tell every provider which inputs were included, inside one transaction.
/// </summary>
internal static class FakePayroll
{
    public static async Task<IReadOnlyList<PayrollInput>> CollectAsync(IServiceProvider services, IReadOnlyCollection<Guid> workerIds, DateOnly periodStart, DateOnly periodEnd)
    {
        var inputs = new List<PayrollInput>();
        foreach (var provider in services.GetServices<IPayrollInputProvider>())
        {
            inputs.AddRange(await provider.GetInputsAsync(workerIds, periodStart, periodEnd, CancellationToken.None));
        }

        return inputs;
    }

    public static async Task FinaliseAsync(IServiceProvider services, IReadOnlyCollection<PayrollInput> inputs, Guid payrollRunId)
    {
        var db = services.GetRequiredService<IAppDb>();
        await db.InTransactionAsync(async () =>
        {
            foreach (var provider in services.GetServices<IPayrollInputProvider>())
            {
                await provider.MarkIncludedAsync(inputs, payrollRunId, CancellationToken.None);
            }

            return await db.SaveChangesAsync();
        });
    }

    public static (DateOnly Start, DateOnly End) Month(DateOnly anyDay)
    {
        var first = new DateOnly(anyDay.Year, anyDay.Month, 1);
        return (first, first.AddMonths(1).AddDays(-1));
    }
}

public sealed record ReceivedWebhook(string Path, IReadOnlyDictionary<string, string> Headers, string Body);

/// <summary>A real HTTP server on 127.0.0.1 standing in for a customer's endpoint. Nothing in these tests leaves the machine.</summary>
public sealed class WebhookListener : IAsyncDisposable
{
    private readonly WebApplication _app;

    private WebhookListener(WebApplication app, string baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    public string BaseUrl { get; }

    public ConcurrentQueue<ReceivedWebhook> Received { get; } = new();

    /// <summary>What the endpoint does after recording the request. Defaults to answering 200 "ok".</summary>
    public Func<HttpContext, Task> Respond { get; set; } = context => context.Response.WriteAsync("ok");

    public static async Task<WebhookListener> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        WebhookListener? listener = null;
        app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            listener!.Received.Enqueue(new ReceivedWebhook(context.Request.Path, context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), body));
            await listener.Respond(context);
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        listener = new WebhookListener(app, address.TrimEnd('/'));
        return listener;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>
/// The sender's transport for tests: loopback targets go through the REAL guarded transport (with loopback allowed,
/// as in Development); anything else is refused without touching the network, so a stray pending delivery from
/// another test can never cause a DNS lookup or an outbound call.
/// </summary>
internal sealed class LoopbackOnlyTransport(TimeSpan? timeout = null) : IWebhookTransport, IDisposable
{
    private readonly GuardedWebhookTransport _inner = new(new WebhookTransportSettings(timeout ?? TimeSpan.FromSeconds(10), 64 * 1024, AllowInsecureLoopback: true));

    public Task<WebhookResponse> SendAsync(WebhookRequest request, CancellationToken ct) =>
        Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) && uri.Host == "127.0.0.1"
            ? _inner.SendAsync(request, ct)
            : Task.FromResult(new WebhookResponse(null, "Blocked by the test transport: not a loopback target.", null, 0));

    public void Dispose() => _inner.Dispose();

    public static WebhookSender SenderFor(WaypointFactory factory, IWebhookTransport transport) =>
        new(factory.Services.GetRequiredService<IServiceScopeFactory>(), transport, TimeProvider.System, NullLogger<WebhookSender>.Instance);
}
