# 20 — The Pay domain model

> **You will learn:** how to split "money" into aggregates that each protect one rule; why a payslip is a
> snapshot and not a view; how a unique index becomes the last line of defence for a business rule; why
> every guard in a domain method must run before the first assignment.
> **Code:** `src/Waypoint.Domain/Pay/` (entities), `src/Waypoint.Infrastructure/Persistence/Configurations/Pay/PayConfigurations.cs`
> (tables and indexes), `tests/Waypoint.UnitTests/Pay/PayrollDomainTests.cs` and `MoneyMovementTests.cs`.

## The problem

Waypoint is an *Employer of Record* (EOR): it legally employs people in other countries on behalf of a
client company, pays them, and bills the client. The Pay module is where that turns into money, in three
directions:

1. **To employees** — monthly payroll per country, in the country's currency.
2. **To contractors** — against the invoices they send.
3. **From the client** — invoices from Waypoint for payroll funding, contractor payments and fees, in the
   client's billing currency.

One month of the demo company, to make it concrete. Acme Robotics (billed in USD) has Lukas in Germany on
EUR 86,000 a year and Sofia, a contractor in Spain, on EUR 4,800 a month. In October 2026:

- the Germany payroll run produces Lukas's payslip: gross EUR 8,666.67 (base 7,166.67 + a 1,500.00 bonus),
  net EUR 5,510.86, employer contributions EUR 1,527.85;
- the run is approved on 23 October, and that same moment Acme is invoiced `INV-0008`:
  EUR 10,194.52 funding × 1.0835 = USD 11,045.76, plus a USD 599.00 fee;
- Acme pays the invoice; only then is Lukas's net pay sent;
- Sofia's invoice `SM-2026-10` for EUR 4,935.00 is approved and paid, and appears on a later invoice to
  Acme as a pass-through line plus a USD 49.00 fee.

Every number above is stored, and none of them may ever silently change.

## Options we considered

**How to group the data (aggregates).** *Chosen:* small entities that each own one state machine or one
fact, linked by ids, loaded with explicit queries:

| Entity | What it protects |
|---|---|
| `PayrollRun` | the approval state machine and the run totals |
| `Payslip` + `PayslipLine` | an immutable record of one person's pay |
| `PayrollAdjustment` | a manual input on one run |
| `PayrollRunInput` | a snapshot of inputs pulled from other modules |
| `ContractorInvoice` + `ContractorInvoiceLine` | submit → approve/reject → paid |
| `Payment` | one outgoing payment and its idempotency key |
| `FxRate` | a dated exchange-rate fact |
| `ClientInvoice` + lines + `ClientInvoicePayment` | draft → issued → paid/void, numbering, credit |
| `InvoiceCounter` | the last number handed out per series |

- *Rejected: one big `PayrollRun` aggregate with `run.Payslips[i].Lines[j]` navigation properties.* This is
  the textbook shape, and for a small aggregate it is the right one: load the root, change it, save. A
  payroll run can hold thousands of payslips with fifteen lines each; loading all of them to flip one status
  is wasteful, and the foundation deliberately uses no navigation properties (ids and explicit queries
  only). The consistency that navigation properties would give "for free" is given here by the run's
  `Version` token and by unique indexes (see below).
- *Rejected: no payslip rows at all — compute a payslip on demand from the worker and the inputs.* Tempting,
  because it cannot get out of sync. It also means last year's payslip changes when HR corrects a salary
  today. A payslip is a legal record of what was paid; it has to be a stored snapshot.

**How to store a payslip's detail.** *Chosen:* one `payslip_lines` row per line, with a `Money` amount.
- *Rejected: a JSON column holding the whole calculation.* Fine for display, and simpler to write. It was
  rejected because the cost report sums payslip amounts in SQL by department, and year-to-date totals sum
  them per person; both are one `GROUP BY` over typed columns and painful over JSON.

**How to model "paying something".** *Chosen:* exactly one `Payment` row per thing that can be paid, with
an idempotency key derived from the target (`payslip:<id>`, `contractor_invoice:<id>`) and a unique index on
it. A retry reuses the row.
- *Rejected: one row per attempt.* It keeps a nicer history, and it is what many systems do. But then
  "has this invoice been paid?" becomes "is there any succeeded attempt among N", and nothing in the schema
  stops two pending attempts for the same invoice. With one row per payable the database itself answers
  "can this be paid twice?" with *no*. The attempt count and the last failure are columns on the row.
- *Rejected: a boolean `IsPaid` on the invoice.* It cannot represent "in flight" or "failed", which are
  exactly the states where double payments happen.

**"Overdue" as a status.** *Chosen:* not stored. An invoice is `Issued`; it is *overdue* when
`DueDate < today`. `ClientInvoice.IsOverdue(today)` computes it and the UI shows it as a status.
- *Rejected: a nightly job that flips `Issued` to `Overdue`.* Then the status is wrong between midnight and
  the job, wrong for ever if the job fails, and a state has been added to the state machine that no user
  action causes. Derive what is a function of time; store what is a decision.

**Corrections.** *Chosen:* approved things are never edited. A wrong payslip is corrected by an adjustment
on the next run; a wrong issued invoice by a numbered credit note.
- *Rejected: "unlock" and edit.* Once a payslip has been paid and an invoice has been sent, an edit makes
  the system disagree with the bank statement and with the PDF in the client's inbox.

## What we built and in what order

1. **`PayPeriod` and the calculator** (chapter 21) — no persistence, so they could be finished and tested
   first.
2. **`PayrollRun`, `Payslip`** — the state machine with its guards, and the snapshot. A payslip copies the
   worker's name, title, department and salary at calculation time:

   ```csharp
   WorkerName = worker.FullName, JobTitle = worker.JobTitle, Department = worker.Department,
   AnnualSalary = worker.Compensation,   // copied, not referenced: later HR changes cannot rewrite history
   ```

   Its immutability is structural. There is no setter and no method that changes an amount; a unit test
   uses reflection to assert that the only public instance methods are `FinalizeSnapshot` and
   `EnsureReplaceable`.
3. **`ContractorInvoice`, `Payment`** — then **`FxRate`, `ClientInvoice`**.
4. **The EF Core configurations**, written as a list of money rules:

   ```text
   payroll_runs (organization, country, year, month)       → one run per country and month
   payslips (run, worker)                                   → one payslip per person per run
   contractor_invoices (organization, worker, number)       → duplicate invoice guard (not for rejected ones)
   payments (organization, idempotency_key)                 → nothing is paid twice
   client_invoices (organization, number) / (payroll_run)   → numbers never collide; a run is invoiced once
   client_invoice_payments (invoice, reference)             → a bank transfer is recorded once
   ```

   Foreign keys from payslips, lines and payments are `Restrict`, never `Cascade`: deleting a parent must
   not be able to delete a record of money.
5. **One end-to-end test through the API** (create → calculate → submit → approve → fund → pay) *before*
   any page existed, to find mapping mistakes while they were cheap. It passed on the first run, which is
   mostly credit to the foundation: `Money` as a complex type, enums as strings and the tenant filter are
   conventions there, so a new entity needs only a table name and its indexes.

Every entity derives from `TenantEntity`, so the organization filter applies to all of it automatically;
the module contains no `Where(x => x.OrganizationId == …)` for its own tables and no `IgnoreQueryFilters()`.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| A payslip is changed after approval | no mutators; `Payslip.FromCalculation` refuses a final run; recalculation calls `EnsureReplaceable` | `Payslips_and_their_lines_expose_no_public_way_to_change_an_amount`, `Payslips_cannot_be_added_to_an_approved_run`, integration `Approval_finalises_payslips_notifies_people_and_blocks_every_later_change` |
| Two runs for the same country and month | unique index, translated to a 409 | `Two_people_starting_the_same_run_at_once_create_exactly_one` |
| Adding EUR to USD | `Money` throws `currency_mismatch`; entities check the currency of what they are given | `Totals_must_be_in_the_run_currency`, `An_empty_draft_or_a_wrong_currency_line_is_refused` |
| An amount finer than the currency allows (1000.5 JPY) | entities compare `amount.Rounded()` with `amount` | `Adjustments_must_be_positive_in_the_run_currency_and_fit_its_minor_unit`, `A_yen_contractor_bills_whole_yen` |
| Another organization reads or acts on a record | tenant filter → the id behaves as 404 | `Another_organizations_run_payslip_and_invoice_do_not_exist` |
| A failed domain call leaves the entity half-changed | all guards before the first assignment | see the next section |

## What actually went wrong while building it

**The worktree was a checkout of the wrong repository.** The brief said "you are in your own git worktree
of that repository". The first `git ls-files` listed a TypeScript help-desk application: the worktree had
been created from a different repository that happens to sit above the working directory. The Waypoint
repository was found on disk, its foundation commit was fetched into the worktree's repository, and the
worktree branch was pointed at it — a change confined to this agent's own branch, and reported in the
handoff because the integrator has to fetch the branch from an unexpected place. Had the first command been
`dotnet build` instead of a file listing, the error would have been a confusing "project file not found".

**Mutate-before-validate, in five methods.** The first version of `PayrollRun.Reject` was:

```csharp
Guard.Against(Status != PayrollRunStatus.PendingApproval, "invalid_transition", …);
Status = PayrollRunStatus.Draft;                           // ← state changes here …
ReturnedReason = Guard.NotBlank(reason, "Reason", 500);    // ← … and this can still throw
```

Rejecting with a blank reason threw `required` — and left the run in `Draft`. The unit test
`Rejecting_needs_a_reason_and_returns_the_run_to_draft` calls `Reject("  ")`, expects the exception, then
calls `Reject` properly; the second call failed with `invalid_transition` because the first had already
moved the run. The same shape was in `ContractorInvoice.Reject`, `PayrollRun.Invalidate`,
`Payment.RecordSuccess` and `Payment.RecordFailure`. In the running application the use case validates the
reason first and a failed request is never saved, so no user could have hit it — which is exactly why it
would have survived until some future caller skipped the validator. All five now compute every validated
value into a local first:

```csharp
var rejection = Guard.NotBlank(reason, "Reason", 500);   // validate first, then mutate
Status = PayrollRunStatus.Draft;
ReturnedReason = rejection;
```

**A plain unique index would have been the wrong duplicate guard.** The obvious index for "same contractor
+ invoice number" is unique on (organization, worker, number). Thinking the rejection flow through before
writing it showed the cost: a contractor whose invoice is rejected would have to invent a new number for the
corrected one, and their own bookkeeping would no longer match ours. The index is
`… WHERE status <> 'Rejected'`, so a rejected invoice frees its number. The demo data contains exactly that
case (Mateo's `MS-2026-10`, rejected and resubmitted) so the behaviour stays visible.

## Working with an agent on this

The brief listed the entities implicitly (runs, payslips, invoices, payments, FX, billing) but two
sentences did most of the design work: *"Payslips are immutable snapshots once approved; a correction is a
new adjustment in a later run, never an edit"* and *"guard against paying twice (idempotency key on the pay
operation, enforced in the database)"*. Both name an invariant and where it must hold. An instruction like
"make payslips robust" would have produced a status check in a use case and nothing in the schema.

What had to be decided without being told, and is therefore recorded here as a decision: one `Payment` row
per payable (not per attempt), overdue as a derived status, no navigation properties, `Restrict` on every
money foreign key.

How it was verified: the architecture tests (every entity has a configuration and a tenant filter), about
95 unit test cases on the entities and helpers, and the integration tests that try each rule from the outside.

A prompt you can reuse:

> For each entity, list (1) the one rule it exists to protect, (2) the method that enforces it, (3) the
> database constraint that still enforces it if two requests race, and (4) the test that tries to break
> it. If you cannot fill in all four columns, say which one is missing instead of leaving it out.

## Exercises

- **Junior:** `ClientInvoicePayment` has no "method" field (bank transfer, card, direct debit). Add an enum
  and a required property, set it from the record-payment form, show it in the payments table. *Done when:*
  an integration test posts the form with a method and reads it back, and posting without one shows a field
  error.
- **Mid-level:** Model compensation history. Today a payslip snapshots `worker.Compensation` *as it is when
  the run is calculated*, so a raise effective on the 15th is applied to the whole month (or not at all).
  Design a `CompensationPeriod` (worker, amount, effective from) owned by Pay or by the foundation — argue
  which — and change proration to pay each part of the month at its own rate. Watch out for: who is allowed
  to write the history, what the `worker.compensation_changed` event should carry, and the rounding of two
  part-month amounts that must add up to what one full month would have been.
