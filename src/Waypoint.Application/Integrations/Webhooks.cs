using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Integrations;

namespace Waypoint.Application.Integrations;

/// <summary>Encrypts webhook signing secrets at rest. We must be able to read a secret back (to sign), so hashing is not an option.</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);

    string Unprotect(string ciphertext);
}

/// <summary>Deployment facts the webhook use cases need without knowing about hosting.</summary>
public interface IWebhookEnvironment
{
    /// <summary>True only in Development: lets a developer point a subscription at http://localhost.</summary>
    bool AllowInsecureLoopback { get; }
}

public sealed record WebhookSubscriptionDto(
    Guid Id, string Url, string? Description, IReadOnlyList<string> EventTypes, string SecretHint, WebhookSubscriptionStatus Status,
    int ConsecutiveFailures, DateTimeOffset? LastSuccessAt, DateTimeOffset? LastFailureAt, string? DisabledReason, DateTimeOffset CreatedAt);

/// <param name="Secret">The signing secret in clear. Returned exactly once — when created or rotated — and never stored in clear.</param>
public sealed record WebhookSecretIssued(Guid SubscriptionId, string Secret);

public sealed record WebhookDeliveryDto(
    Guid Id, Guid SubscriptionId, string Url, Guid EventId, string EventType, WebhookDeliveryStatus Status, int Attempts, DateTimeOffset CreatedAt,
    DateTimeOffset? NextAttemptAt, DateTimeOffset? LastAttemptAt, int? LastStatusCode, string? LastError, int? DurationMs, DateTimeOffset? DeliveredAt, bool IsRedelivery);

public sealed record SaveWebhookCommand(string? Url, string? Description, IReadOnlyList<string>? EventTypes);

public static class WebhookEvents
{
    public const string Test = "webhook.test";

    /// <summary>Event types this module knows about, offered as suggestions. Any type another module raises can be typed in.</summary>
    public static readonly IReadOnlyList<string> Suggested =
    [
        "worker.created", "worker.onboarding_started", "worker.activated", "worker.offboarding_started", "worker.ended", "worker.compensation_changed",
        "leave_request.submitted", "leave_request.approved", "leave_request.rejected", "leave_request.cancelled",
        "expense_claim.submitted", "expense_claim.approved", "expense_claim.rejected", "expense_claim.reimbursed",
        "benefit_enrollment.enrolled", "benefit_enrollment.ended",
    ];

    /// <summary>
    /// The request body: a stable envelope around the event's own payload. Built once and stored on the delivery,
    /// so retries and redeliveries send exactly the same bytes (and therefore verify against the same signature input).
    /// </summary>
    public static string Body(Guid eventId, string eventType, Guid organizationId, DateTimeOffset occurredAt, string payloadJson)
    {
        var envelope = new JsonObject
        {
            ["id"] = eventId.ToString(),
            ["type"] = eventType,
            ["occurredAt"] = occurredAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["organizationId"] = organizationId.ToString(),
            ["data"] = JsonNode.Parse(payloadJson),
        };
        return envelope.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
}

/// <summary>
/// Outbox → webhooks, step one: for each committed event, queue one delivery row per matching subscription.
/// This runs INSIDE the outbox dispatcher's transaction, so it only writes rows — no HTTP here. If the sender were
/// called from this handler, a slow customer endpoint would hold a database transaction (and a row lock) open for
/// seconds and stall every other subscriber. The background sender picks the rows up afterwards.
/// </summary>
public sealed class WebhookEnqueuer(IAppDb db, TimeProvider clock) : IOutboxSubscriber
{
    public bool Handles(string eventType) => true;

    public async Task HandleAsync(OutboxEnvelope envelope, CancellationToken ct)
    {
        if (envelope.OrganizationId is not { } organizationId)
        {
            return; // platform-level events have no tenant and therefore no subscribers
        }

        // The tenant is pinned by the dispatcher, so this only sees the event's own organization.
        var subscriptions = await db.Set<WebhookSubscription>().Where(s => s.Status == WebhookSubscriptionStatus.Active).ToListAsync(ct);
        var matching = subscriptions.Where(s => s.Matches(envelope.EventType)).ToList();
        if (matching.Count == 0)
        {
            return;
        }

        // At-least-once delivery means this handler can run twice for one event. Skip what is already queued
        // (a unique index on (subscription, event) is the backstop if two dispatchers race).
        var ids = matching.Select(s => s.Id).ToList();
        var queued = await db.Set<WebhookDelivery>()
            .Where(d => d.EventId == envelope.MessageId && d.RedeliveryOfId == null && ids.Contains(d.SubscriptionId))
            .Select(d => d.SubscriptionId).ToListAsync(ct);
        var body = WebhookEvents.Body(envelope.MessageId, envelope.EventType, organizationId, envelope.OccurredAt, envelope.PayloadJson);
        var now = clock.GetUtcNow();
        foreach (var subscription in matching.Where(s => !queued.Contains(s.Id)))
        {
            db.Set<WebhookDelivery>().Add(WebhookDelivery.Create(organizationId, subscription.Id, envelope.MessageId, envelope.EventType, body, now));
        }
    }
}

public sealed class ManageWebhooks(IAppDb db, ICurrentUser currentUser, IAuditLog audit, ISecretProtector protector, IWebhookEnvironment environment, TimeProvider clock) : IUseCase
{
    public const int MaxSubscriptions = 20;

    public async Task<IReadOnlyList<WebhookSubscriptionDto>> ListAsync(CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        // Capped at MaxSubscriptions per organization by CreateAsync, so this list is bounded by construction.
        var subscriptions = await db.Set<WebhookSubscription>().OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).Take(MaxSubscriptions).ToListAsync(ct);
        return subscriptions.Select(ToDto).ToList();
    }

    public async Task<WebhookSecretIssued> CreateAsync(SaveWebhookCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        var filters = Validate(command);
        if (await db.Set<WebhookSubscription>().CountAsync(ct) >= MaxSubscriptions)
        {
            throw new ConflictException($"An organization can have at most {MaxSubscriptions} webhook subscriptions.");
        }

        var secret = NewSecret();
        var subscription = WebhookSubscription.Create(currentUser.OrganizationId, command.Url!.Trim(), command.Description, filters, protector.Protect(secret), secret[^4..]);
        db.Set<WebhookSubscription>().Add(subscription);
        audit.Record("webhook.created", nameof(WebhookSubscription), subscription.Id, $"Created webhook to {Host(subscription.Url)} for {subscription.EventTypes}");
        await db.SaveChangesAsync(ct);
        return new WebhookSecretIssued(subscription.Id, secret);
    }

    public async Task UpdateAsync(Guid subscriptionId, SaveWebhookCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        var subscription = await LoadAsync(subscriptionId, ct);
        var filters = Validate(command);
        subscription.Update(command.Url!.Trim(), command.Description, filters);
        audit.Record("webhook.updated", nameof(WebhookSubscription), subscription.Id, $"Updated webhook to {Host(subscription.Url)} for {subscription.EventTypes}");
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Issues a new secret; the old one stops working immediately. (Overlapping secrets are an exercise in the journal.)</summary>
    public async Task<WebhookSecretIssued> RotateSecretAsync(Guid subscriptionId, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        var subscription = await LoadAsync(subscriptionId, ct);
        var secret = NewSecret();
        subscription.SetSecret(protector.Protect(secret), secret[^4..]);
        audit.Record("webhook.secret_rotated", nameof(WebhookSubscription), subscription.Id, $"Rotated the signing secret for {Host(subscription.Url)}");
        await db.SaveChangesAsync(ct);
        return new WebhookSecretIssued(subscription.Id, secret);
    }

    public async Task PauseAsync(Guid subscriptionId, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        var subscription = await LoadAsync(subscriptionId, ct);
        subscription.Pause();
        audit.Record("webhook.paused", nameof(WebhookSubscription), subscription.Id, $"Paused webhook to {Host(subscription.Url)}");
        await db.SaveChangesAsync(ct);
    }

    public async Task ResumeAsync(Guid subscriptionId, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        var subscription = await LoadAsync(subscriptionId, ct);
        subscription.Resume();
        audit.Record("webhook.resumed", nameof(WebhookSubscription), subscription.Id, $"Re-enabled webhook to {Host(subscription.Url)}");
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid subscriptionId, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        var subscription = await LoadAsync(subscriptionId, ct);
        db.Set<WebhookSubscription>().Remove(subscription); // its delivery log goes with it (cascade)
        audit.Record("webhook.deleted", nameof(WebhookSubscription), subscription.Id, $"Deleted webhook to {Host(subscription.Url)}");
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Queues a <c>webhook.test</c> event for one subscription so its owner can check the endpoint and the signature.</summary>
    public async Task<Guid> SendTestAsync(Guid subscriptionId, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        var subscription = await LoadAsync(subscriptionId, ct);
        if (subscription.Status != WebhookSubscriptionStatus.Active)
        {
            throw new ConflictException("Re-enable the subscription before sending a test event.");
        }

        var now = clock.GetUtcNow();
        var eventId = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new { message = "This is a test event from Waypoint.", requestedBy = currentUser.DisplayName }, OutboxJson.Options);
        var delivery = WebhookDelivery.Create(subscription.OrganizationId, subscription.Id, eventId, WebhookEvents.Test, WebhookEvents.Body(eventId, WebhookEvents.Test, subscription.OrganizationId, now, payload), now);
        db.Set<WebhookDelivery>().Add(delivery);
        audit.Record("webhook.test_sent", nameof(WebhookSubscription), subscription.Id, $"Queued a test event for {Host(subscription.Url)}");
        await db.SaveChangesAsync(ct);
        return delivery.Id;
    }

    public async Task<PagedResult<WebhookDeliveryDto>> DeliveriesAsync(Guid? subscriptionId, WebhookDeliveryStatus? status, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        var deliveries = db.Set<WebhookDelivery>().AsQueryable();
        if (subscriptionId is { } id)
        {
            deliveries = deliveries.Where(d => d.SubscriptionId == id);
        }

        if (status is { } wanted)
        {
            deliveries = deliveries.Where(d => d.Status == wanted);
        }

        return await (
            from delivery in deliveries
            join subscription in db.Set<WebhookSubscription>() on delivery.SubscriptionId equals subscription.Id
            orderby delivery.CreatedAt descending, delivery.Id
            select new WebhookDeliveryDto(delivery.Id, subscription.Id, subscription.Url, delivery.EventId, delivery.EventType, delivery.Status, delivery.Attempts, delivery.CreatedAt,
                delivery.Status == WebhookDeliveryStatus.Pending ? (DateTimeOffset?)delivery.NextAttemptAt : null, delivery.LastAttemptAt, delivery.LastStatusCode, delivery.LastError,
                delivery.DurationMs, delivery.DeliveredAt, delivery.RedeliveryOfId != null)).ToPagedAsync(page, ct);
    }

    /// <summary>Queues the same event again as a NEW delivery row, so the log keeps what happened to the original.</summary>
    public async Task<Guid> RedeliverAsync(Guid deliveryId, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        var original = await db.Set<WebhookDelivery>().FirstOrDefaultAsync(d => d.Id == deliveryId, ct) ?? throw new NotFoundException("Delivery");
        if (original.Status == WebhookDeliveryStatus.Pending)
        {
            throw new ConflictException("This delivery is still being attempted.");
        }

        var subscription = await LoadAsync(original.SubscriptionId, ct);
        if (subscription.Status != WebhookSubscriptionStatus.Active)
        {
            throw new ConflictException("Re-enable the subscription before redelivering.");
        }

        var copy = WebhookDelivery.Create(original.OrganizationId, original.SubscriptionId, original.EventId, original.EventType, original.Body, clock.GetUtcNow(), original.RedeliveryOfId ?? original.Id);
        db.Set<WebhookDelivery>().Add(copy);
        audit.Record("webhook.redelivered", nameof(WebhookDelivery), copy.Id, $"Requested redelivery of {original.EventType} to {Host(subscription.Url)}");
        await db.SaveChangesAsync(ct);
        return copy.Id;
    }

    private IReadOnlyList<string> Validate(SaveWebhookCommand command)
    {
        var validator = new Validator().MaxLength(command.Description, "description", "Description", 200);
        if (WebhookUrlRules.Validate(command.Url, environment.AllowInsecureLoopback) is { } urlError)
        {
            validator.Add("url", urlError);
        }

        IReadOnlyList<string> filters = [WebhookSubscription.AllEvents];
        try
        {
            filters = WebhookSubscription.NormalizeEventTypes(command.EventTypes ?? []);
        }
        catch (Domain.Common.DomainException ex)
        {
            validator.Add("eventTypes", ex.Message);
        }

        validator.ThrowIfInvalid();
        return filters;
    }

    private async Task<WebhookSubscription> LoadAsync(Guid id, CancellationToken ct) =>
        await db.Set<WebhookSubscription>().FirstOrDefaultAsync(s => s.Id == id, ct) ?? throw new NotFoundException("Webhook subscription");

    private static string NewSecret() => "whsec_" + Tokens.NewToken();

    /// <summary>Audit summaries name the host only: a webhook URL's path or query can itself contain a credential.</summary>
    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "(invalid url)";

    private static WebhookSubscriptionDto ToDto(WebhookSubscription s) => new(
        s.Id, s.Url, s.Description, s.EventTypeList, s.SecretHint, s.Status, s.ConsecutiveFailures, s.LastSuccessAt, s.LastFailureAt, s.DisabledReason, s.CreatedAt);
}
