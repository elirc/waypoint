# 23 — Contractor invoices and payments

> **You will learn:** how to scope an approval to "my direct reports" inside a query; how to put a payment
> provider behind a *port* and never call it from a web request; what an *idempotency key* is and why the
> database must enforce it; what changes when the simulated provider is replaced by a real one.
> **Code:** `src/Waypoint.Domain/Pay/ContractorInvoice.cs`, `Payment.cs`,
> `src/Waypoint.Application/Pay/ContractorInvoices.cs`, `Payments.cs`,
> `src/Waypoint.Infrastructure/Pay/PayAdapters.cs`, `src/Waypoint.Web/Components/Pages/Pay/MyPayPage.razor`,
> `ContractorInvoicePage.razor`, `tests/Waypoint.IntegrationTests/Pay/ContractorInvoiceTests.cs`.

## The problem

A contractor is not on payroll. They send an invoice; somebody who knows the work checks it; finance pays
it. Three people, three permissions:

- the **contractor** submits (self-service: no permission, but they must be a contractor);
- their **manager**, or finance, approves or rejects with a reason (`contractor_invoices.approve`);
- **finance** pays (`contractor_invoices.pay`).

Example. Mateo is a mobile developer in Brazil on USD 55.00 an hour and reports to Emily. He submits
`MS-2026-10` for 190 hours. Emily rejects it: "190 hours is more than we agreed — the cap is 160." Mateo
resubmits *the same invoice number* with 152 + 8 hours: 160 × 55.00 = USD 8,800.00. Emily approves. Farid
pays. The provider declines the transfer (wrong bank details). Farid retries the next day; it goes through.
Mateo must have been paid exactly once, and USD 8,800.00, not 10,450.00.

## Options we considered

**What a contractor may type.** *Chosen:* an hourly contractor enters a description and hours; the rate
comes from their contract (`Worker.Compensation`) on the server. A unit price in the request is ignored. A
monthly contractor gets the monthly fee pre-filled and may add other lines.
- *Rejected: free-form lines for everyone.* Simpler, and the reviewer would have to compare every rate with
  the contract by hand. The system already knows the rate; asking a human to re-check it is how errors get
  through.
- *Rejected: reject the request if a rate is sent.* Strict, but the page for a monthly contractor *does*
  send unit prices; one rule ("the contract decides for hourly") is easier to explain than two form
  contracts.

**The manager's scope.** A people manager holds the approve permission, but only for their direct reports
(`Worker.ManagerWorkerId`). *Chosen:* one extension method that every staff query goes through:

```csharp
public static IQueryable<ContractorInvoice> VisibleTo(this IQueryable<ContractorInvoice> invoices, ICurrentUser user, IAppDb db)
{
    if (!IsScopedToReports(user)) return invoices;
    var managerWorkerId = user.WorkerId ?? Guid.Empty;                       // no worker record → manages nobody
    var reports = db.Set<Worker>().Where(w => w.ManagerWorkerId == managerWorkerId).Select(w => w.Id);
    return invoices.Where(i => reports.Contains(i.WorkerId));
}
```

The list, the tab counts and the dashboard to-do all use it; the detail and review use cases use its
single-record twin and answer **404**, not 403, for an invoice outside the scope.
- *Rejected: filter in the page* (load everything, hide rows). The API would still return everything.
- *Rejected: a separate permission per report.* That is access-control lists; the organisation chart
  already holds the answer.

**Duplicates.** *Chosen:* a friendly pre-check (field error on the invoice number) plus a unique index on
(organization, contractor, invoice number) that excludes rejected invoices. The pre-check gives the good
message; the index is what actually stops a double click.
- *Rejected: the pre-check alone.* Two requests that arrive together both pass it.
- *Rejected: the index alone.* Correct, but the user sees "conflict" instead of "you have already
  submitted invoice MS-2026-10".

**How a payment is sent.** This is the important one.

*Chosen:* the "Pay" use case does **not** talk to the provider. In one transaction it inserts a `Payment`
row in status `Pending` (with its unique idempotency key) and an outbox event, and returns. An outbox
subscriber, `PaymentProcessor`, picks the event up, calls `IPaymentGateway`, and records the result.

- *Rejected: call the provider inside the use case, then save.* If the save fails after the provider said
  yes, the money has moved and we have no record of it. If the request times out, the user clicks again.
- *Rejected: save `Pending`, call the provider, save the result — all in the request.* Better (the intent
  is durable before the call), and a fine design for a small system. It was rejected because the working
  agreement says external calls happen after commit or from an outbox subscriber, and because a provider
  that takes 20 seconds would hold a web request and a database connection for 20 seconds.
- *Rejected: a background job that polls for `Pending` payments.* Equivalent in effect; the outbox already
  exists, already retries with backoff, and already runs handlers under the right tenant.

**The provider itself.** *Chosen:* a port, `IPaymentGateway.SendAsync(PaymentInstruction) → PaymentResult`,
with a simulated implementation in Infrastructure. The port's contract has one sharp edge on purpose:

> A `PaymentResult` is a *definite* answer — succeeded, or declined. "I do not know" (timeout, 5xx) is not a
> result. It is an exception, nothing is recorded, and the caller retries **with the same key**.

- *Rejected: a third result value, `Unknown`.* Then every caller needs a branch for it, and somebody will
  treat it as a failure and let the user "retry" with a new payment.

## What we built and in what order

1. **`ContractorInvoice.Submit`** as a factory that builds the invoice and its lines together and computes
   the total from rounded lines (hours × rate, rounded per line).
2. **`Payment`** with `KeyFor(purpose, targetId)`, and the rule that a retry reuses the row:

   ```csharp
   var key = Payment.KeyFor(PaymentPurpose.ContractorInvoice, invoice.Id);
   var payment = await db.Set<Payment>().FirstOrDefaultAsync(p => p.IdempotencyKey == key, ct);
   if (payment is null)                         { payment = Payment.ForContractorInvoice(invoice, country, userId, now); db.Set<Payment>().Add(payment); }
   else if (payment.Status == PaymentStatus.Pending) throw new ConflictException("A payment for this invoice is already being processed.");
   else                                           payment.Retry(userId, now, raiseRequest: true);   // throws if it already succeeded
   await db.SaveOrConflictAsync("A payment for this invoice is already being processed.", ct);       // the unique index decides a race
   ```
3. **The simulated gateway with an honest memory.** `SimulatedPaymentLedger` is a singleton that remembers
   which keys it has executed — as the real provider's servers would. A key that was executed returns its
   stored result and is never executed again. Tests script outcomes per key: `Decline`, `Timeout`, and the
   nasty one, `SucceedThenLoseResponse` (the money moves, then the call throws).
4. **`PaymentProcessor`** — sends pending payments, marks the invoice paid, notifies the contractor. It
   only ever sends rows that are `Pending`, so running it twice for the same event is harmless.
5. **The pages.** `/me/pay` shows a contractor their invoices and the submit form (with optional
   attachment through `IFileStorage`; the file's owner is the contractor and staff need the read
   permission). `/contractor-invoices` is the staff list with status tabs; the detail page shows only the
   actions the viewer may take.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| The same invoice submitted twice | pre-check + partial unique index | `The_same_invoice_number_cannot_be_submitted_twice_unless_the_first_was_rejected` (sequential → 400 on the field; 4 parallel → exactly one created) |
| A forged or mistyped hourly rate | rate taken from the contract | `Submit_approve_pay_through_the_pages` posts `UnitPrice=999`; the total is still 82.5 × 55.00 |
| A manager approves outside their team | `VisibleTo` / `ManagesAsync` → 404 | `A_people_manager_only_sees_and_reviews_invoices_of_their_own_reports` |
| Someone approves their own invoice | explicit check + scope | `Nobody_reviews_their_own_invoice_even_with_the_permission` |
| Five clicks on "Pay" | unique idempotency key | `Paying_twice_in_any_way_moves_money_once` (5 parallel → 1 accepted, 4 conflicts, 1 row, provider called once) |
| The provider declines | payment `Failed`, invoice stays `Approved`, finance notified, retry reuses the key | `A_declined_payment_can_be_retried_and_a_lost_answer_does_not_pay_twice` |
| The provider pays but the answer is lost | exception → nothing recorded → outbox retries with the same key → provider replays its answer | same test: 3 calls to the provider, executed once, one `Payment` row |
| A renamed `.exe` uploaded as a PDF | content-type allow-list in the use case, magic-number check in storage | `An_attachment_is_stored_privately_and_wrong_file_types_are_refused` |
| Another contractor downloads the attachment | file owner + required permission → 404 | same test |

## What a real payout provider changes

The simulation answers immediately and definitively. A real provider (a bank API, a payouts platform) does
neither, and the design above was shaped so that the differences land in few places.

1. **The synchronous answer is only "accepted".** `SendAsync` would return a provider id and the payment
   would stay `Pending` ("processing"). A new status or a sub-status is needed, and "paid" must not be
   shown to the contractor yet.
2. **The outcome arrives by webhook**, minutes or days later: `payout.paid`, `payout.failed`,
   `payout.returned`. That needs a public endpoint that verifies the provider's signature, stores the raw
   event, de-duplicates by the provider's event id (webhooks are also delivered at least once, and out of
   order), and then applies it — `RecordSuccess` / `RecordFailure` are already idempotent for this reason.
3. **Reconciliation.** Webhooks get lost. A daily job must list the provider's payouts and settlements and
   compare them with our `Payment` rows in both directions: ours that they do not know (never sent?) and
   theirs that we do not know (sent twice? sent by hand?). Every mismatch is a ticket for a human.
4. **Settlement delay and returns.** "Paid" at the provider is not "arrived". A payout can be *returned*
   by the beneficiary bank days after success. `Succeeded` can therefore no longer be terminal: a
   `Returned` state reopens the invoice, and anything billed to the client for it needs a credit note
   (chapter 24).
5. **The idempotency key becomes a header** on the provider call, and its retention window matters: many
   providers forget keys after 24 hours. A retry after that window must first *query* the provider for the
   original payout instead of sending again.
6. **Bank details and compliance.** Beneficiary details must be collected, validated and encrypted;
   sanctions screening and payout limits sit before the call. None of that exists here.
7. **Fees and FX at the provider.** If the provider converts currency, the amount that arrives differs from
   the amount sent, and the provider's rate — not ours — is the fact to record.

What does *not* change: the use case that records the intent, the unique key, the processor's "only send
what is pending" rule, and the tests that script a lost response.

## What actually went wrong while building it

- **Amounts were printed with the database's four decimals.** The first CSV export downloaded from the
  running app read `7166.6700` and `1.07120000`: `decimal.ToString()` prints the scale the value arrived
  with, and sums come back from PostgreSQL with the column's scale (`numeric(19,4)`). The same mistake was
  then found in the invoice form, whose first line is pre-filled from the contract fee as `4800.0000`, and in
  the "amount received" field on the billing page. No test had failed, because no test looked at the
  characters. Amounts written into files or form fields now go through one function that uses the currency's
  own number of decimals ("4800.00", "150000" for yen), and the tests assert the exact text.
- **A contractor could land on a page whose back link they may not open.** The detail page has two routes
  (`/contractor-invoices/{id}` for staff, `/me/pay/invoices/{id}` for the contractor) and one use case that
  authorizes both. Clicking through as Sofia showed that the staff URL displayed her own invoice — correct —
  with a "back" link to the staff list — forbidden. The page now treats anyone without the read permission
  as the self-service view, whichever URL they used.
- **A duplicate bank reference was reported as the wrong error** (billing side, same family of bug):
  re-entering a transfer of 5,000 against an invoice with 2,195.10 outstanding answered "only 2,195.10 is
  outstanding" instead of "already recorded", because the amount was validated before the reference was
  looked up. A test expected 409 and got 400. The duplicate check now runs first.

Two traps that were seen in time, recorded because the wrong version is the natural one to write:

- *Notifying "everyone who can approve".* `NotifyPermissionAsync(contractor_invoices.approve, …)` is the
  obvious call when an invoice is submitted. Every people manager holds that permission, so each of them
  would be told about an invoice only one of them can open. The notification goes to finance (the pay
  permission) plus the contractor's own manager.
- *Treating an unreadable number as an empty row.* The page parses the quantity text itself, and the use
  case skips rows that are completely empty. Mapping "lots" to `null` would make a half-filled row look
  empty. Unparseable text becomes `-1`, which fails the "greater than zero" rule on that row; the form test
  posts the word "lots" and expects "Enter the hours worked."

## Working with an agent on this

The brief said: *"Payments behind a port … deterministic simulated implementation (configurable failure for
tests) … retry of failed payments without double-paying."* The phrase to notice is "configurable failure
for tests". A simulated gateway that always succeeds makes every payment test pass and proves nothing.
The valuable failure — success with a lost response — is not one an agent will think of unprompted from
the word "failure"; ask for it by name.

The second instruction that mattered came from the working agreement, not the brief: external calls happen
after commit or from an outbox subscriber. Without it, the shortest path is to call the gateway inside the
use case, and everything looks fine in a demo.

How it was verified: 10 integration tests for the contractor flow (including the parallel ones), and
clicking through as Sofia (contractor), Emily (manager) and Farid (finance) in the running app with the
background outbox worker actually running.

A prompt you can reuse:

> Put <external call> behind an interface with exactly two definite results; unknown outcomes must throw.
> Write a fake that remembers which idempotency keys it executed and can be scripted per key to: decline,
> time out, and succeed-then-throw. Then write a test for each script that asserts (a) our record's final
> state, (b) how many times the fake was called, and (c) that it executed at most once.

## Exercises

- **Junior:** Show the payment history on the contractor's invoice page more clearly: when a payment failed
  and was retried, display "attempt 2 of 2 succeeded". The data (`Attempts`, `FailureMessage`) is already
  in `PaymentDto`. *Done when:* an integration test that scripts one decline sees the text after the retry,
  and the page still works at 375 px wide.
- **Mid-level:** Make the gateway asynchronous. `SendAsync` returns "accepted" with a provider id; add a
  `POST /webhooks/payments` endpoint that receives `paid` / `failed` with an event id and a signature.
  Decide: where the event-id de-duplication lives, what the contractor sees between "accepted" and "paid",
  and how the payroll run's "all payments succeeded → paid" rule works when results arrive one by one and
  possibly on two servers at once. Write the test where the `paid` webhook arrives twice and the test where
  it arrives *before* our own transaction that recorded "accepted" has committed.
