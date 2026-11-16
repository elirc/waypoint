# 34 — Webhooks and SSRF

> **You will learn:** how to turn committed events into HTTP calls without holding a database transaction open;
> how to sign a message so the receiver can trust it and reject replays; what server-side request forgery is and
> the four defences against it; and how to test all of that without touching the internet.
> **Code:** `src/Waypoint.Domain/Integrations/Webhooks.cs`, `src/Waypoint.Application/Integrations/Webhooks.cs`,
> `src/Waypoint.Infrastructure/Manage/WebhookDelivery.cs`, `src/Waypoint.Web/Components/Pages/Manage/WebhooksPage.razor`,
> `tests/Waypoint.UnitTests/Manage/IntegrationsAndReportingTests.cs`, `tests/Waypoint.IntegrationTests/Manage/WebhookTests.cs`.

## The problem

Customers want their own systems told when something happens in Waypoint: "a worker was activated — create the
laptop order". A *webhook* is that: the customer gives us a URL, and we POST a JSON message to it.

That sentence hides three hard problems.

1. **Reliability.** The customer's server will be down sometimes. We must retry, and never lose or invent an event.
2. **Trust.** Anyone can POST to the customer's URL. They need proof a message came from us, and is not an old
   one being replayed.
3. **Safety.** *We make an HTTP request to an address a customer typed in.* If they type
   `http://169.254.169.254/latest/meta-data/` — the address where cloud providers serve a machine's credentials —
   our server would fetch its own secrets and show the response in the delivery log. This is *server-side request
   forgery* (SSRF): using a server as a proxy to reach things only that server can reach.

## Options we considered

**Where the HTTP call happens**

- *Inside the outbox subscriber.* Simplest. Rejected, and the brief forbade it: the outbox dispatcher runs each
  message in a database transaction, holding a row lock. A receiver that takes ten seconds to answer would hold
  that transaction for ten seconds and stall every other subscriber.
- *Fire-and-forget after the use case commits.* Rejected: a crash between commit and send loses the event.
- **Two steps (chosen).** The subscriber (`WebhookEnqueuer`) only writes one `webhook_deliveries` row per
  matching subscription, in the dispatcher's transaction. A background `WebhookSender` does the HTTP afterwards.

**How the sender claims work**

- *`SELECT … FOR UPDATE`, send, update, commit.* A lock held during a network call — the thing we are avoiding.
- **A lease (chosen).** One statement sets `locked_until = now + 5 minutes` on due rows and returns their ids
  (`FOR UPDATE SKIP LOCKED` lets several instances share the queue). The HTTP call then happens with no
  transaction open. If the sender crashes mid-call, the lease expires and the row is claimed again. That is
  *at-least-once* delivery, which is why every request carries a stable `Waypoint-Event-Id` to de-duplicate on.

**How to store the signing secret**

- *Hashed, like an API key.* Impossible: we must compute an HMAC with the secret, so we need it back.
- *In clear.* A database dump would let an attacker forge messages to every customer.
- **Encrypted at rest (chosen)** with ASP.NET Core Data Protection behind a small port (`ISecretProtector`).
  The secret is shown once, when created or rotated; afterwards only its last four characters.

**How to stop SSRF**

- *Block-list host names* (`localhost`, `*.internal`). Necessary, hopeless alone: `attacker.example` can
  resolve to `10.0.0.5`.
- *Resolve the name, check the IP, then let the HTTP client connect.* Closer — but the client resolves the name
  *again*. An attacker's DNS server answers "8.8.8.8" to our check and "127.0.0.1" a millisecond later to the
  client. This is *DNS rebinding*, a time-of-check/time-of-use bug.
- **Resolve, check, and connect to the checked address (chosen).** `SocketsHttpHandler.ConnectCallback` gives us
  the moment of connection: we resolve there, require *every* address to be public, and open the socket to those
  addresses ourselves. There is no second lookup to race.

## What we built and in what order

1. **The pure parts, with tests first**: `WebhookSignature` (sign and verify), `WebhookUrlRules.Validate` and
   `IsPublicAddress`. Thirty-odd address cases — private ranges, link-local, carrier-grade NAT, IPv4-mapped IPv6,
   NAT64 — are cheap to test as pure functions and expensive to get wrong.
2. **Subscription and delivery entities**: filters (`*`, `worker.*`, exact), backoff (1 min, 5 min, 30 min, 2 h,
   6 h, then failed), auto-disable after 10 consecutive failures.
3. **The enqueuer**, idempotent because the outbox may deliver twice: it skips what is queued, and a unique
   index on (subscription, event) backs that up.
4. **The transport** (`GuardedWebhookTransport`) — the only code in Waypoint that calls a customer's URL:

   ```csharp
   var forbidden = addresses.FirstOrDefault(a => !IsAllowed(a));
   if (forbidden is not null)
       throw new WebhookBlockedException($"'{host}' resolves to {forbidden}, which is a private, loopback, link-local or reserved address.");
   var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
   await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);   // the vetted addresses, never the name
   ```

   Around it: https only, `AllowAutoRedirect = false`, no proxy, no cookies, no decompression, one timeout for
   the whole exchange, and we stop reading the response at 64 KB.
5. **The sender and worker**, then the page.

The signature header is `Waypoint-Signature: t=<unix seconds>,v1=<hex HMAC-SHA256 of "t.body">`. The timestamp is
*inside* the signed text. A receiver rejects anything older than five minutes; an attacker who captured a message
cannot refresh `t` without the secret.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| Private IP typed as the URL | `WebhookUrlRules.Validate` at registration | `Unsafe_urls_are_refused_when_a_subscription_is_registered` (12 cases) |
| Public name resolving to a private IP | resolve-and-pin in the connect callback | `A_public_looking_name_that_resolves_to_an_internal_address_is_blocked` (fake DNS) |
| One private address among public ones | all addresses must pass | `One_internal_address_among_public_ones_is_enough_to_block` |
| `302 → http://10.0.0.5/` | redirects never followed | `Redirects_are_not_followed_and_oversized_or_slow_responses_are_cut_off` |
| Endless or slow response | byte cap and total timeout | same test |
| A bad URL already in the table | the transport re-validates on every send | `Sender_refuses_private_targets_even_if_a_subscription_row_points_at_one` |
| Outbox delivers an event twice | enqueue is idempotent | `Outbox_event_is_queued_once_per_matching_subscription…` |
| Body changed, or replayed later | HMAC over `t.body`, tolerance window | `A_receiver_accepts_a_fresh_untampered_message_and_nothing_else` |
| Endpoint dead for days | backoff, then auto-disable and a notification | `Sustained_failure_disables_the_subscription…` |

**No test calls the internet.** Integration tests start a real HTTP server on `127.0.0.1` inside the test
(`WebhookListener`) and send through the real transport with the Development-only loopback switch on. DNS is a
function passed to the transport, so "a name that resolves to 10.0.0.5" is one lambda.

## What actually went wrong while building it

- **Four deliveries finishing at once lost results.** The sender works four deliveries in parallel. When all four
  belong to one subscription, all four update its failure counter, and three hit the optimistic-concurrency check.
  The first version retried twice. Working it through on paper: with four contenders one commits per round, so
  the fourth needs four rounds — it would have given up, and its result would have been lost until the lease
  expired. Now it retries up to eight times with a short random pause. The auto-disable test sends twelve failing
  deliveries through this path.
- **The claim query had to avoid the tenant filter without switching it off.** Deliveries are tenant-scoped; the
  sender serves all tenants. `IgnoreQueryFilters()` is banned. The claim is therefore one narrow SQL statement
  returning only ids (as a `"delivery:organization"` string, because mapping an ad-hoc two-column type through the
  snake_case naming convention was not something to bet on), and each row is then loaded normally with its
  tenant pinned.
- **A seed that would have phoned home.** The first plan for the demo seeder had an *active* subscription to a
  realistic-looking host. In the demo the background sender would have POSTed to it on the first event. It was
  caught while planning the seed data, not by a test: the seeded subscriptions are paused or disabled, on a
  `.test` domain that can never resolve.
- **Connection errors would have said nothing useful.** `HttpClient` wraps a failed connect, and the outer
  message is generic. While writing the "name does not resolve" test it became clear the delivery log would not
  show the cause, so the transport records the innermost message ("did not resolve", "actively refused").
- **A walkthrough check that was wrong, not the product.** The browser walk-through reported "delivery log does
  not show Delivered". The selector had matched the subscription's row (which also contains the text
  `webhook.test`) instead of the delivery's. The delivery had arrived, signed, in about two seconds.

**Known gaps:** the Data Protection key ring must be persisted and shared between instances in production (by
default each machine has its own keys, and a second instance could not decrypt secrets); rotating a secret
invalidates the old one at once, with no overlap period; and the delivery log is never pruned.

## Working with an agent on this

The brief was unusually precise here — "https only, resolve and reject private/link-local/loopback addresses, no
redirects, short timeout, response size cap" — and added, in the task message, that tests "must not call the
public internet". Security requirements are the place to be that specific: an agent asked for "SSRF protection"
will produce a host-name block-list and call it done.

What the agent added beyond the list: rejecting a name if *any* resolved address is private, NAT64 and 6to4
unwrapping, and re-validating at send time.

A prompt worth reusing:

> "You are attacking this feature. You control a DNS server and a public web server. List five ways to make our
> server send a request to 127.0.0.1 or 169.254.169.254, and for each one name the line of code that stops you."

## Exercises

- **Junior:** add a `Waypoint-Timestamp` header with the same value as `t`. Done when the delivery test asserts
  it and the help text on the page mentions it.
- **Mid-level:** support two valid secrets during rotation (old and new for 24 hours) by sending two `v1=`
  signatures. Watch for: `Verify` must accept either, where the old ciphertext lives and when it is destroyed,
  and what the audit log says.
