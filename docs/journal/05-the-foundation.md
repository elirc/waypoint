# 05 — The foundation, decision by decision

> **You will learn:** how to model money, identity, sessions and events so that whole classes of bug
> cannot happen; how a server-rendered Blazor form really works; and how nine real defects in the
> foundation were found before anyone built on it.
> **Code:** `src/Waypoint.Domain/Common/`, `src/Waypoint.Domain/Identity/`,
> `src/Waypoint.Application/Identity/`, `src/Waypoint.Infrastructure/`, `src/Waypoint.Web/Auth/`,
> `src/Waypoint.Web/Components/AppPage.cs`, `tests/Waypoint.IntegrationTests/Foundation/`.

## The problem

The foundation is everything two or more modules need. Each piece below is small. Each also encodes a
decision that would be very expensive to change later, so each gets its alternatives.

## Money

```csharp
public readonly record struct Money
{
    public Money(decimal amount, string currency) { … }      // currency validated against ISO 4217
    public Money Rounded() => …                               // 2 places for USD, 0 for JPY, 3 for KWD
    public static Money operator +(Money a, Money b) => …     // throws if the currencies differ
    public Money ConvertTo(string toCurrency, decimal rate) => new Money(Amount * rate, toCurrency).Rounded();
}
```

Three rules are built into the type so no caller can break them:

1. **`decimal`, never `double`.** `0.1 + 0.2` is not `0.3` in binary floating point. Over a payroll of
   thousands of payslips those errors become real discrepancies an auditor will find.
2. **You cannot add dollars to euros.** The `+` operator throws. Conversion is always explicit and
   always carries a rate.
3. **Rounding knows the currency.** Yen has no cents. A system that assumes two decimal places bills a
   Japanese payroll at one hundredth of its value — or a hundred times it. `ToMinorUnits()` (the
   integer a payment provider wants) uses each currency's own exponent, and the tests include JPY and
   the three-decimal Kuwaiti dinar precisely because they break the assumption.

*Rejected:* storing integer minor units everywhere (exact, and what payment APIs use — but every
intermediate tax calculation needs fractions, so you convert back and forth constantly); a bare
`decimal` with the currency "known from context" (the context is always wrong eventually).

In the database a `Money` property is two columns (`compensation_amount`, `compensation_currency`),
mapped as an EF Core *complex type* so it is a value, not a row with identity.

## Entities, ids and concurrency

Every entity gets a `Guid` id created in code with `Guid.CreateVersion7()`, creation and update
timestamps stamped by the persistence layer, and a `Version`.

- **UUID version 7** ids are time-ordered, so they index nearly as well as integers, while still being
  generated before the row is saved (useful when one transaction creates related rows) and
  unguessable enough that URLs do not reveal how many customers exist. *Rejected:* database identity
  integers (enumerable in URLs: `/workers/1042` invites trying `/workers/1043`); random UUIDv4
  (scatter across the index).
- **`Version` is PostgreSQL's `xmin`**, a hidden column the database changes on every row update.
  EF Core includes it in the `WHERE` of each `UPDATE`; if someone else changed the row since you read
  it, zero rows match and `DbUpdateConcurrencyException` is thrown. Two finance managers approving the
  same payroll run cannot both win. *Rejected:* pessimistic locks held across a web request (a user
  who goes to lunch holds the lock).

## Identity, roles and permissions

`User` is a login. `Organization` is a customer. `Membership` joins them with a **role**. One person
can belong to several organizations with different roles — an accountant serving three clients.

Permissions are strings (`payroll.approve`). A static table maps each role to its permissions
(`Permissions.cs`). Code never asks "is this user an admin?"; it asks "does this user hold
`payroll.approve`?" That one indirection means changing who may do what is a one-line change in one
file, and a test pins the important separations — HR cannot approve payroll, finance cannot hire.

*Rejected:* customer-configurable roles stored in the database. Enterprises do ask for it. It is also
a product in itself (role editor, migration when permissions are added) and makes every permission
check a query. The permission *strings* are already the right abstraction, so adding custom roles
later changes one lookup, not every call site.

> **Integration note (17 Nov 2026).** This table had a design error that no test caught: it gave the client's
> finance role `billing.manage`, so a client could record its *own* payment and release payroll unfunded. Some
> permissions belong to the provider, not to any customer role; they are now "platform-operated". Chapter 91
> tells the story — it is the best example in this journal of a bug that is a wrong model of the business rather
> than a wrong line of code.
**The check lives in the use case, not the page.** A page attribute hides a page; the API calls the
same use case and has no page. So the first line of nearly every use case is
`currentUser.Require(Permissions.X)`, and the test `Api_enforces_permissions_in_the_use_case_not_just_the_page`
proves the API refuses what the page hides.

## Sessions

Signing in sets an encrypted, HttpOnly, `SameSite=Lax` cookie containing the user id, organization,
role and a **security stamp**. Reading claims from the cookie costs no database query.

The catch: a cookie is a *cached copy* of the membership. Demote someone and their cookie still says
`Admin` for eight hours. So `Membership` carries a stamp that changes whenever the role changes, and
at most every 30 seconds the cookie's stamp is compared with the database's (`SessionCookies.ValidateAsync`).
Role changes and removals take effect within half a minute, for one cheap query per user per 30 seconds.

*Rejected:* a database lookup on every request (correct, and a query per request per user);
JWTs in local storage (readable by any script on the page, and cannot be revoked without building
the same stamp check anyway).

### Hardening the login

- **One answer for every failure.** Wrong password, unknown email and locked account all produce the
  same message, so the form cannot be used to discover who has an account.
- **Same *time* for every failure.** For an unknown email the code still verifies the password against
  a decoy hash. Otherwise "unknown" answers faster than "wrong password", and timing leaks what the
  message hides.
- **Lockout** after five failures for fifteen minutes, **rate limiting** of ten credential posts per
  minute per IP address. The first stops guessing one account; the second stops spraying many.
- **Return-URL check.** After login we redirect only to a local path, never to `https://evil.example`.

### Tokens that are shown once

Invitation links and API keys are random 256-bit secrets. The database stores only their SHA-256
hash; the raw value exists in the link or is displayed exactly once. Someone who steals the database
cannot use what they find. (A fast hash is correct here — unlike a password, a random 256-bit value
cannot be guessed, so slowness buys nothing.)

## The outbox

When a worker becomes active, other things must happen: create a leave balance, call a customer's
webhook. Doing them inside the same code path fails badly — if the webhook call throws, did the
activation happen? If we call the webhook and *then* the database commit fails, we announced
something that never occurred.

The outbox pattern:

1. The entity records an event (`Raise(new WorkerActivated(…))`).
2. `SaveChanges` writes the worker row **and** an `outbox_messages` row in **one transaction**. Either
   both exist or neither does.
3. A background dispatcher reads unprocessed messages and hands each to its subscribers, then marks
   it processed.

```sql
SELECT * FROM outbox_messages WHERE id = @id AND processed_at IS NULL FOR UPDATE SKIP LOCKED
```

`FOR UPDATE SKIP LOCKED` is the detail that makes it safe to run several copies of the application:
each locks the message it is working on, and the others skip it instead of waiting or duplicating.

Delivery is **at least once**: a crash after the subscribers ran but before the "processed" mark means
the message is delivered again. So every subscriber must be **idempotent** — creating a leave balance
must first check whether one exists. This is the most important sentence in the system's event
design and it is in the interface's documentation, in `CLAUDE.md` and in the briefs.

*Rejected:* a message broker (RabbitMQ, a cloud queue). The outbox is still needed to get messages
into the broker reliably, so the broker is an addition, not a replacement — and one more thing to run.

## How a page works (Blazor static SSR)

Every page inherits `AppPage`. The lifecycle is short and worth memorising:

- **GET** → `OnInitializedAsync` runs → the page loads data through a use case (`LoadAsync`) → HTML.
- **POST** → `OnInitializedAsync` runs **again, first** → then the handler of the named form runs
  (`SubmitAsync`) → on success, redirect (`RedirectWithFlash`); on failure, re-render with messages.

Redirect-after-POST (the PRG pattern) means refreshing the browser never resubmits a form. A success
message cannot survive a redirect by itself, so `Flash` stores it in a one-minute cookie that the
next page load displays and removes.

Validation errors come back from the use case as a dictionary keyed by field name; the `Field`
component shows each next to its input. There is no second copy of the rules in the UI.

## How it can go wrong

| Failure | Guard | Proof (in `FoundationTests.cs` unless noted) |
|---|---|---|
| Yen treated as having cents | Currency-aware rounding | `MoneyTests` (unit) |
| Login reveals which accounts exist | Uniform message, decoy hash | `Wrong_password_and_unknown_email_get_the_same_answer` |
| Password guessing | Lockout + rate limit | `Account_locks_after_repeated_failures…` |
| Open redirect after login | Local-path check | `Login_ignores_an_external_return_url` |
| Forged logout from another site | Antiforgery token | `Logout_requires_an_antiforgery_token…` |
| Removed admin keeps access | Security stamp revalidation | `Removed_member_loses_access…` |
| Stolen database yields usable API keys | Only hashes stored | `Api_key_authenticates…` asserts the stored value is not the token |
| Event announced for a change that rolled back | Outbox in the same transaction | `Domain_events_are_stored_with_the_change…` |
| Event delivered twice by two instances | `SKIP LOCKED` + processed flag | same test dispatches twice and expects one delivery |

## What actually went wrong while building it

All of these happened. None was found by reading the code; all were found by building, running or
testing it. They are listed in the order they appeared.

1. **NuGet's "latest" needed a newer SDK than the machine had** (chapter 02). *Lesson: pin versions; note why.*

2. **A loop variable named `code` broke a Razor file.** `@foreach (var (code, name) in …)` followed by
   `value="@code"` — and `@code` is the Razor directive that starts a code block. The compiler's error
   pointed at the right line with a misleading message. *Lesson: when an error message makes no sense,
   look for a name collision with the framework.*

3. **Every integration test failed with "connection string not initialized".** The connection string
   was read *when services were registered*. The test host adds its configuration *afterwards*. The
   value captured was the empty default. Fixed by reading it lazily, when a database context is
   actually created. *Lesson: read configuration at use time, not at registration time. This is also
   what makes configuration reloadable in production.*

4. **API errors came back as 500 instead of 403/404.** The exception handler checked "is this an
   `/api` request?" using `Request.Path`. By the time handlers run, the middleware has already
   rewritten the path to `/error`. The original path is on `IExceptionHandlerPathFeature`.
   *Lesson: inside error handling, the request is no longer the request you think it is.*

5. **A correct 404 was turned into a 500 by the framework.** The exception middleware assumes a 404
   from a handler means the error page is missing, and throws. One option
   (`AllowStatusCode404Response`) says "I meant it".

6. **A security header appeared twice with two different values.** We set `X-Frame-Options: DENY`.
   The antiforgery system, seeing a form, added `SAMEORIGIN`. Browsers treat conflicting values
   unpredictably. Fixed by setting our headers at the last moment (`Response.OnStarting`), so ours
   win. *Lesson: assert on headers in a test — you cannot see this in a browser.*

7. **A valid API call returned an empty 400.** The JSON body contained `"role": "Admin"`; the default
   serializer expects enums as numbers. Fixed by registering the string-enum converter, and by making
   empty API errors render as problem-details JSON instead of an HTML page. *Lesson: decide your wire
   format for enums on day one; numbers silently change meaning when an enum is reordered.*

8. **Redirect assertions failed on `https://localhost/dashboard` vs `/dashboard`.** Blazor emits
   absolute redirect URLs. A test helper (`RedirectPath()`) now normalises them, and `CLAUDE.md`
   warns the agents. *Lesson: when a helper would save every future test author the same confusion, write it.*

9. **One test failed intermittently — twice in its first seven runs.** This is the important one.

   The same test (revoking an API key) passed in some runs and failed in others, with no code change
   that touched it. The lazy conclusion is "flaky test; re-run". Instead the suite was
   run in a loop until it failed again with full logging. The log said `Connection is not open` on a
   plain `SELECT`. A connection does not close itself in the middle of a request, so *something else
   was using it*.

   The layout (the frame around every page) ran a query for the unread-notification badge. The page
   inside it ran its own query. Blazor initialises both and does not wait for the first to finish
   before starting the second. Both used the request's single database context, which supports one
   operation at a time. Usually the first finished before the second started. Sometimes not.

   The fix was to give the badge its own short-lived scope, and to add a rule: *only the page calls
   use cases, one at a time.* In production this bug would have appeared as rare, unreproducible
   500 errors under load — the most expensive kind.

   *Lesson: an intermittent failure is a real bug with a timing condition. "It passed when I re-ran
   it" is evidence the bug exists, not evidence it is gone. After the fix the full suite was run six
   times in a row before anything was built on top.*

The ninth item is why the build order in chapter 04 matters. Had three agents started on this
foundation an hour earlier, each would have met the bug as a mystery in *their* code.

## Working with an agent on this

The foundation was written by the orchestrator, not delegated, because it is the part where one
mind holding the whole design is worth more than speed. Where a model helps most at this stage is
as an adversary:

> "Here is the login use case. List the ways an attacker learns something they should not, or does
> something they should not, without knowing a password. For each, say whether the code prevents it
> and which test proves it."

The decoy-hash timing defence and the return-URL check both belong to the class of thing that
question surfaces.

## Exercises

- **Junior:** `Money` knows 19 currencies. Add the Thai baht (2 decimals) and the Bahraini dinar
  (3 decimals). Extend the theory tests. Which existing test would have caught you giving the dinar
  2 decimals?
- **Junior:** The login lockout is fixed at 5 attempts / 15 minutes. Make both configurable. Notice
  which layer the configuration belongs in and why the *domain* method should receive the values as
  parameters rather than read configuration itself.
- **Mid-level:** Session revalidation trusts a 30-second in-memory cache. With two application
  instances, a removed admin can keep access for up to 30 seconds on each. Is that acceptable? Design
  a "sign out everywhere now" feature for the case where it is not, and say what it costs per request.
- **Mid-level:** The outbox retries a failing message eight times with backoff, then marks it dead.
  Design the operator's view of dead messages: what information they need to decide between "retry"
  and "discard", and what must be true of subscribers for "retry" to be safe.
