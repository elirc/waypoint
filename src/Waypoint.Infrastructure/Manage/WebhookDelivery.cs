using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Integrations;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Integrations;
using Waypoint.Infrastructure.Outbox;
using Waypoint.Infrastructure.Persistence;
using DomainDelivery = Waypoint.Domain.Integrations.WebhookDelivery;

namespace Waypoint.Infrastructure.Manage;

public sealed class WebhookOptions
{
    /// <summary>Turns the background sender off (it also stays off whenever the outbox poller is off, e.g. in tests).</summary>
    public bool Enabled { get; set; } = true;

    public int PollSeconds { get; set; } = 5;

    public int BatchSize { get; set; } = 20;

    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>We stop reading a response after this many bytes. A webhook receiver has nothing useful to tell us beyond a status code.</summary>
    public int MaxResponseBytes { get; set; } = 64 * 1024;

    /// <summary>Allow http:// and loopback targets. Null = "only in the Development environment".</summary>
    public bool? AllowInsecureLoopback { get; set; }
}

public sealed class ManageInstaller : IModuleInstaller
{
    public void Install(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDataProtection();
        services.AddOptions<WebhookOptions>()
            .Bind(configuration.GetSection("Webhooks"))
            .PostConfigure<IHostEnvironment>((options, environment) => options.AllowInsecureLoopback ??= environment.IsDevelopment());
        services.AddSingleton<IWebhookTransport>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<WebhookOptions>>().Value;
            return new GuardedWebhookTransport(new WebhookTransportSettings(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 60)), Math.Max(1024, options.MaxResponseBytes), options.AllowInsecureLoopback == true));
        });
        services.AddSingleton<WebhookSender>();
        services.AddHostedService<WebhookWorker>();
    }
}

public sealed class WebhookEnvironment(IOptions<WebhookOptions> options) : IWebhookEnvironment, IScoped
{
    public bool AllowInsecureLoopback => options.Value.AllowInsecureLoopback == true;
}

/// <summary>
/// Signing secrets encrypted with ASP.NET Core Data Protection (AES-256-CBC + HMAC, keys rotated automatically).
/// The purpose string isolates these ciphertexts from every other use of the key ring.
/// PRODUCTION NOTE: the key ring must be persisted and shared by all instances (see docs/journal/34).
/// </summary>
public sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector, IScoped
{
    private readonly IDataProtector _protector = provider.CreateProtector("Waypoint.Webhooks.SigningSecret.v1");

    public string Protect(string plaintext) => _protector.Protect(plaintext);

    public string Unprotect(string ciphertext) => _protector.Unprotect(ciphertext);
}

public sealed record WebhookTransportSettings(TimeSpan Timeout, int MaxResponseBytes, bool AllowInsecureLoopback);

public sealed record WebhookRequest(string Url, string Body, IReadOnlyDictionary<string, string> Headers);

/// <param name="StatusCode">Null when no HTTP response was received (blocked, DNS failure, timeout…).</param>
public sealed record WebhookResponse(int? StatusCode, string? Error, string? Snippet, int DurationMs)
{
    public bool Succeeded => Error is null && StatusCode is >= 200 and < 300;
}

public interface IWebhookTransport
{
    Task<WebhookResponse> SendAsync(WebhookRequest request, CancellationToken ct);
}

/// <summary>Thrown inside the connect callback when the destination is not allowed. Never reaches the network.</summary>
public sealed class WebhookBlockedException(string message) : Exception(message);

/// <summary>
/// The only code in Waypoint that makes an HTTP request to a URL a customer typed in. That makes it the SSRF
/// (server-side request forgery) boundary: without the checks below, a customer could register
/// <c>http://169.254.169.254/…</c> or <c>https://intranet.local/admin</c> and use our server to reach things only our
/// server can reach. The defences, in the order they apply:
///  1. URL rules — https only, no credentials in the URL, no obviously internal host names.
///  2. Resolve-and-pin — the host name is resolved HERE, every resolved address must be public, and the socket is
///     connected to exactly the vetted addresses. Checking the name first and letting HttpClient resolve again later
///     would leave a gap an attacker can exploit by changing DNS between the two lookups ("DNS rebinding").
///  3. No redirects — a public endpoint answering "302 → http://10.0.0.5/" would otherwise walk us inside.
///  4. No proxy, no cookies, no automatic decompression; a short total timeout; a cap on how much response we read.
/// </summary>
public sealed class GuardedWebhookTransport : IWebhookTransport, IDisposable
{
    private readonly WebhookTransportSettings _settings;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly HttpClient _client;

    /// <param name="resolver">DNS lookup; replaceable so tests can make a name resolve to a private address without touching real DNS.</param>
    public GuardedWebhookTransport(WebhookTransportSettings settings, Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null)
    {
        _settings = settings;
        _resolve = resolver ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 16, // KB
            ConnectTimeout = settings.Timeout,
            // Short-lived connections: a pooled connection would keep using an address vetted minutes ago.
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectCallback = ConnectAsync,
        };
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<WebhookResponse> SendAsync(WebhookRequest request, CancellationToken ct)
    {
        if (WebhookUrlRules.Validate(request.Url, _settings.AllowInsecureLoopback) is { } problem)
        {
            return new WebhookResponse(null, "Blocked: " + problem, null, 0);
        }

        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_settings.Timeout); // one budget for connect + request + response
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, request.Url)
            {
                Content = new StringContent(request.Body, Encoding.UTF8, "application/json"),
            };
            foreach (var (name, value) in request.Headers)
            {
                message.Headers.TryAddWithoutValidation(name, value);
            }

            using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var snippet = await ReadCappedAsync(response, timeout.Token);
            var status = (int)response.StatusCode;
            var error = status switch
            {
                >= 200 and < 300 => null,
                >= 300 and < 400 => string.Create(CultureInfo.InvariantCulture, $"HTTP {status}: redirects are not followed. Register the final URL."),
                _ => string.Create(CultureInfo.InvariantCulture, $"HTTP {status}"),
            };
            return new WebhookResponse(status, error, snippet, Elapsed(stopwatch));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WebhookResponse(null, string.Create(CultureInfo.InvariantCulture, $"Timed out after {_settings.Timeout.TotalSeconds:0} seconds."), null, Elapsed(stopwatch));
        }
        catch (HttpRequestException ex)
        {
            var blocked = FindBlocked(ex);
            // HttpClient wraps connect failures; the innermost exception carries the useful message ("did not resolve", "connection refused").
            return new WebhookResponse(null, blocked is not null ? "Blocked: " + blocked.Message : "Connection failed: " + ex.GetBaseException().Message, null, Elapsed(stopwatch));
        }
        catch (WebhookBlockedException ex)
        {
            return new WebhookResponse(null, "Blocked: " + ex.Message, null, Elapsed(stopwatch));
        }
    }

    public void Dispose() => _client.Dispose();

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await _resolve(host, ct);
            }
            catch (SocketException ex)
            {
                throw new HttpRequestException($"Could not resolve '{host}': {ex.Message}", ex);
            }
        }

        if (addresses.Length == 0)
        {
            throw new HttpRequestException($"'{host}' did not resolve to any address.");
        }

        // ALL addresses must pass, not just one: a name that resolves to a public and a private address is an attack
        // (or a misconfiguration), and "connect to whichever answers first" must never pick the private one.
        var forbidden = addresses.FirstOrDefault(a => !IsAllowed(a));
        if (forbidden is not null)
        {
            throw new WebhookBlockedException($"'{host}' resolves to {forbidden}, which is a private, loopback, link-local or reserved address.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            // Connect to the vetted addresses themselves — never back to the host name.
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private bool IsAllowed(IPAddress address) =>
        WebhookUrlRules.IsPublicAddress(address) || (_settings.AllowInsecureLoopback && IPAddress.IsLoopback(address));

    /// <summary>Reads at most <see cref="WebhookTransportSettings.MaxResponseBytes"/> and keeps the first 500 characters for the delivery log.</summary>
    private async Task<string?> ReadCappedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var kept = new MemoryStream();
        var buffer = new byte[4096];
        var total = 0;
        while (total < _settings.MaxResponseBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, _settings.MaxResponseBytes - total)), ct);
            if (read == 0)
            {
                break;
            }

            if (kept.Length < 2048)
            {
                kept.Write(buffer, 0, (int)Math.Min(read, 2048 - kept.Length));
            }

            total += read;
        }

        // Anything beyond the cap is simply never read; disposing the response closes the connection.
        if (kept.Length == 0)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(kept.GetBuffer(), 0, (int)kept.Length);
        var printable = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return printable.Length > 500 ? printable[..500] : printable;
    }

    private static WebhookBlockedException? FindBlocked(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is WebhookBlockedException blocked)
            {
                return blocked;
            }
        }

        return null;
    }

    private static int Elapsed(Stopwatch stopwatch) => (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds);
}

/// <summary>
/// Outbox → webhooks, step two: sends queued deliveries. Three short database transactions per delivery
/// (claim, load, record) with the HTTP call in between and OUTSIDE all of them — a slow receiver never holds a
/// database lock. The claim is a time-limited lease, so a sender that crashes mid-call simply lets the row be
/// claimed again later: at-least-once delivery, which is why every request carries a stable event id.
/// </summary>
public sealed class WebhookSender(IServiceScopeFactory scopeFactory, IWebhookTransport transport, TimeProvider clock, ILogger<WebhookSender> logger)
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private const int Parallelism = 4;
    private const int RecordAttempts = 8;

    /// <summary>Claims and sends up to <paramref name="batchSize"/> due deliveries. Returns how many were claimed.</summary>
    public async Task<int> SendDueAsync(int batchSize = 20, CancellationToken ct = default)
    {
        var claimed = await ClaimAsync(batchSize, ct);
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct }, async (claim, token) =>
        {
            try
            {
                await DeliverAsync(claim.DeliveryId, claim.OrganizationId, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The lease expires and the delivery is attempted again; one bad row must not stop the batch.
                logger.LogError(ex, "Webhook delivery {DeliveryId} failed unexpectedly", claim.DeliveryId);
            }
        });
        return claimed.Count;
    }

    /// <summary>
    /// Deliveries belong to tenants, and this background job serves all of them. Rather than switch the tenant filter
    /// off, the claim is one narrow SQL statement that returns only ids; every row is then loaded through the normal
    /// filter with its own tenant pinned.
    /// </summary>
    private async Task<List<(Guid DeliveryId, Guid OrganizationId)>> ClaimAsync(int batchSize, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow();
        var leaseUntil = now + Lease;
        var rows = await db.Database.SqlQuery<string>($"""
            UPDATE webhook_deliveries SET locked_until = {leaseUntil}
            WHERE id IN (
                SELECT id FROM webhook_deliveries
                WHERE status = 'Pending' AND next_attempt_at <= {now} AND (locked_until IS NULL OR locked_until < {now})
                ORDER BY next_attempt_at
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED)
            RETURNING id::text || ':' || organization_id::text AS "Value"
            """).ToListAsync(ct);
        return rows.Select(r => r.Split(':')).Select(parts => (Guid.Parse(parts[0]), Guid.Parse(parts[1]))).ToList();
    }

    private async Task DeliverAsync(Guid deliveryId, Guid organizationId, CancellationToken ct)
    {
        WebhookRequest? request;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            request = await PrepareAsync(scope.ServiceProvider, deliveryId, organizationId, ct);
        }

        if (request is null)
        {
            return;
        }

        var response = await transport.SendAsync(request, ct); // no DbContext, no transaction, no lock is alive here

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await RecordAsync(scope.ServiceProvider, deliveryId, organizationId, response, ct);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < RecordAttempts)
            {
                // Several deliveries for one subscription finished together and all touched its failure counter: one
                // commit wins, the others reload and reapply. A short random pause stops them colliding again in step.
                await Task.Delay(Random.Shared.Next(5, 40) * attempt, ct);
            }
        }
    }

    private async Task<WebhookRequest?> PrepareAsync(IServiceProvider services, Guid deliveryId, Guid organizationId, CancellationToken ct)
    {
        using var pin = services.GetRequiredService<ITenantContext>().Use(organizationId);
        var db = services.GetRequiredService<AppDbContext>();
        var delivery = await db.Set<DomainDelivery>().FirstOrDefaultAsync(d => d.Id == deliveryId && d.Status == WebhookDeliveryStatus.Pending, ct);
        if (delivery is null)
        {
            return null;
        }

        var subscription = await db.Set<WebhookSubscription>().FirstOrDefaultAsync(s => s.Id == delivery.SubscriptionId, ct);
        if (subscription is not { Status: WebhookSubscriptionStatus.Active })
        {
            delivery.Abandon("Not sent: the subscription was paused or disabled before this delivery was attempted.", clock.GetUtcNow());
            await db.SaveChangesAsync(ct);
            return null;
        }

        var secret = services.GetRequiredService<ISecretProtector>().Unprotect(subscription.SecretCiphertext);
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["User-Agent"] = "Waypoint-Webhooks/1.0",
            [WebhookSignature.HeaderName] = WebhookSignature.Header(secret, clock.GetUtcNow(), delivery.Body),
            ["Waypoint-Event-Id"] = delivery.EventId.ToString(),
            ["Waypoint-Event-Type"] = delivery.EventType,
            ["Waypoint-Delivery-Id"] = delivery.Id.ToString(),
            ["Waypoint-Attempt"] = (delivery.Attempts + 1).ToString(CultureInfo.InvariantCulture),
        };
        return new WebhookRequest(subscription.Url, delivery.Body, headers);
    }

    private async Task RecordAsync(IServiceProvider services, Guid deliveryId, Guid organizationId, WebhookResponse response, CancellationToken ct)
    {
        using var pin = services.GetRequiredService<ITenantContext>().Use(organizationId);
        var db = services.GetRequiredService<AppDbContext>();
        var delivery = await db.Set<DomainDelivery>().FirstOrDefaultAsync(d => d.Id == deliveryId && d.Status == WebhookDeliveryStatus.Pending, ct);
        if (delivery is null)
        {
            return;
        }

        var subscription = await db.Set<WebhookSubscription>().FirstOrDefaultAsync(s => s.Id == delivery.SubscriptionId, ct);
        var now = clock.GetUtcNow();
        if (response.Succeeded)
        {
            delivery.RecordSuccess(response.StatusCode!.Value, response.Snippet, response.DurationMs, now);
            subscription?.RecordSuccess(now);
        }
        else
        {
            var error = response.Error ?? "Unknown error";
            delivery.RecordFailure(response.StatusCode, error, response.Snippet, response.DurationMs, now);
            if (subscription is not null && subscription.RecordFailure(error, now))
            {
                logger.LogWarning("Webhook subscription {SubscriptionId} disabled after repeated failures", subscription.Id);
                await services.GetRequiredService<INotifier>().NotifyPermissionAsync(Permissions.IntegrationsManage, "Webhook disabled",
                    $"Deliveries to {new Uri(subscription.Url).Host} failed {subscription.ConsecutiveFailures} times in a row, so the subscription was switched off. Fix the endpoint, then re-enable it.",
                    "/settings/webhooks", ct);
            }
        }

        await db.SaveChangesAsync(ct);
    }
}

public sealed class WebhookWorker(WebhookSender sender, IOptions<WebhookOptions> options, IOptions<OutboxOptions> outbox, ILogger<WebhookWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Webhooks are the second half of outbox delivery, so "outbox off" (tests drive everything by hand) means "sender off" too.
        if (!options.Value.Enabled || !outbox.Value.Enabled)
        {
            return;
        }

        var batch = Math.Clamp(options.Value.BatchSize, 1, 100);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollSeconds)));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    while (await sender.SendDueAsync(batch, stoppingToken) >= batch)
                    {
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Webhook send loop failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
