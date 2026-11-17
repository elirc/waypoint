# 25 — Money movement: the failure modes, one by one

> **You will learn:** a checklist of the ways software pays the wrong amount, twice, or not at all; the
> three layers of defence this module uses against each; which failures are *not* covered here, stated
> plainly; why "the tests pass" and "it works" turned out to be different things six times in this build.
> **Code:** this chapter ties together chapters 20–24. The guards live in `src/Waypoint.Domain/Pay/`,
> `src/Waypoint.Application/Pay/Payments.cs` and `PaySupport.cs`; the proofs in
> `tests/Waypoint.IntegrationTests/Pay/`.

## The problem

Most bugs cost someone a few minutes. A money bug costs money, and often cannot be undone: a salary paid
twice has to be asked back from a person; an invoice with the wrong total is already in the client's
accounts. So for this module the question for every operation is not "does it work?" but "what happens
when it is run twice, half-run, run by two people at once, or run with yesterday's data?"

One concrete timeline, which the tests reproduce exactly:

```text
10:00:00  Farid clicks "Pay" on Mateo's invoice (USD 8,800.00).
10:00:00  We record: Payment{Pending, key = contractor_invoice:<id>} + outbox event.        (committed)
10:00:02  The processor calls the provider with that key. The provider moves the money.
10:00:03  The network drops the response.  → We do not know whether Mateo was paid.
10:00:03  Farid sees "payment is being processed" and clicks "Pay" again. → 409, nothing new is created.
10:00:13  The outbox retries with THE SAME key. The provider recognises it and repeats "paid, ref SIM-29DC…".
10:00:13  We record: Payment{Succeeded}, invoice Paid, Mateo notified.                       (committed)
```

Mateo was paid once. Remove any one of three things — the durable `Pending` row, the unique key, the
"unknown is an exception" rule — and there is a path to paying him twice.

## Options we considered

This chapter's decision is about *strategy*: how to be safe when things run more than once.

*Chosen:* **make every money operation idempotent, and let the database have the last word.** Each
operation has three layers:

1. a **friendly pre-check** in the use case, for the normal sequential case — it produces the good error
   message ("you have already submitted invoice MS-2026-10");
2. a **state check on the entity**, so an illegal transition cannot be expressed
   (`EnsurePayable`, `Approve`, `RecordSuccess` ignoring a second success);
3. a **database constraint** — a unique index or the row's `Version` — which is the only layer that is
   still true when two requests run at the same instant. `SaveOrConflictAsync` turns its "no" into a 409.

- *Rejected: locks around the operation* (an application mutex, or `SELECT … FOR UPDATE` everywhere).
  A lock in application memory does nothing with two servers. Database locks work, but they make every
  operation wait for every other and still do not help when the *same* request is retried after a timeout.
- *Rejected: "exactly-once" messaging.* It does not exist across a network; what exists is at-least-once
  delivery plus idempotent handlers, which is what the foundation's outbox provides and what the handlers
  here are written for.
- *Rejected: checks in the UI* (disable the button after the first click). Useful for manners, worthless
  as a guard: the API has no button, and these pages carry no script of their own.
- *Rejected: detect and repair afterwards* (a nightly job that finds double payments). You want that job
  *as well* (see reconciliation in chapter 23). You do not want it instead.

## What we built and in what order

The order was: constraint first, then entity rule, then pre-check, then the test that fires the operation
several times. The catalogue below is the result. "Parallel" means a test that sends the same request from
several clients with `Task.WhenAll`.

### A. The same request arrives twice (double click, client retry, two people)

| Operation | What makes it safe | Proof |
|---|---|---|
| Start a payroll run | unique (organization, country, year, month) | 3 parallel → 1 created, 2 × 409 |
| Calculate a run | run `Version`; unique (run, worker) for the first calculation | 3 parallel × 3 rounds → always one payslip per person, totals match |
| Approve a run | run `Version`; unique `payroll_run_id` on invoices; one transaction | 4 parallel → 1 approval, 1 invoice, counter = 1 |
| Pay a run | unique idempotency key per payslip; run `Version` | 5 parallel → 3 payslips, 3 payments, provider called once each |
| Submit a contractor invoice | unique (contractor, number) where not rejected | 4 parallel → 1 created |
| Pay a contractor invoice | unique idempotency key | 5 parallel → 1 accepted, 4 × 409 |
| Record a client payment | unique (invoice, bank reference); invoice `Version` | 4 parallel → 1 recorded |
| Issue an invoice | counter row lock; unique (organization, number) | 6 parallel approvals → INV-0001…0006 |

> **Integration note (orchestrator, 17 Nov 2026).** The "Pay a run" row was right about money and wrong about
> availability. The unique key did prevent every double payment, but about one full Pay-suite run in four the
> parallel test got a 500: two requests inserted their payment rows in primary-key order, the keys were fresh per
> request, so the two transactions took the idempotency index's locks in opposite orders and PostgreSQL killed one
> as a deadlock. EF Core then wrapped it as a "transient failure", which the lost-race check did not recognise.
> The guard is now a row lock on the run taken *before* reading it (`IAppDb.LockForUpdateAsync`), so the second
> request waits and then sees the first one's payments. The lesson generalises: **a unique index proves the outcome
> is correct; it does not make concurrent requests behave well.** Chapter 90 has the full story.

### B. The provider's answer is lost, late, or "no"

| Situation | Behaviour | Proof |
|---|---|---|
| Declined | payment `Failed`; target stays payable; finance notified; retry reuses row and key | `A_declined_payment_keeps_the_run_open…`, `A_declined_payment_can_be_retried…` |
| Timeout before anything happened | exception → nothing recorded → outbox retries after backoff | `A_provider_timeout_leaves_the_payment_pending_and_the_outbox_retries_it` |
| Money moved, response lost | same as timeout on our side; the provider replays its answer for the key | `When_the_provider_pays_but_the_answer_is_lost_the_retry_does_not_pay_again` |
| A succeeded payment is "retried" by a human | `already_paid` | asserted at the end of both retry tests |

### C. Part of a multi-step operation fails

| Operation | Why it cannot be half-done | Proof |
|---|---|---|
| Approval (run + payslips + inputs + invoice + number) | one transaction; the number is allocated inside it | an approval that fails on a withdrawn input leaves the run pending and no invoice; the allocator test shows a rolled-back number is handed out again |
| Payout of a run where one person's payment fails | each payment has its own outcome; the run is `Paid` only when none is failed or pending | run stays `Approved` with "1 succeeded, 1 failed" |
| A handler crashes after the provider call | handler effects and "message processed" commit together, so the event is redelivered and the key protects us | the lost-response tests |

### D. Acting on stale data

| Situation | Guard | Proof |
|---|---|---|
| Approving figures that changed after you looked | `expectedVersion` | API and page tests in chapter 22 |
| An input was withdrawn after calculation | snapshot re-validated at submit and approve | chapter 22 |
| Someone joined, left or got a raise after calculation | workforce re-validated at submit and approve | chapter 22 |
| A rate changed after the invoice | rate stored on the document | chapter 24 |
| A leaver's end date arrives after the run was calculated | outbox handler sends stale runs back to draft; approved runs get an overpayment notice | chapter 22 |

### E. Arithmetic

| Situation | Guard | Proof |
|---|---|---|
| Binary floating point | `decimal` only, inside `Money` | a search of the module's source finds no `double` or `float` |
| Mixed currencies | `Money` refuses to add them; entities check what they are given | unit tests |
| Lines that do not add up to the total | round lines first, sum the rounded lines | property test over all countries |
| A cent created or lost when splitting | cumulative rounding | the 61,000 / three-leave-requests test |
| Sub-unit amounts (0.5 yen, 0.001 dollar) | rejected at the boundary, never silently rounded | validation tests for adjustments, payments, invoice lines, FX |
| Many conversions drifting from one | convert the total once | invoice total equals source × rate exactly |

### F. Who is asking

| Situation | Guard | Proof |
|---|---|---|
| Another organization's ids | tenant filter → 404 | `Another_organizations_run_payslip_and_invoice_do_not_exist` and its siblings for contractor invoices and FX rates try the endpoints and pages with foreign ids |
| A role without the permission | first line of every use case | access tests per area; pages redirect to `/forbidden` |
| A manager outside their team | scope in the query → 404 | chapter 23 |
| An employee reading another's payslip, or their own before approval | 404 | `An_employee_sees_only_their_own_final_payslips…` |
| Self-approval | four-eyes on the entity; "not your own invoice" in the use case | chapters 22 and 23 |

## How it can go wrong

The tables above are what *is* guarded. A catalogue is only honest if it also lists what is not. These are
real holes; each is in the handoff report.

- **No organization time zone.** "Today" is the UTC date. A finance user in San Francisco recording a
  payment at 9 pm on the 15th is, for the server, on the 16th. The date field is pre-filled with the
  server's date, so the normal path works, but "received on" rules ("not in the future", "not before the
  issue date") are evaluated in UTC, and cut-off and due dates roll over at midnight UTC everywhere.
- **Salary is "as of calculation".** There is no compensation history; a raise effective mid-month applies
  to the whole month once the run is recalculated. The workforce check makes sure the run is recalculated,
  not that the month is split.
- **No clawback automation.** When an approved payslip turns out to have overpaid a leaver, payroll is
  notified and nothing else happens. Recovering money is a human decision here.
- **A voided funding invoice strands its run.** Crediting a payroll invoice in full voids it, and the run
  it funded can then not be paid out ("contact support"). Re-invoicing an approved run is not built.
- **No real provider.** No webhooks, no reconciliation, no settlement delay, no returned payments, no bank
  details (chapter 23 lists what each would change).
- **Attachments are stored before the transaction commits.** If the save fails after the file was written,
  an orphan file stays on disk. Nothing references it and nobody can download it; nothing deletes it either.
- **Public holidays are not in the working-day count**, monthly payroll is assumed everywhere, and tax is
  annualised per month (chapter 21).
- **Idempotency across a provider's key-retention window** is not handled (chapter 23, point 5).

## What actually went wrong while building it

A summary across the module, because the pattern matters more than any single item. Chapters 20–24 have
the details.

**Found by unit tests (written before the feature was used):**
five domain methods changed state before their last guard ran (chapter 20).

**Found by integration tests:**
the frozen-clock boundary `PaidAt < now` (24); an error shown under two forms (24); a duplicate reported as
the wrong error (23); `worker.ended` undoing a correct recalculation (22, found while writing the
expectation).

**Found only by running the app and clicking through as each demo persona — every test was green:**

1. amounts exported and pre-filled with four decimals (`7166.6700`, `4800.0000`);
2. "1 employees in 1 country" on the dashboard;
3. "+0% against last month" where "no change" was meant;
4. a "Pay employees" button on a run that could not be paid yet;
5. a contractor's page with a back link they are not allowed to open;
6. demo data in which a run was "calculated at 09:00" and "submitted at 00:58" the same day.

None of these moves the wrong amount of money. All of them are things a client's finance manager would
see in the first five minutes and take as evidence about the things they cannot see.

**Found by the environment, not by the code:**

- The worktree was a checkout of the wrong repository (chapter 20).
- The click-through script failed with "the date cannot be before the invoice was issued": the script
  used the local date, the server uses UTC, and it was already tomorrow in UTC. A script bug — and the
  reason the first known gap above is written down.
- Logging in six personas twice within a minute hit the login rate limit (10 a minute per IP). The
  response was a 404 page, not a 429 — most likely because the status-code page handler re-executes
  `/not-found` for empty error responses. That is foundation behaviour; it is reported, not changed.
- The full test suite returned 429 from the API where each class alone had passed (chapter 24).

## Working with an agent on this

The brief ended its ground rules with: *"Run the app yourself and click through your flows as each demo
persona before you call it done. Tests passing is necessary, not sufficient."* The list of six above is
what that sentence bought. An agent's default is to stop when the test run is green, because green is the
only signal it can see without being told to look elsewhere. Asking for the click-through — and asking for
it *per persona* — is asking it to look at the product the way its users will.

How the click-through was done without a browser: a 60-line script that logs in through the real login
form, fetches pages, extracts the main text, and posts forms by name with their antiforgery tokens — the
same thing the integration test helpers do, pointed at the running app with the background outbox worker
on. It printed each page's text, and the text was *read*, not just checked for a 200.

"Works at 375 px and in dark mode" needed a real layout engine. The browser extension the agent would
normally drive was not connected, so a second script used Playwright with the Edge browser already
installed on the machine (nothing was downloaded): it logged in as three personas at a 375 px viewport,
loaded about thirty Pay pages, and for each one asserted in the page that nothing in `<main>` extends past
the viewport (tables inside `.table-wrap` excepted — they scroll inside their card by design), that there is
exactly one `<h1>`, and that every input has a label. All passed. It then took screenshots in dark mode and
with print media emulation, and three of them were looked at by eye. That check lives outside the test
suite — an honest gap: a layout regression would not fail the build.

Two habits worth copying when you direct an agent on money code:

- **Ask for the failure list before the code.** "List every way this operation can run twice or half-run,
  and for each one the constraint that stops it" is a cheap prompt that changes the design. The catalogue
  in this chapter started as that list.
- **Ask for known gaps in the handoff, and say they will be fixed, not judged.** The brief did ("be
  candid about gaps — they get fixed in integration, hidden ones do not"). The eight items under "How it
  can go wrong" exist because of that sentence.

A prompt you can reuse:

> For <operation that moves or records money>: (1) what is its idempotency key and which unique index
> enforces it? (2) what happens if the process dies after each line of the use case? (3) write a test that
> sends it N times in parallel and asserts the invariant; (4) write a test where the external call succeeds
> and then throws; (5) list what you did NOT guard against.

## Exercises

- **Junior:** Add the missing catalogue row. `RemoveFxRate` deletes a future-dated rate; two finance users
  click "Remove" on the same rate at once. Decide what should happen (one 204 and one 404? two 204s?),
  write the parallel test, and make the result deterministic. *Done when:* the test passes ten times in a
  row and no response is a 500.
- **Mid-level:** Build the reconciliation report described in chapter 23 against the simulated ledger:
  list payments we believe succeeded that the provider never executed, and payments the provider executed
  that we do not show as succeeded (the lost-response window). Decide who may see it, how often it runs,
  and what the operator can do from it. Watch out for the tenant boundary — the provider's ledger is
  global, the report must not be — and for the payment that is legitimately "in flight" while the report
  runs.
