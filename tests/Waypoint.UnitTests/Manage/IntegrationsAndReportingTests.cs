using System.Net;
using Waypoint.Application.Integrations;
using Waypoint.Application.Reporting;
using Waypoint.Domain.Common;
using Waypoint.Domain.Integrations;
using Waypoint.Infrastructure.Manage;

namespace Waypoint.UnitTests.Manage;

public sealed class WebhookSignatureTests
{
    private const string Secret = "whsec_unit-test-secret";
    private const string Body = """{"id":"0196f3a4","type":"worker.activated","data":{"workerId":"42"}}""";
    private static readonly DateTimeOffset SentAt = new(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Signature_is_hmac_sha256_over_timestamp_dot_body_in_lowercase_hex()
    {
        // RFC 4231 test case 2 pins the primitive we build on, so a platform change could not silently alter signatures.
        Assert.Equal("5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843",
            Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData("Jefe"u8, "what do ya want for nothing?"u8)));

        var header = WebhookSignature.Header(Secret, SentAt, Body);

        Assert.Equal($"t={SentAt.ToUnixTimeSeconds()},v1={WebhookSignature.Compute(Secret, SentAt.ToUnixTimeSeconds(), Body)}", header);
        Assert.Matches("^t=1772442000,v1=[0-9a-f]{64}$", header);
        Assert.Equal(
            Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Secret), System.Text.Encoding.UTF8.GetBytes($"1772442000.{Body}"))),
            WebhookSignature.Compute(Secret, 1772442000, Body));
    }

    [Fact]
    public void A_receiver_accepts_a_fresh_untampered_message_and_nothing_else()
    {
        var header = WebhookSignature.Header(Secret, SentAt, Body);

        Assert.True(WebhookSignature.Verify(header, Secret, Body, SentAt.AddSeconds(30)));
        Assert.False(WebhookSignature.Verify(header, Secret, Body.Replace("42", "43"), SentAt)); // body changed
        Assert.False(WebhookSignature.Verify(header, "whsec_other", Body, SentAt));              // wrong secret
        Assert.False(WebhookSignature.Verify(header, Secret, Body, SentAt.AddMinutes(6)));       // replayed after the tolerance
        Assert.False(WebhookSignature.Verify(header, Secret, Body, SentAt.AddMinutes(-6)));      // "from the future"
        Assert.True(WebhookSignature.Verify(header, Secret, Body, SentAt.AddMinutes(6), TimeSpan.FromMinutes(10))); // a receiver may choose its own tolerance
    }

    [Fact]
    public void Moving_the_timestamp_forward_to_defeat_replay_protection_breaks_the_signature()
    {
        var header = WebhookSignature.Header(Secret, SentAt, Body);
        var later = SentAt.AddHours(1);
        var forged = header.Replace($"t={SentAt.ToUnixTimeSeconds()}", $"t={later.ToUnixTimeSeconds()}");

        Assert.False(WebhookSignature.Verify(forged, Secret, Body, later));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v1=abc")]
    [InlineData("t=notanumber,v1=abc")]
    [InlineData("t=1772442000")]
    [InlineData("garbage")]
    public void Malformed_headers_are_rejected_without_throwing(string? header)
    {
        Assert.False(WebhookSignature.Verify(header, Secret, Body, SentAt));
    }
}

public sealed class WebhookUrlRulesTests
{
    [Theory]
    [InlineData("https://hooks.example.com/waypoint")]
    [InlineData("https://hooks.example.com:8443/waypoint?tenant=acme")]
    [InlineData("https://8.8.8.8/hook")]
    [InlineData("https://[2606:4700:4700::1111]/hook")]
    public void Public_https_urls_are_accepted(string url)
    {
        Assert.Null(WebhookUrlRules.Validate(url, allowInsecureLoopback: false));
    }

    [Theory]
    [InlineData("http://hooks.example.com/waypoint")]      // not https
    [InlineData("https://localhost/hook")]
    [InlineData("https://LOCALHOST./hook")]                // case and trailing dot do not help
    [InlineData("https://127.0.0.1/hook")]
    [InlineData("https://127.1/hook")]                     // short form of 127.0.0.1
    [InlineData("https://2130706433/hook")]                // 127.0.0.1 as a decimal integer
    [InlineData("https://0x7f.0.0.1/hook")]                // …and in hex
    [InlineData("https://10.0.0.1/hook")]
    [InlineData("https://172.16.5.4/hook")]
    [InlineData("https://192.168.1.1/hook")]
    [InlineData("https://169.254.169.254/latest/meta-data")] // cloud metadata service
    [InlineData("https://100.64.0.1/hook")]
    [InlineData("https://0.0.0.0/hook")]
    [InlineData("https://[::1]/hook")]
    [InlineData("https://[::ffff:10.0.0.1]/hook")]         // IPv4-mapped IPv6
    [InlineData("https://[fe80::1]/hook")]
    [InlineData("https://[fd12:3456::1]/hook")]
    [InlineData("https://intranet/hook")]
    [InlineData("https://db.internal/hook")]
    [InlineData("https://printer.local/hook")]
    [InlineData("https://user:secret@hooks.example.com/hook")]
    [InlineData("https://hooks.example.com/hook#fragment")]
    [InlineData("ftp://hooks.example.com/hook")]
    [InlineData("file:///etc/passwd")]
    [InlineData("gopher://hooks.example.com/")]
    [InlineData("/relative/path")]
    [InlineData("")]
    [InlineData(null)]
    public void Everything_else_is_refused_with_a_reason(string? url)
    {
        Assert.False(string.IsNullOrWhiteSpace(WebhookUrlRules.Validate(url, allowInsecureLoopback: false)));
    }

    [Fact]
    public void Development_may_use_plain_http_on_loopback_and_nothing_wider()
    {
        Assert.Null(WebhookUrlRules.Validate("http://localhost:5099/hook", allowInsecureLoopback: true));
        Assert.Null(WebhookUrlRules.Validate("http://127.0.0.1:5099/hook", allowInsecureLoopback: true));
        Assert.NotNull(WebhookUrlRules.Validate("http://hooks.example.com/hook", allowInsecureLoopback: true)); // http elsewhere is still refused
        Assert.NotNull(WebhookUrlRules.Validate("https://10.0.0.1/hook", allowInsecureLoopback: true));       // and private ranges stay private
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("172.15.255.255", true)]   // just outside 172.16/12
    [InlineData("172.32.0.1", true)]
    [InlineData("100.63.255.255", true)]   // just outside 100.64/10
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.255.255.254", false)]
    [InlineData("10.255.255.255", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("100.127.255.255", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("192.0.2.10", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("fe80::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("64:ff9b::a00:1", false)]   // NAT64 wrapping 10.0.0.1
    [InlineData("64:ff9b::808:808", true)]  // NAT64 wrapping 8.8.8.8
    [InlineData("2002:a00:1::1", false)]    // 6to4 wrapping 10.0.0.1
    public void Only_globally_routable_addresses_are_public(string address, bool expected)
    {
        Assert.Equal(expected, WebhookUrlRules.IsPublicAddress(IPAddress.Parse(address)));
    }
}

/// <summary>The I/O half of SSRF protection, exercised without a network: DNS is a function we replace, and every case here is refused before a socket is opened.</summary>
public sealed class GuardedWebhookTransportTests
{
    private static GuardedWebhookTransport Transport(Func<string, IPAddress[]> dns, bool allowLoopback = false) =>
        new(new WebhookTransportSettings(TimeSpan.FromSeconds(3), 65536, allowLoopback), (host, _) => Task.FromResult(dns(host)));

    private static Task<WebhookResponse> SendAsync(GuardedWebhookTransport transport, string url) =>
        transport.SendAsync(new WebhookRequest(url, "{}", new Dictionary<string, string>()), CancellationToken.None);

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("192.168.10.20")]
    [InlineData("::1")]
    [InlineData("fd00::8")]
    [InlineData("::ffff:10.0.0.5")]
    public async Task A_public_looking_name_that_resolves_to_an_internal_address_is_blocked(string resolvesTo)
    {
        var lookups = new List<string>();
        using var transport = Transport(host =>
        {
            lookups.Add(host);
            return [IPAddress.Parse(resolvesTo)];
        });

        var response = await SendAsync(transport, "https://hooks.attacker.example/collect");

        Assert.False(response.Succeeded);
        Assert.Null(response.StatusCode); // no HTTP exchange took place
        Assert.StartsWith("Blocked:", response.Error);
        Assert.Contains("hooks.attacker.example", response.Error);
        Assert.Equal(["hooks.attacker.example"], lookups); // resolved once, by us
    }

    [Fact]
    public async Task One_internal_address_among_public_ones_is_enough_to_block()
    {
        using var transport = Transport(_ => [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5")]);

        var response = await SendAsync(transport, "https://mixed.attacker.example/collect");

        Assert.StartsWith("Blocked:", response.Error);
        Assert.Contains("10.0.0.5", response.Error);
    }

    [Theory]
    [InlineData("https://10.0.0.5/hook")]
    [InlineData("https://169.254.169.254/latest/meta-data/iam")]
    [InlineData("https://[::1]:8443/hook")]
    [InlineData("http://hooks.example.com/hook")]
    [InlineData("https://localhost/hook")]
    public async Task Literal_internal_addresses_and_plain_http_never_reach_dns_or_the_network(string url)
    {
        var lookedUp = false;
        using var transport = Transport(_ =>
        {
            lookedUp = true;
            return [IPAddress.Parse("93.184.216.34")];
        });

        var response = await SendAsync(transport, url);

        Assert.StartsWith("Blocked:", response.Error);
        Assert.False(lookedUp);
        Assert.Equal(0, response.DurationMs);
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_is_a_failed_delivery_not_a_crash()
    {
        using var transport = Transport(_ => []);

        var response = await SendAsync(transport, "https://nowhere.example/hook");

        Assert.False(response.Succeeded);
        Assert.Contains("did not resolve", response.Error);
    }

    [Fact]
    public async Task Loopback_is_blocked_at_connect_time_even_when_only_the_name_resolution_reveals_it()
    {
        // "Rebinding": the name looked harmless when the subscription was created; today it points at us.
        using var production = Transport(_ => [IPAddress.Loopback]);
        Assert.StartsWith("Blocked:", (await SendAsync(production, "https://rebind.attacker.example/hook")).Error);

        // With the Development switch on, loopback is allowed past the guard (the connection then simply fails: nothing listens on port 9).
        using var development = Transport(_ => [IPAddress.Loopback], allowLoopback: true);
        var response = await SendAsync(development, "https://rebind.attacker.example:9/hook");
        Assert.False(response.Succeeded);
        Assert.DoesNotContain("Blocked", response.Error);
    }
}

public sealed class WebhookSubscriptionTests
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);

    private static WebhookSubscription Subscription(params string[] events) =>
        WebhookSubscription.Create(Org, "https://hooks.example.com/waypoint", "HRIS", events, "ciphertext", "whsec_abcdWXYZ");

    [Theory]
    [InlineData("*", "worker.activated", true)]
    [InlineData("worker.activated", "worker.activated", true)]
    [InlineData("worker.activated", "worker.ended", false)]
    [InlineData("worker.*", "worker.ended", true)]
    [InlineData("worker.*", "workerx.ended", false)]   // a prefix filter stops at the dot
    [InlineData("worker.*", "leave_request.approved", false)]
    public void Event_filters_match_exactly_by_prefix_or_everything(string filter, string eventType, bool expected)
    {
        Assert.Equal(expected, Subscription(filter).Matches(eventType));
    }

    [Fact]
    public void Filters_are_normalised_deduplicated_and_validated()
    {
        Assert.Equal("leave_request.approved,worker.*", Subscription(" Worker.* ", "leave_request.approved", "worker.*").EventTypes);
        Assert.Equal("*", Subscription().EventTypes);                 // nothing chosen means everything
        Assert.Equal("*", Subscription("worker.*", "*").EventTypes);  // "*" swallows the rest
        Assert.Equal("invalid_event_type", Assert.Throws<DomainException>(() => Subscription("worker activated")).Code);
        Assert.Equal("invalid_event_type", Assert.Throws<DomainException>(() => Subscription("*.activated")).Code);
        Assert.Equal("too_many_event_types", Assert.Throws<DomainException>(() => Subscription(Enumerable.Range(0, 31).Select(i => $"topic{i}.changed").ToArray())).Code);
        Assert.Equal("WXYZ", Subscription("*").SecretHint); // only the last four characters are kept in clear
    }

    [Fact]
    public void Ten_consecutive_failures_disable_the_subscription_and_one_success_resets_the_count()
    {
        var subscription = Subscription("*");
        for (var i = 0; i < WebhookSubscription.AutoDisableAfterFailures - 1; i++)
        {
            Assert.False(subscription.RecordFailure("HTTP 500", Now));
        }

        subscription.RecordSuccess(Now);
        Assert.Equal((WebhookSubscriptionStatus.Active, 0), (subscription.Status, subscription.ConsecutiveFailures));

        var tipped = Enumerable.Range(0, WebhookSubscription.AutoDisableAfterFailures).Select(_ => subscription.RecordFailure("HTTP 500", Now)).ToList();

        Assert.Equal([.. Enumerable.Repeat(false, 9), true], tipped); // exactly the tenth failure tips it
        Assert.Equal(WebhookSubscriptionStatus.Disabled, subscription.Status);
        Assert.Contains("HTTP 500", subscription.DisabledReason);
        Assert.False(subscription.RecordFailure("HTTP 500", Now)); // already disabled: no second "disabled" signal

        subscription.Resume();
        Assert.Equal((WebhookSubscriptionStatus.Active, 0, null), (subscription.Status, subscription.ConsecutiveFailures, subscription.DisabledReason));
        Assert.Throws<DomainException>(subscription.Resume);
    }

    [Fact]
    public void A_delivery_backs_off_between_attempts_and_fails_for_good_after_the_last_one()
    {
        var delivery = WebhookDelivery.Create(Org, Guid.NewGuid(), Guid.NewGuid(), "worker.activated", "{}", Now);
        var waits = new List<TimeSpan>();
        var at = Now;
        while (delivery.Status == WebhookDeliveryStatus.Pending)
        {
            delivery.RecordFailure(503, "HTTP 503", null, 12, at);
            if (delivery.Status == WebhookDeliveryStatus.Pending)
            {
                waits.Add(delivery.NextAttemptAt - at);
                at = delivery.NextAttemptAt;
            }
        }

        Assert.Equal(WebhookDelivery.Backoff, waits); // 1 min, 5 min, 30 min, 2 h, 6 h
        Assert.Equal((WebhookDeliveryStatus.Failed, 6), (delivery.Status, delivery.Attempts));
        Assert.Throws<DomainException>(() => delivery.RecordSuccess(200, null, 5, at)); // finished is finished; a redelivery is a new row

        var redelivery = WebhookDelivery.Create(Org, delivery.SubscriptionId, delivery.EventId, delivery.EventType, delivery.Body, at, delivery.Id);
        redelivery.RecordSuccess(204, new string('x', 900), 40, at);
        Assert.Equal((WebhookDeliveryStatus.Delivered, delivery.EventId, 500), (redelivery.Status, redelivery.EventId, redelivery.ResponseSnippet!.Length));
    }

    [Fact]
    public void The_request_body_is_a_stable_envelope_around_the_events_own_payload()
    {
        var eventId = Guid.Parse("0196f3a4-0000-7000-8000-000000000001");

        var body = WebhookEvents.Body(eventId, "worker.activated", Org, Now, """{"workerId":"abc","startDate":"2026-03-02"}""");

        Assert.Equal(
            "{\"id\":\"" + eventId + "\",\"type\":\"worker.activated\",\"occurredAt\":\"2026-03-02T09:00:00.000Z\",\"organizationId\":\"" + Org
            + "\",\"data\":{\"workerId\":\"abc\",\"startDate\":\"2026-03-02\"}}", body);
    }
}

public sealed class CsvWriterTests
{
    [Theory]
    [InlineData("=SUM(A1:A9)", "'=SUM(A1:A9)")]
    [InlineData("+441234567890", "'+441234567890")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@SUM(1)", "'@SUM(1)")]
    [InlineData("\tcmd", "'\tcmd")]
    [InlineData("plain text", "plain text")]
    [InlineData("a = b", "a = b")] // only a LEADING trigger character matters
    [InlineData("", "")]
    public void Text_that_a_spreadsheet_would_run_as_a_formula_is_prefixed_with_an_apostrophe(string value, string expected)
    {
        Assert.Equal(expected, CsvWriter.Escape(value));
    }

    [Fact]
    public void Commas_quotes_and_line_breaks_are_quoted_per_rfc_4180_including_after_the_formula_guard()
    {
        Assert.Equal("\"Clarke, Emily\"", CsvWriter.Escape("Clarke, Emily"));
        Assert.Equal("\"She said \"\"hi\"\"\"", CsvWriter.Escape("She said \"hi\""));
        Assert.Equal("\"line one\nline two\"", CsvWriter.Escape("line one\nline two"));
        Assert.Equal("\"'=HYPERLINK(\"\"http://evil.example\"\",\"\"x\"\")\"", CsvWriter.Escape("=HYPERLINK(\"http://evil.example\",\"x\")"));
    }

    [Fact]
    public void Rows_are_crlf_terminated_and_numbers_dates_and_nulls_are_written_plainly()
    {
        var csv = new CsvWriter("name", "amount", "days", "date", "at", "note")
            .Row("Aiko", CsvWriter.Number(-1250.5000m), CsvWriter.Number(3), new DateOnly(2026, 3, 2), new DateTimeOffset(2026, 3, 2, 9, 5, 7, TimeSpan.FromHours(1)), null);

        Assert.Equal("name,amount,days,date,at,note\r\nAiko,-1250.5,3,2026-03-02,2026-03-02T08:05:07Z,\r\n", csv.ToString());
        Assert.Equal(1, csv.RowCount); // the header is not a row
    }

    [Fact]
    public void A_negative_number_passed_as_text_is_guarded_but_as_a_number_is_not()
    {
        var csv = new CsvWriter("a", "b").Row("-5", CsvWriter.Number(-5m)).ToString();

        Assert.EndsWith("'-5,-5\r\n", csv);
    }
}
