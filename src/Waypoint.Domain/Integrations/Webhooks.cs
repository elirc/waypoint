using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Waypoint.Domain.Common;

namespace Waypoint.Domain.Integrations;

public enum WebhookSubscriptionStatus
{
    Active,
    /// <summary>Switched off by a person. Events that happen meanwhile are not queued.</summary>
    Paused,
    /// <summary>Switched off automatically after sustained failure. A person must re-enable it.</summary>
    Disabled,
}

public enum WebhookDeliveryStatus
{
    Pending,
    Delivered,
    /// <summary>Every attempt failed. Only a manual redelivery sends it again.</summary>
    Failed,
}

/// <summary>A customer endpoint that wants to be told about events, and the secret used to sign what we send it.</summary>
public sealed partial class WebhookSubscription : TenantEntity
{
    /// <summary>Consecutive failed attempts (across deliveries) after which the subscription disables itself.</summary>
    public const int AutoDisableAfterFailures = 10;
    public const int MaxEventTypes = 30;
    public const string AllEvents = "*";

    private WebhookSubscription()
    {
    }

    public string Url { get; private set; } = "";

    public string? Description { get; private set; }

    /// <summary>Comma-separated filters: <c>*</c>, an exact type (<c>worker.activated</c>) or a prefix (<c>worker.*</c>).</summary>
    public string EventTypes { get; private set; } = AllEvents;

    /// <summary>The signing secret, encrypted at rest. It must be recoverable (we sign with it), so it cannot be hashed.</summary>
    public string SecretCiphertext { get; private set; } = "";

    /// <summary>Last four characters of the secret, so people can tell secrets apart without seeing them.</summary>
    public string SecretHint { get; private set; } = "";

    public WebhookSubscriptionStatus Status { get; private set; }

    public int ConsecutiveFailures { get; private set; }

    public DateTimeOffset? LastSuccessAt { get; private set; }

    public DateTimeOffset? LastFailureAt { get; private set; }

    public string? DisabledReason { get; private set; }

    public IReadOnlyList<string> EventTypeList => EventTypes.Split(',', StringSplitOptions.RemoveEmptyEntries);

    public static WebhookSubscription Create(Guid organizationId, string url, string? description, IEnumerable<string> eventTypes, string secretCiphertext, string secretHint)
    {
        var subscription = new WebhookSubscription { OrganizationId = organizationId, Status = WebhookSubscriptionStatus.Active };
        subscription.Update(url, description, eventTypes);
        subscription.SetSecret(secretCiphertext, secretHint);
        return subscription;
    }

    public void Update(string url, string? description, IEnumerable<string> eventTypes)
    {
        var trimmed = Guard.NotBlank(url, "URL", 500);
        Guard.Against(!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"), "invalid_url", "Enter an absolute http(s) URL.");
        Url = trimmed;
        Description = string.IsNullOrWhiteSpace(description) ? null : Guard.NotBlank(description, "Description", 200);
        EventTypes = string.Join(',', NormalizeEventTypes(eventTypes));
    }

    public void SetSecret(string secretCiphertext, string secretHint)
    {
        SecretCiphertext = Guard.NotBlank(secretCiphertext, "Secret", 2000);
        SecretHint = secretHint.Length > 4 ? secretHint[^4..] : secretHint;
    }

    public bool Matches(string eventType)
    {
        foreach (var filter in EventTypeList)
        {
            if (filter == AllEvents
                || string.Equals(filter, eventType, StringComparison.Ordinal)
                || (filter.EndsWith(".*", StringComparison.Ordinal) && eventType.StartsWith(filter[..^1], StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    public void Pause()
    {
        Guard.Against(Status != WebhookSubscriptionStatus.Active, "invalid_transition", "Only an active subscription can be paused.");
        Status = WebhookSubscriptionStatus.Paused;
    }

    /// <summary>Re-enables a paused or auto-disabled subscription and forgets the failure streak.</summary>
    public void Resume()
    {
        Guard.Against(Status == WebhookSubscriptionStatus.Active, "invalid_transition", "The subscription is already active.");
        Status = WebhookSubscriptionStatus.Active;
        ConsecutiveFailures = 0;
        DisabledReason = null;
    }

    public void RecordSuccess(DateTimeOffset now)
    {
        ConsecutiveFailures = 0;
        LastSuccessAt = now;
    }

    /// <returns>True if this failure tipped the subscription into <see cref="WebhookSubscriptionStatus.Disabled"/>.</returns>
    public bool RecordFailure(string error, DateTimeOffset now)
    {
        ConsecutiveFailures++;
        LastFailureAt = now;
        if (Status != WebhookSubscriptionStatus.Active || ConsecutiveFailures < AutoDisableAfterFailures)
        {
            return false;
        }

        Status = WebhookSubscriptionStatus.Disabled;
        var reason = $"Disabled after {ConsecutiveFailures} consecutive failed attempts. Last error: {error}";
        DisabledReason = reason.Length > 500 ? reason[..500] : reason;
        return true;
    }

    public static IReadOnlyList<string> NormalizeEventTypes(IEnumerable<string> eventTypes)
    {
        var filters = eventTypes.Select(e => (e ?? "").Trim().ToLowerInvariant()).Where(e => e.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (filters.Count == 0 || filters.Contains(AllEvents))
        {
            return [AllEvents];
        }

        Guard.Against(filters.Count > MaxEventTypes, "too_many_event_types", $"Choose at most {MaxEventTypes} event filters, or * for everything.");
        foreach (var filter in filters)
        {
            Guard.Against(filter.Length > 80 || !EventFilterShape().IsMatch(filter), "invalid_event_type",
                $"'{filter}' is not a valid event filter. Use a type such as worker.activated, a prefix such as worker.*, or * for everything.");
        }

        filters.Sort(StringComparer.Ordinal);
        return filters;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9_]*\.([a-z][a-z0-9_]*|\*)$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex EventFilterShape();
}

/// <summary>One event queued for one subscription, and everything that happened when we tried to send it.</summary>
public sealed class WebhookDelivery : TenantEntity
{
    /// <summary>Wait before attempt 2, 3, 4… After the last entry the delivery is marked failed.</summary>
    public static readonly IReadOnlyList<TimeSpan> Backoff =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6),
    ];

    private WebhookDelivery()
    {
    }

    public static int MaxAttempts => Backoff.Count + 1;

    public Guid SubscriptionId { get; private set; }

    /// <summary>The outbox message id. The same for every retry and redelivery, so receivers can de-duplicate on it.</summary>
    public Guid EventId { get; private set; }

    public string EventType { get; private set; } = "";

    /// <summary>The exact request body. Stored so a redelivery sends byte-for-byte what the first attempt sent.</summary>
    public string Body { get; private set; } = "";

    public WebhookDeliveryStatus Status { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset NextAttemptAt { get; private set; }

    /// <summary>A sender has claimed this row until this time (a lease, so no database lock is held during the HTTP call).</summary>
    public DateTimeOffset? LockedUntil { get; private set; }

    public DateTimeOffset? LastAttemptAt { get; private set; }

    public int? LastStatusCode { get; private set; }

    public string? LastError { get; private set; }

    public string? ResponseSnippet { get; private set; }

    public int? DurationMs { get; private set; }

    public DateTimeOffset? DeliveredAt { get; private set; }

    /// <summary>Set when a person asked for this event to be sent again.</summary>
    public Guid? RedeliveryOfId { get; private set; }

    public static WebhookDelivery Create(Guid organizationId, Guid subscriptionId, Guid eventId, string eventType, string body, DateTimeOffset now, Guid? redeliveryOfId = null) => new()
    {
        OrganizationId = organizationId,
        SubscriptionId = subscriptionId,
        EventId = eventId,
        EventType = eventType,
        Body = body,
        Status = WebhookDeliveryStatus.Pending,
        NextAttemptAt = now,
        RedeliveryOfId = redeliveryOfId,
    };

    public void RecordSuccess(int statusCode, string? responseSnippet, int durationMs, DateTimeOffset now)
    {
        RecordAttempt(statusCode, null, responseSnippet, durationMs, now);
        Status = WebhookDeliveryStatus.Delivered;
        DeliveredAt = now;
    }

    public void RecordFailure(int? statusCode, string error, string? responseSnippet, int durationMs, DateTimeOffset now)
    {
        RecordAttempt(statusCode, error.Length > 500 ? error[..500] : error, responseSnippet, durationMs, now);
        if (Attempts >= MaxAttempts)
        {
            Status = WebhookDeliveryStatus.Failed;
        }
        else
        {
            NextAttemptAt = now + Backoff[Attempts - 1];
        }
    }

    /// <summary>The subscription was paused, disabled or deleted while this was queued: stop without sending.</summary>
    public void Abandon(string reason, DateTimeOffset now)
    {
        if (Status != WebhookDeliveryStatus.Pending)
        {
            return;
        }

        Status = WebhookDeliveryStatus.Failed;
        LastError = reason;
        LastAttemptAt = now;
        LockedUntil = null;
    }

    private void RecordAttempt(int? statusCode, string? error, string? responseSnippet, int durationMs, DateTimeOffset now)
    {
        Guard.Against(Status != WebhookDeliveryStatus.Pending, "invalid_transition", "This delivery is already finished.");
        Attempts++;
        LastAttemptAt = now;
        LastStatusCode = statusCode;
        LastError = error;
        ResponseSnippet = responseSnippet is { Length: > 500 } ? responseSnippet[..500] : responseSnippet;
        DurationMs = durationMs;
        LockedUntil = null;
    }
}

/// <summary>
/// The signature scheme: <c>Waypoint-Signature: t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256 of "t.body"&gt;</c>.
/// Signing the timestamp together with the body is what makes replay protection possible: a receiver rejects
/// anything older than its tolerance, and an attacker cannot change <c>t</c> without invalidating the signature.
/// </summary>
public static class WebhookSignature
{
    public const string HeaderName = "Waypoint-Signature";
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

    public static string Compute(string secret, long unixSeconds, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{unixSeconds}.{body}")));
        return Convert.ToHexStringLower(mac);
    }

    public static string Header(string secret, DateTimeOffset now, string body)
    {
        var timestamp = now.ToUnixTimeSeconds();
        return string.Create(CultureInfo.InvariantCulture, $"t={timestamp},v1={Compute(secret, timestamp, body)}");
    }

    /// <summary>What a receiver should do. Shipped here so the tests, the docs and the product agree on the scheme.</summary>
    public static bool Verify(string? header, string secret, string body, DateTimeOffset now, TimeSpan? tolerance = null)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        long? timestamp = null;
        string? signature = null;
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("t=", StringComparison.Ordinal) && long.TryParse(part.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                timestamp = parsed;
            }
            else if (part.StartsWith("v1=", StringComparison.Ordinal))
            {
                signature = part[3..];
            }
        }

        if (timestamp is not { } t || signature is null)
        {
            return false;
        }

        var age = now - DateTimeOffset.FromUnixTimeSeconds(t);
        if (age.Duration() > (tolerance ?? DefaultTolerance))
        {
            return false; // too old (replay) or from the future (clock games)
        }

        // Constant-time comparison: a byte-by-byte early exit would leak how much of a forged signature was right.
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Compute(secret, t, body)), Encoding.ASCII.GetBytes(signature));
    }
}

/// <summary>
/// The pure half of SSRF protection: which URLs may be registered and which IP addresses may be connected to.
/// (The other half — resolving the name and pinning the connection to a vetted address — needs I/O and lives in Infrastructure.)
/// </summary>
public static class WebhookUrlRules
{
    private static readonly string[] InternalSuffixes = [".local", ".localhost", ".internal", ".lan", ".home", ".corp", ".intranet"];

    /// <summary>Null if the URL is acceptable; otherwise a message for the person registering it.</summary>
    public static string? Validate(string? url, bool allowInsecureLoopback)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 500 || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return "Enter an absolute URL such as https://example.com/hooks/waypoint.";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "The URL must not contain a username or password.";
        }

        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            return "The URL must not contain a fragment (#…).";
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        var isLoopbackName = host == "localhost" || (IPAddress.TryParse(host.Trim('[', ']'), out var literal) && IPAddress.IsLoopback(literal));
        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            return allowInsecureLoopback && isLoopbackName ? null : "Webhook URLs must use https.";
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return "Webhook URLs must use https.";
        }

        if (isLoopbackName)
        {
            return allowInsecureLoopback ? null : "That address points back at Waypoint's own network and cannot receive webhooks.";
        }

        if (IPAddress.TryParse(host.Trim('[', ']'), out var address))
        {
            return IsPublicAddress(address) ? null : "That address is private or reserved and cannot receive webhooks.";
        }

        if (!host.Contains('.') || InternalSuffixes.Any(s => host.EndsWith(s, StringComparison.Ordinal)))
        {
            return "That host name is internal and cannot receive webhooks.";
        }

        return null;
    }

    /// <summary>
    /// True only for globally routable unicast addresses. Everything an attacker could use to reach our own
    /// infrastructure is refused: loopback, RFC 1918 private ranges, link-local (which includes the cloud
    /// metadata service at 169.254.169.254), carrier-grade NAT, unique-local IPv6, multicast, and reserved blocks.
    /// </summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] switch
            {
                0 or 10 or 127 => false,                                   // "this network", private, loopback
                100 when bytes[1] is >= 64 and <= 127 => false,              // carrier-grade NAT 100.64/10
                169 when bytes[1] == 254 => false,                           // link-local + cloud metadata
                172 when bytes[1] is >= 16 and <= 31 => false,               // private 172.16/12
                192 when bytes[1] == 168 => false,                           // private 192.168/16
                192 when bytes[1] == 0 && bytes[2] is 0 or 2 => false,       // IETF protocol assignments, TEST-NET-1
                198 when bytes[1] is 18 or 19 => false,                      // benchmarking 198.18/15
                198 when bytes[1] == 51 && bytes[2] == 100 => false,         // TEST-NET-2
                203 when bytes[1] == 0 && bytes[2] == 113 => false,          // TEST-NET-3
                >= 224 => false,                                             // multicast + reserved + broadcast
                _ => true,
            };
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal)
        {
            return false;
        }

        // NAT64 (64:ff9b::/96) and 6to4 (2002::/16) embed an IPv4 address: judge the embedded address instead.
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b)
        {
            return IsPublicAddress(new IPAddress(bytes[12..16]));
        }

        if (bytes[0] == 0x20 && bytes[1] == 0x02)
        {
            return IsPublicAddress(new IPAddress(bytes[2..6]));
        }

        // Documentation range 2001:db8::/32, and anything outside global unicast 2000::/3.
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)
        {
            return false;
        }

        return (bytes[0] & 0xE0) == 0x20;
    }
}
