using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Integrations;
using Waypoint.Domain.Integrations;
using Waypoint.Domain.Platform;
using Waypoint.Infrastructure.Manage;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.Manage;

[Collection("app")]
public sealed class WebhookTests(WaypointFactory factory)
{
    private const string Secret = "whsec_test-secret-for-integration-tests";

    /// <summary>Registers a subscription straight through the domain model, pointing at the in-test listener (the use case would refuse http://127.0.0.1 outside Development).</summary>
    private Task<Guid> SubscribeAsync(TestOrg org, string url, params string[] events) => factory.InOrgAsync(org.OrganizationId, async sp =>
    {
        var subscription = WebhookSubscription.Create(org.OrganizationId, url, "test endpoint", events, sp.GetRequiredService<ISecretProtector>().Protect(Secret), "ests");
        sp.GetRequiredService<AppDbContext>().Set<WebhookSubscription>().Add(subscription);
        await sp.GetRequiredService<AppDbContext>().SaveChangesAsync();
        return subscription.Id;
    });

    private Task<List<WebhookDelivery>> DeliveriesAsync(TestOrg org, Guid subscriptionId) => factory.InOrgAsync(org.OrganizationId, sp =>
        sp.GetRequiredService<AppDbContext>().Set<WebhookDelivery>().Where(d => d.SubscriptionId == subscriptionId).OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync());

    private Task<WebhookSubscription> SubscriptionAsync(TestOrg org, Guid id) => factory.InOrgAsync(org.OrganizationId, sp =>
        sp.GetRequiredService<AppDbContext>().Set<WebhookSubscription>().SingleAsync(s => s.Id == id));

    /// <summary>Queues <paramref name="count"/> test events through the real use case (as an admin pressing "Send test").</summary>
    private async Task QueueTestEventsAsync(TestOrg org, Guid subscriptionId, int count)
    {
        var admin = await factory.ClientForAsync(org.Admin);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"/api/v1/webhooks/{subscriptionId}/test", null)).StatusCode);
        }
    }

    [Fact]
    public async Task Creating_a_subscription_shows_the_secret_once_and_stores_only_ciphertext()
    {
        var org = await factory.CreateOrgAsync();
        var admin = await factory.ClientForAsync(org.Admin);

        var response = await admin.PostFormAsync("/settings/webhooks", "save-webhook", new()
        {
            ["Input.Url"] = "https://hooks.example.com/waypoint", ["Input.Description"] = "HRIS sync", ["Input.EventTypes"] = "worker.*\nleave_request.approved",
        });
        var page = await response.ReadPageAsync();
        var secret = page.QuerySelector(".copyable")!.TextContent.Trim();
        Assert.StartsWith("whsec_", secret);

        var stored = await factory.InOrgAsync(org.OrganizationId, sp => sp.GetRequiredService<AppDbContext>().Set<WebhookSubscription>().SingleAsync());
        Assert.DoesNotContain(secret, stored.SecretCiphertext);
        Assert.Equal(secret[^4..], stored.SecretHint);
        Assert.Equal("leave_request.approved,worker.*", stored.EventTypes);
        Assert.Equal(secret, await factory.InOrgAsync(org.OrganizationId, sp => Task.FromResult(sp.GetRequiredService<ISecretProtector>().Unprotect(stored.SecretCiphertext))));

        // Afterwards only the hint is ever shown — on the page and through the API.
        var later = await admin.GetPageAsync("/settings/webhooks");
        Assert.DoesNotContain(secret, later.Text());
        Assert.Contains($"whsec_…{secret[^4..]}", later.Text());
        Assert.DoesNotContain(secret, await (await admin.GetAsync("/api/v1/webhooks")).Content.ReadAsStringAsync());

        // Rotating issues a different secret, again shown once.
        var rotated = (await (await admin.PostFormAsync("/settings/webhooks", $"rotate-{stored.Id}", [])).ReadPageAsync()).QuerySelector(".copyable")!.TextContent.Trim();
        Assert.NotEqual(secret, rotated);
        Assert.Contains(await factory.InOrgAsync(org.OrganizationId, sp => sp.GetRequiredService<AppDbContext>().Set<AuditEntry>().ToListAsync()), a => a.Action == "webhook.secret_rotated" && !a.Summary.Contains(rotated));
    }

    [Theory]
    [InlineData("http://hooks.example.com/waypoint", "https")]
    [InlineData("https://localhost/hook", "own network")]
    [InlineData("https://127.0.0.1/hook", "own network")]
    [InlineData("https://10.1.2.3/hook", "private or reserved")]
    [InlineData("https://169.254.169.254/latest/meta-data/", "private or reserved")]
    [InlineData("https://[::1]/hook", "own network")]
    [InlineData("https://[fd00::1]/hook", "private or reserved")]
    [InlineData("https://intranet/hook", "internal")]
    [InlineData("https://billing.internal/hook", "internal")]
    [InlineData("https://user:pass@hooks.example.com/hook", "username or password")]
    [InlineData("ftp://hooks.example.com/hook", "https")]
    [InlineData("not a url", "absolute URL")]
    public async Task Unsafe_urls_are_refused_when_a_subscription_is_registered(string url, string expected)
    {
        var org = await factory.CreateOrgAsync();
        var admin = await factory.ClientForAsync(org.Admin);

        var problem = await (await admin.PostJsonAsync("/api/v1/webhooks", new { url, eventTypes = new[] { "*" } })).ProblemAsync(HttpStatusCode.BadRequest);

        Assert.Contains(expected, problem.GetProperty("errors").GetProperty("url")[0].GetString());
    }

    [Fact]
    public async Task Event_filters_are_validated_and_only_integration_admins_may_manage_webhooks()
    {
        var org = await factory.CreateOrgAsync();
        var admin = await factory.ClientForAsync(org.Admin);

        var problem = await (await admin.PostJsonAsync("/api/v1/webhooks", new { url = "https://hooks.example.com/x", eventTypes = new[] { "Worker Activated!" } })).ProblemAsync(HttpStatusCode.BadRequest);
        Assert.True(problem.GetProperty("errors").TryGetProperty("eventTypes", out _));

        var hr = await factory.ClientForAsync(org.Hr);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.GetAsync("/api/v1/webhooks")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostJsonAsync("/api/v1/webhooks", new { url = "https://hooks.example.com/x" })).StatusCode);
        Assert.StartsWith("/forbidden", (await hr.GetAsync("/settings/webhooks")).RedirectPath());
    }

    [Fact]
    public async Task Outbox_event_is_queued_once_per_matching_subscription_and_delivered_with_a_verifiable_signature()
    {
        await using var listener = await WebhookListener.StartAsync();
        var org = await factory.CreateOrgAsync();
        var matching = await SubscribeAsync(org, $"{listener.BaseUrl}/hooks/activated", "worker.activated");
        var other = await SubscribeAsync(org, $"{listener.BaseUrl}/hooks/leave", "leave_request.*");
        var worker = await factory.AddWorkerAsync(org, withLogin: false); // raises worker.created, .onboarding_started, .activated

        await factory.DispatchOutboxAsync();
        // The outbox is at-least-once. Force the same events through the subscriber again: no second delivery row may appear.
        await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var enqueuer = sp.GetRequiredService<WebhookEnqueuer>();
            foreach (var message in await db.Set<OutboxMessage>().Where(m => m.OrganizationId == org.OrganizationId).ToListAsync())
            {
                await enqueuer.HandleAsync(new(message.Id, message.OrganizationId, message.EventType, message.PayloadJson, message.OccurredAt), CancellationToken.None);
            }

            await db.SaveChangesAsync();
        });

        var queued = Assert.Single(await DeliveriesAsync(org, matching));
        Assert.Equal(("worker.activated", WebhookDeliveryStatus.Pending), (queued.EventType, queued.Status));
        Assert.Empty(await DeliveriesAsync(org, other));
        Assert.Empty(listener.Received); // enqueueing made no HTTP call — that is the sender's job

        using var transport = new LoopbackOnlyTransport();
        await LoopbackOnlyTransport.SenderFor(factory, transport).SendDueAsync();

        var request = Assert.Single(listener.Received);
        Assert.Equal("/hooks/activated", request.Path);
        Assert.True(WebhookSignature.Verify(request.Headers[WebhookSignature.HeaderName], Secret, request.Body, DateTimeOffset.UtcNow));
        Assert.False(WebhookSignature.Verify(request.Headers[WebhookSignature.HeaderName], Secret, request.Body + " ", DateTimeOffset.UtcNow)); // any change to the body breaks it
        Assert.False(WebhookSignature.Verify(request.Headers[WebhookSignature.HeaderName], "whsec_wrong", request.Body, DateTimeOffset.UtcNow));
        Assert.False(WebhookSignature.Verify(request.Headers[WebhookSignature.HeaderName], Secret, request.Body, DateTimeOffset.UtcNow.AddMinutes(10))); // replayed later
        Assert.Equal(queued.EventId.ToString(), request.Headers["Waypoint-Event-Id"]);
        Assert.Equal("worker.activated", request.Headers["Waypoint-Event-Type"]);
        Assert.Equal("1", request.Headers["Waypoint-Attempt"]);
        var body = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal("worker.activated", body.GetProperty("type").GetString());
        Assert.Equal(org.OrganizationId, body.GetProperty("organizationId").GetGuid());
        Assert.Equal(worker.WorkerId, body.GetProperty("data").GetProperty("workerId").GetGuid());

        var delivered = Assert.Single(await DeliveriesAsync(org, matching));
        Assert.Equal((WebhookDeliveryStatus.Delivered, 1, 200), (delivered.Status, delivered.Attempts, delivered.LastStatusCode!.Value));
        Assert.NotNull((await SubscriptionAsync(org, matching)).LastSuccessAt);
        await LoopbackOnlyTransport.SenderFor(factory, transport).SendDueAsync();
        Assert.Single(listener.Received); // a delivered row is never sent again
    }

    [Fact]
    public async Task Failed_delivery_is_retried_with_backoff_and_can_be_redelivered_by_hand()
    {
        await using var listener = await WebhookListener.StartAsync();
        listener.Respond = context =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return context.Response.WriteAsync("upstream exploded");
        };
        var org = await factory.CreateOrgAsync();
        var subscriptionId = await SubscribeAsync(org, $"{listener.BaseUrl}/hook", "*");
        await QueueTestEventsAsync(org, subscriptionId, 1);
        using var transport = new LoopbackOnlyTransport();
        var sender = LoopbackOnlyTransport.SenderFor(factory, transport);

        await sender.SendDueAsync();
        await sender.SendDueAsync(); // not due again yet: backoff

        var failed = Assert.Single(await DeliveriesAsync(org, subscriptionId));
        Assert.Equal((WebhookDeliveryStatus.Pending, 1, 500), (failed.Status, failed.Attempts, failed.LastStatusCode!.Value));
        Assert.Equal("HTTP 500", failed.LastError);
        Assert.Equal("upstream exploded", failed.ResponseSnippet);
        Assert.True(failed.NextAttemptAt > DateTimeOffset.UtcNow.AddSeconds(30));
        Assert.Single(listener.Received);
        Assert.Equal(1, (await SubscriptionAsync(org, subscriptionId)).ConsecutiveFailures);

        // Exhaust the attempts (the clock is an input to the domain, so no waiting is needed), then redeliver from the page.
        await factory.InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var delivery = await db.Set<WebhookDelivery>().SingleAsync(d => d.Id == failed.Id);
            while (delivery.Status == WebhookDeliveryStatus.Pending)
            {
                delivery.RecordFailure(500, "HTTP 500", null, 5, DateTimeOffset.UtcNow);
            }

            Assert.Equal(WebhookDelivery.MaxAttempts, delivery.Attempts);
            await db.SaveChangesAsync();
        });
        listener.Respond = context => context.Response.WriteAsync("ok");
        var admin = await factory.ClientForAsync(org.Admin);
        var log = await admin.GetPageAsync($"/settings/webhooks?subscription={subscriptionId}");
        Assert.Contains("HTTP 500", log.Text());
        await admin.PostFormExpectingRedirectAsync($"/settings/webhooks?subscription={subscriptionId}", $"redeliver-{failed.Id}", []);
        await sender.SendDueAsync();

        var all = await DeliveriesAsync(org, subscriptionId);
        Assert.Equal(2, all.Count);
        var redelivery = all.Single(d => d.RedeliveryOfId == failed.Id);
        Assert.Equal((WebhookDeliveryStatus.Delivered, failed.EventId, failed.Body), (redelivery.Status, redelivery.EventId, redelivery.Body)); // same event id and bytes: receivers can de-duplicate
        Assert.Equal(0, (await SubscriptionAsync(org, subscriptionId)).ConsecutiveFailures); // success ends the failure streak
    }

    [Fact]
    public async Task Sustained_failure_disables_the_subscription_tells_the_admins_and_stops_queueing()
    {
        await using var listener = await WebhookListener.StartAsync();
        listener.Respond = context =>
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        };
        var org = await factory.CreateOrgAsync();
        var subscriptionId = await SubscribeAsync(org, $"{listener.BaseUrl}/hook", "*");
        await QueueTestEventsAsync(org, subscriptionId, WebhookSubscription.AutoDisableAfterFailures + 2);
        using var transport = new LoopbackOnlyTransport();

        // Sent four at a time: several results for one subscription land together, which exercises the reload-and-reapply path.
        await LoopbackOnlyTransport.SenderFor(factory, transport).SendDueAsync(50);

        var subscription = await SubscriptionAsync(org, subscriptionId);
        Assert.Equal(WebhookSubscriptionStatus.Disabled, subscription.Status);
        Assert.Contains("consecutive failed attempts", subscription.DisabledReason);
        await factory.InOrgAsync(org.OrganizationId, async sp =>
            Assert.Contains(await sp.GetRequiredService<AppDbContext>().Set<Notification>().Where(n => n.UserId == org.Admin.UserId).ToListAsync(), n => n.Title == "Webhook disabled"));

        // While disabled, new events are not queued for it and the page explains what happened.
        await factory.AddWorkerAsync(org, withLogin: false);
        await factory.DispatchOutboxAsync();
        Assert.DoesNotContain(await DeliveriesAsync(org, subscriptionId), d => d.EventType.StartsWith("worker.", StringComparison.Ordinal));
        var admin = await factory.ClientForAsync(org.Admin);
        var page = await admin.GetPageAsync("/settings/webhooks");
        Assert.Contains("Disabled", page.Text());
        Assert.Contains("Webhooks disabled after repeated failures", (await admin.GetPageAsync("/dashboard")).Text());

        await admin.PostFormExpectingRedirectAsync("/settings/webhooks", $"resume-{subscriptionId}", []);
        var resumed = await SubscriptionAsync(org, subscriptionId);
        Assert.Equal((WebhookSubscriptionStatus.Active, 0), (resumed.Status, resumed.ConsecutiveFailures));
    }

    [Fact]
    public async Task Redirects_are_not_followed_and_oversized_or_slow_responses_are_cut_off()
    {
        await using var listener = await WebhookListener.StartAsync();
        var settings = new WebhookTransportSettings(TimeSpan.FromSeconds(2), MaxResponseBytes: 4096, AllowInsecureLoopback: true);
        using var transport = new GuardedWebhookTransport(settings);
        var headers = new Dictionary<string, string>();

        // A redirect to an internal address is the classic way around a URL check. We report it and stop.
        listener.Respond = context =>
        {
            context.Response.Redirect($"{listener.BaseUrl}/internal-admin");
            return Task.CompletedTask;
        };
        var redirected = await transport.SendAsync(new WebhookRequest($"{listener.BaseUrl}/hook", "{}", headers), CancellationToken.None);
        Assert.False(redirected.Succeeded);
        Assert.Equal(302, redirected.StatusCode);
        Assert.Contains("redirects are not followed", redirected.Error);
        Assert.Equal(["/hook"], listener.Received.Select(r => r.Path.ToString())); // the redirect target was never requested

        // A receiver that streams megabytes back: we stop reading at the cap and still record the 200.
        listener.Respond = async context =>
        {
            var chunk = new string('x', 8192);
            for (var i = 0; i < 200 && !context.RequestAborted.IsCancellationRequested; i++)
            {
                await context.Response.WriteAsync(chunk, context.RequestAborted);
            }
        };
        var large = await transport.SendAsync(new WebhookRequest($"{listener.BaseUrl}/big", "{}", headers), CancellationToken.None);
        Assert.True(large.Succeeded);
        Assert.True(large.Snippet!.Length <= 500);

        // A receiver that never answers: the whole call is bounded by the timeout.
        listener.Respond = context => Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
        var slow = await transport.SendAsync(new WebhookRequest($"{listener.BaseUrl}/slow", "{}", headers), CancellationToken.None);
        Assert.False(slow.Succeeded);
        Assert.Contains("Timed out", slow.Error);
        Assert.InRange(slow.DurationMs, 1500, 8000);
    }

    [Fact]
    public async Task Sender_refuses_private_targets_even_if_a_subscription_row_points_at_one()
    {
        // Defence in depth: suppose a bad URL got into the table (an old row, a bug in validation). The transport still refuses it.
        var org = await factory.CreateOrgAsync();
        var subscriptionId = await SubscribeAsync(org, "https://10.0.0.8/hook", "*");
        await QueueTestEventsAsync(org, subscriptionId, 1);
        using var production = new GuardedWebhookTransport(new WebhookTransportSettings(TimeSpan.FromSeconds(5), 65536, AllowInsecureLoopback: false));

        var blocked = await production.SendAsync(new WebhookRequest("https://10.0.0.8/hook", "{}", new Dictionary<string, string>()), CancellationToken.None);
        Assert.Null(blocked.StatusCode);
        Assert.StartsWith("Blocked:", blocked.Error);
        var loopback = await production.SendAsync(new WebhookRequest("http://127.0.0.1:9/hook", "{}", new Dictionary<string, string>()), CancellationToken.None);
        Assert.StartsWith("Blocked:", loopback.Error);

        // Through the sender the refusal is recorded like any other failed attempt.
        using var transport = new LoopbackOnlyTransport();
        await LoopbackOnlyTransport.SenderFor(factory, transport).SendDueAsync();
        var delivery = Assert.Single(await DeliveriesAsync(org, subscriptionId));
        Assert.Equal(1, delivery.Attempts);
        Assert.StartsWith("Blocked", delivery.LastError);
    }

    [Fact]
    public async Task Paused_subscription_gets_no_new_deliveries_and_pending_ones_are_abandoned_not_sent()
    {
        await using var listener = await WebhookListener.StartAsync();
        var org = await factory.CreateOrgAsync();
        var subscriptionId = await SubscribeAsync(org, $"{listener.BaseUrl}/hook", "*");
        await QueueTestEventsAsync(org, subscriptionId, 1);
        var admin = await factory.ClientForAsync(org.Admin);
        await admin.PostFormExpectingRedirectAsync("/settings/webhooks", $"pause-{subscriptionId}", []);

        await factory.AddWorkerAsync(org, withLogin: false);
        await factory.DispatchOutboxAsync();
        using var transport = new LoopbackOnlyTransport();
        await LoopbackOnlyTransport.SenderFor(factory, transport).SendDueAsync();

        var only = Assert.Single(await DeliveriesAsync(org, subscriptionId));
        Assert.Equal(WebhookDeliveryStatus.Failed, only.Status);
        Assert.Contains("paused or disabled", only.LastError);
        Assert.Empty(listener.Received);
        await (await admin.PostAsync($"/api/v1/webhooks/{subscriptionId}/test", null)).ProblemAsync(HttpStatusCode.Conflict);

        // Deleting removes the subscription and its log.
        await admin.PostFormExpectingRedirectAsync("/settings/webhooks", $"delete-{subscriptionId}", []);
        Assert.Empty(await DeliveriesAsync(org, subscriptionId));
    }

    [Fact]
    public async Task Another_organization_cannot_touch_a_subscription_or_its_deliveries()
    {
        var a = await factory.CreateOrgAsync();
        var b = await factory.CreateOrgAsync();
        var subscriptionId = await SubscribeAsync(a, "https://hooks.example.com/a", "*");
        await QueueTestEventsAsync(a, subscriptionId, 1);
        var deliveryId = (await DeliveriesAsync(a, subscriptionId)).Single().Id;
        var adminB = await factory.ClientForAsync(b.Admin);

        Assert.Equal(HttpStatusCode.NotFound, (await adminB.DeleteAsync($"/api/v1/webhooks/{subscriptionId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.PostAsync($"/api/v1/webhooks/{subscriptionId}/rotate-secret", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.PostAsync($"/api/v1/webhooks/deliveries/{deliveryId}/redeliver", null)).StatusCode);
        Assert.Equal(0, (await (await adminB.GetAsync("/api/v1/webhooks/deliveries")).ReadJsonAsync<JsonElement>()).GetProperty("totalCount").GetInt32());

        // Editing through the page keeps the same validation as creating.
        var adminA = await factory.ClientForAsync(a.Admin);
        var bad = await adminA.PostFormAsync($"/settings/webhooks?edit={subscriptionId}", "save-webhook", new() { ["Input.Url"] = "https://192.168.1.10/hook", ["Input.EventTypes"] = "*" });
        Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
        await adminA.PostFormExpectingRedirectAsync($"/settings/webhooks?edit={subscriptionId}", "save-webhook", new() { ["Input.Url"] = "https://hooks.example.com/a2", ["Input.EventTypes"] = "worker.*" });
        Assert.Equal(("https://hooks.example.com/a2", "worker.*"), ((await SubscriptionAsync(a, subscriptionId)).Url, (await SubscriptionAsync(a, subscriptionId)).EventTypes));

        // Leave nothing pending that points at a real host name.
        await adminA.DeleteAsync($"/api/v1/webhooks/{subscriptionId}").OkAsync();
    }
}
