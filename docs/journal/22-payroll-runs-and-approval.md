# 22 — Payroll runs and approval

> **You will learn:** how to build an approval workflow as a state machine on an entity; what *four-eyes*
> means and where to enforce it; how payroll pulls inputs from modules it cannot see, and makes sure nothing
> is paid twice; how an optimistic concurrency token stops two people from corrupting one run — and how to
> prove it with a test.
> **Code:** `src/Waypoint.Domain/Pay/PayrollRun.cs`, `src/Waypoint.Application/Pay/PayrollRuns.cs`,
> `PayrollEngine.cs`, `FinalPay.cs`, `src/Waypoint.Web/Components/Pages/Pay/PayrollRunPage.razor`,
> `tests/Waypoint.IntegrationTests/Pay/PayrollRunTests.cs`.

## The problem

Once a month, per country, somebody has to decide "these are the amounts we will pay these people". That
decision moves real money, so it is made in steps, by two different people:

```text
draft ──calculate──▶ calculated ──submit──▶ pending approval ──approve──▶ approved ──pay──▶ paid
  ▲                      │                        │
  └──── adjustment ──────┘                        │
  └──────────────── reject (with a reason) ───────┘
```

*Four-eyes* (also called *maker-checker*) means the person who prepares a payment cannot be the person who
releases it. It protects against mistakes as much as against fraud: the second person looks at the numbers
with fresh eyes.

Example. On 16 November, Farid (finance) starts the Germany run for November, adds a EUR 750 spot bonus
for Lukas, calculates, and submits. Olivia (owner) opens the run, sees net pay is 7.7% lower than October
(October had a bigger bonus), and approves. At that instant: Lukas's payslip becomes final, the leave and
expenses that fed it are marked as paid in their own modules, and Acme is invoiced. If Farid recalculated
the run one second before Olivia clicked, Olivia must not approve figures she never saw.

## Options we considered

**Where the workflow lives.** *Chosen:* named methods on `PayrollRun` (`RecordCalculation`, `Submit`,
`Approve`, `Reject`, `Invalidate`, `RequestPayout`, `MarkPaid`). Each one guards its transition and raises
a domain event. Use cases orchestrate; they never assign `Status`.
- *Rejected: a `Status` setter plus `if` statements in the use cases.* Works until the second use case
  forgets a check. With methods on the entity, an illegal transition is impossible to write.
- *Rejected: a generic workflow engine* (states and transitions as data). The right tool when customers
  configure their own approval chains. Here there is one fixed flow, and a table-driven engine would hide
  six readable methods behind a diagram.

**Four-eyes and the owner.** The brief left this open: "owners excepted — your call, justify it".
*Chosen:* the submitter cannot approve, **except** when the approver is the organization's owner; the
exception is stored on the run (`FourEyesOverridden`) and written into the audit entry.
- *Rejected: no exception at all.* Cleaner, and right for a company with a finance team. But a ten-person
  client often has exactly one person who does payroll, and that person is the owner; a rule that makes it
  impossible to pay staff will be worked around with a shared login, which is worse than a recorded
  override.
- *Rejected: any Admin may self-approve.* Admin is a role several people hold; the exception would swallow
  the rule. There is exactly one owner, and the override is visible.
- A consequence worth knowing: an **API key** has no user identity, so it may create, adjust and calculate
  a run but can neither submit nor approve one (`RequireUserId()`).

**How inputs from other modules reach payroll.** Time off, expenses and benefits live in another module.
Payroll must not reference it. *Chosen:* the foundation seam `IPayrollInputProvider` — payroll asks every
registered provider for inputs for these workers and this period, **stores a snapshot** of what it got
(`PayrollRunInput`), and at approval tells each provider which of its inputs were included.
- *Rejected: recompute from the providers at approval.* Then the approver approves figures that may differ
  from the payslips on screen.
- *Rejected: let providers push inputs into payroll through events.* Push is right when the receiver must
  react immediately. Payroll wants the opposite: a consistent picture *at the moment of calculation*,
  which is a pull.
- *Rejected: mark inputs as included when the run is calculated.* A calculated run can be thrown away; the
  inputs would be lost to the next one.

**Stale data between calculation and approval.** *Chosen:* before submit and again inside the approval
transaction, two checks: (1) every snapshotted input is still offered, unchanged, by its provider;
(2) the people and salaries on the payslips still match the workforce. Either failure is a 409 telling the
user to recalculate. Inputs that *appeared* since the calculation are tolerated — they are not on this run,
are not marked, and remain available for a later one.
- *Rejected: block on any difference, including new inputs.* Every expense approved during the review
  window would bounce the approval; in practice the run would never get through.
- *Rejected: trust the calculation.* Then a leave request cancelled on the 21st is still deducted on the 30th.

**Recalculating a submitted run.** The brief allows "recalculation while not approved". *Chosen:* allowed,
and it moves the run back to `calculated`, so it has to be submitted again.
- *Rejected: recalculate in place and stay `pending approval`.* The approver's queue would contain a run
  whose numbers changed after submission.

**Concurrency.** *Chosen:* optimistic. Every `Entity` carries `Version` (PostgreSQL's `xmin`), EF Core adds
`WHERE xmin = <the value I read>` to every update, and a write based on a stale read affects no rows and
throws. On top of that, forms and API calls may send the version they *displayed*
(`expectedVersion`) so "approve what I reviewed" is checked even when the two actions are minutes apart.
- *Rejected: pessimistic locking* (`SELECT … FOR UPDATE` on the run while someone has it open). Right for
  short critical sections; wrong across a human's review, which can last a lunch break.
- *Rejected: last write wins.* Two people each recalculating would interleave deletes and inserts of
  payslips.

## What we built and in what order

1. **The state machine and its unit tests** — about 20 tests, no database.
2. **`PayrollCalculation`** (application service): load eligible employees, delete the previous working
   copy, collect inputs, run the pure engine per person, add payslips, record totals. Eligibility is the
   foundation rule `Worker.IsEngagedDuring(periodStart, periodEnd)`; a SQL predicate pre-filters and the
   domain method has the last word. A unit test compiles the predicate and checks it agrees with the domain
   method on seven boundary cases.
3. **The approval use case** — the point of no return, so it is one transaction:

   ```csharp
   return db.InTransactionAsync(async () =>
   {
       var run = await PayrollMapping.LoadRunAsync(db, command.RunId, ct);
       PayDb.EnsureVersion(run.Version, command.ExpectedVersion, "This payroll run");   // approve what I reviewed
       …
       run.Approve(userId, currentUser.Role == OrgRole.Owner, now);                    // four-eyes lives on the entity
       await calculation.EnsureWorkforceUnchangedAsync(run, payslips, ct);
       await collector.EnsureSnapshotStillValidAsync(run, inputs, ct);
       payslips.ForEach(p => p.FinalizeSnapshot(now));
       await collector.MarkIncludedAsync(run, inputs, ct);                             // other modules, same transaction
       var invoice = await billing.IssueForRunAsync(run, today, now, ct);              // numbered and issued
       …
       await db.SaveOrConflictAsync(PayrollMapping.RaceMessage, ct);                   // one SaveChanges
       return new ApprovedPayrollRun(run.Id, invoice.Id, invoice.Number!);
   }, ct);
   ```

   Either all of it commits — approved run, final payslips, inputs marked, invoice numbered — or none.
4. **Routing `MarkIncludedAsync`.** Each snapshot row remembers which provider returned it, so each
   provider is handed only its own inputs. (If a provider class is renamed, its old rows are offered to
   every provider rather than to none: an unmarked input would be paid again next month.)
5. **Final pay.** A subscriber to `worker.offboarding_started` and `worker.ended`. The calculation needs
   no help — proration reads the end date and eligibility drops leavers — so the event handler does only
   what an *event* is needed for: it sends back to draft any open run whose payslip for the leaver is now
   wrong, and if a run for that period was already approved it tells payroll about the possible
   overpayment (an approved payslip cannot change).
6. **The page**, last. It shows the run as "step N of 4" with only the actions that are legal for the
   current status and the current user, variance against the previous month per person (flagged above
   10%), and carries the run's version in a hidden field on every action form.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| The preparer approves their own run | `PayrollRun.Approve` throws `four_eyes` | `An_admin_is_not_the_owner_and_cannot_approve_their_own_submission`; page test asserts the message |
| The approver approves figures they never saw | `expectedVersion` → 409 | `Approving_a_version_you_did_not_review_is_refused`; `A_stale_page_cannot_approve…` posts the form fields captured before a recalculation |
| Two approvers click at once | version token on the run + unique index on `client_invoices.payroll_run_id` | `Two_approvers_clicking_at_the_same_moment_produce_one_approval_and_one_invoice` (4 parallel requests → 1 success, 1 invoice, counter at 1) |
| Two people recalculate at once | version token, or the `payslips (run, worker)` unique index when the run was empty | `Recalculating_from_two_browsers_at_once_leaves_exactly_one_payslip_per_person` |
| Overlapping writes in general | `xmin` | `The_version_token_makes_the_second_of_two_overlapping_writes_fail` (two DbContexts, second save throws) |
| An input is paid twice | marked as included inside the approval transaction | `Inputs_from_every_provider_land_on_the_payslip_and_are_marked_included_exactly_once` (the next month's run no longer receives them) |
| An input withdrawn after calculation is still paid | snapshot validity check at submit and approve | `An_input_withdrawn_after_calculation_blocks_submit_and_approve_until_recalculated` |
| A hire, leaver or raise after calculation is missed | workforce check at submit and approve | `A_hire_activated_after_calculation_blocks_submission_until_the_run_is_recalculated` |
| An approved run is changed | `run_final` / `run_not_editable` | `Approval_finalises_payslips_notifies_people_and_blocks_every_later_change` |
| A leaver is paid a full month or paid afterwards | proration + eligibility; event handler invalidates stale runs | `A_leavers_last_month_is_prorated_and_they_are_not_paid_afterwards` |
| The same outbox event is handled twice | a receipt row per (message, handler) | `An_end_date_inside_an_already_approved_month_flags_the_overpayment_once` |
| A failed approval leaves something behind | one transaction | the withdrawn-input test asserts the run is still pending and no invoice exists |

How to read the two-approver test, because the technique generalises:

```csharp
var responses = await Task.WhenAll(
    admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve"),
    owner.PostAsync($"/api/v1/payroll-runs/{runId}/approve"),
    admin.PostAsync($"/api/v1/payroll-runs/{runId}/approve"),
    owner.PostAsync($"/api/v1/payroll-runs/{runId}/approve"));

Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
Assert.Equal(1, /* number of client invoices */);
Assert.Equal(1, /* invoice counter: the losers' numbers were rolled back */);
```

It does not assert *which* request wins or *which* error the losers get (stale version, unique index or
"already approved" are all acceptable). It asserts the invariant: one approval, one invoice, no number
burned.

## What actually went wrong while building it

- **`worker.ended` sent a correctly prorated run back to draft.** The first handler invalidated every open
  run in the leaver's country from their final month onwards. That is right when the end date is first
  agreed. But `worker.ended` arrives later, when the final-month run has usually been recalculated already —
  and the handler threw that work away again. It was caught while writing the test: the expected state
  after `End()` was "October still calculated", and the code said otherwise. The handler now compares each
  existing payslip's paid days with what the end date implies and only invalidates runs that are actually
  stale.
- **Losing a race could have surfaced as a 500.** Two simultaneous first calculations do not collide on
  the version token (the loser fails on the payslip unique index instead), and EF Core reports that as a
  plain `DbUpdateException`. Every "save" in this module that can lose a race goes through
  `SaveOrConflictAsync`, which turns PostgreSQL's `23505` (unique violation) — and, defensively, `40P01`
  (deadlock) and `40001` (serialization failure), which were not observed — into a 409 with a readable
  message. It reads `DbException.SqlState`, so the Application layer still does not reference Npgsql.
- **The receipt table is belt and braces, and it is fair to say so.** The outbox dispatcher runs handlers
  and marks the message processed in one transaction, so with *this* dispatcher a handler's database
  effects cannot be applied twice. The receipt (`PayEventReceipt`) makes the handler correct under the
  contract ("at least once") rather than under the current implementation. The test invokes the handler a
  second time by hand to prove it.
- **The "Pay employees" button was shown on an unfunded run.** Clicking it produced a clear error, so no
  test failed; it was noticed when clicking through the demo as the finance persona. The button is now only
  rendered when the funding invoice is paid.

## Working with an agent on this

The brief's sentence was: *"Concurrency: two people approving/recalculating at once must not corrupt a run
(use the `Version` token and test it)."* Three words in it matter. "Corrupt" defines the property (not "no
errors" — errors are fine). "Version token" names the mechanism, which stops an agent inventing a lock
table. "Test it" turns a claim into four tests that fire real parallel HTTP requests.

What the agent had to be told by the environment rather than the brief: there are no real input providers
in this worktree. The tests register two fake providers in a derived test host; one of them exists only to
prove that a provider is never told about another provider's inputs.

A warning about agents and approval flows: an agent will happily write the four-eyes check in the page
(hide the button) and call it done. The rule here is in `PayrollRun.Approve`; the page merely explains it.
The API test proves the difference — it never touches the page.

A prompt you can reuse:

> Implement <workflow> as methods on the <Entity> class; no code outside the entity may assign its status.
> For every transition write a unit test for the legal case and one for each illegal starting state.
> Then write an integration test that sends the same transition from N clients at once and asserts the
> invariant (exactly one succeeds, no duplicate side effects), not which one wins.

## Exercises

- **Junior:** Add a "Withdraw submission" action: the submitter can pull a run back from `pending approval`
  to `calculated` without a reason. Add the method on `PayrollRun`, the use case, an API endpoint and a
  button. *Done when:* unit tests cover the legal case and the illegal states, an integration test shows
  that only the submitter (or the owner) can do it, and the approver's stale page then fails to approve.
- **Mid-level:** Make approval two-level above a threshold: runs whose total cost exceeds an
  organization-defined amount (in billing currency) need a second approver after the first. Decide where
  the threshold lives, how the status machine changes (a new state, or an approvals list?), what
  `expectedVersion` means for the second approver, and how the four-eyes rule generalises to three people.
  Watch out for the FX rate: the threshold comparison needs a conversion, and that rate must not become the
  rate the invoice uses.
