# 33 — The payroll seam: three features feed payroll without knowing it exists

> **You will learn:** what a seam between modules is and why it is an interface, not a table; how to make
> "included exactly once" true under retries; what to do when the thing to be marked does not exist as a row yet;
> and how to test a contract when the other side has not been written.
> **Code:** `src/Waypoint.Application/Abstractions/Ports.cs` (`IPayrollInputProvider`),
> `UnpaidLeavePayrollInputs` (TimeOff/LeaveBalances.cs), `ExpenseReimbursementPayrollInputs` (Expenses/Expenses.cs),
> `BenefitDeductionPayrollInputs` (Benefits/Benefits.cs), `tests/Waypoint.IntegrationTests/Manage/ManageTestSupport.cs` (`FakePayroll`).

## The problem

Three things that happen in this module change what someone is paid:

- approved **unpaid leave** reduces gross pay,
- an approved **expense claim** adds a non-taxable reimbursement,
- a **benefit enrollment** takes a contribution from net pay every month.

Payroll is another module, built by another agent at the same time. Neither side may reference the other's code.
And money is involved, so each item must reach payroll **once**: not zero times, not twice.

A worked example. Lukas takes unpaid leave from Thursday 29 January to Tuesday 3 February 2026. That is four
working days: two in January, two in February. January's payroll must deduct two days and February's the other
two — even if February's run is prepared before January's is finalised, and even if finalising is retried after
a timeout.

## Options we considered

**How payroll learns about inputs**

- *Payroll queries our tables.* Fast to write. Rejected: payroll would depend on our schema, and every change
  here could break pay.
- *We push rows into a payroll table.* Rejected for the mirror-image reason, plus: who owns the row afterwards?
- *Events only* ("expense approved" → payroll keeps its own copy). A fine design at larger scale. Rejected here
  because payroll needs a question answered *now* ("what is outstanding for these people up to this date?"), and
  an event stream answers "what happened", which forces payroll to rebuild our state.
- **An interface that payroll calls (chosen, by the foundation):**

  ```csharp
  public interface IPayrollInputProvider : IScoped
  {
      Task<IReadOnlyList<PayrollInput>> GetInputsAsync(IReadOnlyCollection<Guid> workerIds, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct);
      Task MarkIncludedAsync(IReadOnlyCollection<PayrollInput> inputs, Guid payrollRunId, CancellationToken ct);
  }
  ```

  Payroll asks every registered provider; it never learns that "expenses" exists.

**What "falls in the period" means**

- *Dated inside the period.* Obvious — and wrong: a claim approved on 3 February for a January expense, after
  January's run closed, would never be paid.
- **Dated on or before the period end and not yet included (chosen).** Late items are caught by the next run.

**How to split unpaid leave across pay periods.** `MarkIncludedAsync` receives the inputs back, but not the
period. So an input must identify *exactly* what was included.

- *One input per request, quantity = days in the period.* Then marking needs the period to know which days.
  We do not get it.
- *Encode the period in the input's `Code` or `Description`.* A hack that the Pay module would have to preserve.
- **One input per leave day (chosen).** Each working day of a request is a `LeaveDay` row; the input's `SourceId`
  is that row's id. A request that straddles two months is split by construction. The cost is more input lines
  on a payslip, which payroll can sum.

**How to mark a benefit month that has no row.** Enrollments are open-ended; there is no row per month to mark.

- *Create a row per month in advance.* For how many months?
- *Create rows inside `GetInputsAsync`.* A read that writes; two payroll previews at once would collide.
- **Derive the id (chosen).** The input's `SourceId` is the first 16 bytes of SHA-256(enrollment id, year, month).
  Nothing is stored until payroll confirms; then `MarkIncludedAsync` inserts a `BenefitContribution` whose
  *primary key* is that derived id. The primary key is the idempotency key: the same month cannot be recorded
  twice, because the database will not hold two rows with one key.

## What we built and in what order

1. **Think as the caller first.** Before writing a provider we wrote down, in order, the calls payroll would
   make. That list later became the test helper that plays payroll:

   ```csharp
   public static async Task FinaliseAsync(IServiceProvider services, IReadOnlyCollection<PayrollInput> inputs, Guid payrollRunId)
   {
       var db = services.GetRequiredService<IAppDb>();
       await db.InTransactionAsync(async () =>
       {
           foreach (var provider in services.GetServices<IPayrollInputProvider>())
               await provider.MarkIncludedAsync(inputs, payrollRunId, CancellationToken.None);
           return await db.SaveChangesAsync();
       });
   }
   ```

   Note that every provider receives every input. Each one picks out its own by `SourceType`.
2. **Expenses** — the easy one: one claim, one row, one input.
3. **Unpaid leave** — which forced the `LeaveDay` table (also used by the time-off report).
4. **Benefits** — which forced the derived id.

All three follow the same marking rule:

| Situation | Result |
|---|---|
| not yet included | mark it with the run id |
| already included **by the same run** | do nothing (payroll retried) |
| already included **by another run** | throw — this would pay or deduct twice |
| the id is unknown in this organization | throw — never ignore an input silently |

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| Finalise is retried after a timeout | same-run marking is a no-op | all three seam tests call `FinaliseAsync` twice |
| A second run claims the same item | domain guard / existing row with another run id → exception, payroll's transaction rolls back | `…exactly_once` tests (`Assert.ThrowsAnyAsync`) |
| Leave across a month end | per-day rows | `Unpaid_leave_reaches_payroll_per_day_split_across_periods…` |
| Pending or cancelled leave reaches payroll | the query joins the request and requires `Approved` | same test (a pending bystander) |
| A month charged after cover ended | `CoveredMonths` stops at `EffectiveTo` | `Contributions_reach_payroll_once_per_enrolled_month…` |
| Another tenant passes our worker ids | tenant filter | end of the unpaid-leave test |
| Leave cancelled after payroll deducted it | cancel is refused if any day is already included | `CancelLeaveRequest` (guard; see "Known gaps") |

**One decision the integrator should know about.** The interface comment says `MarkIncludedAsync` is "called in
the payroll run's transaction". It does not say who calls `SaveChanges`. Each provider therefore saves at the end
of `MarkIncludedAsync`. Inside payroll's transaction that is still atomic; and if payroll never saves again, the
marks are not lost. We preferred "always durable" over "strictly one SaveChanges per use case", because the
failure on the other side is paying someone twice.

## What actually went wrong while building it

- **The first design for leave could not be marked.** The first sketch was one input per request, carrying the
  number of days in the period. It was fine for `GetInputsAsync` — and then there was no way to write
  `MarkIncludedAsync`, because the period is not passed back. This was found on paper, by walking through the
  caller's sequence of calls, before any provider code existed. That is the cheapest place to find it.
- **The honest order of work.** The providers were written before the `FakePayroll` helper, not after. It worked
  out because the call sequence had been thought through first, but writing the helper first would have been
  the safer habit, and it is what the exercise below asks you to do.
- **A rule that looks like a bug.** With February not yet finalised, asking for March returns *two* benefit
  contributions (February and March). That is the catch-up rule working. The test states it explicitly, because
  the next reader will otherwise "fix" it.
- **Nothing here has met the real Pay module.** The contract is proven against `FakePayroll` only. If the real
  caller behaves differently — for example, calls `GetInputsAsync` with an empty worker list to mean "everyone" —
  it will need a conversation, not a guess.

## Working with an agent on this

The brief gave the semantics in two sentences and one instruction: "Test these with a fake caller." That single
line is the most valuable thing in the brief. An agent that cannot see the other module will otherwise test its
providers against its own assumptions.

A prompt worth reusing:

> "Write the consumer of this interface first, as a test helper, the way the other team would write it. Then
> list every way that consumer could call us twice, out of order, or with stale data."

## Exercises

- **Junior:** add a `Bonus` feature stub that returns one `Earning` input for a worker, and include it in
  `FakePayroll`. Done when the three existing seam tests still pass untouched — proof that providers do not
  interfere with each other.
- **Mid-level:** payroll runs can be *reversed* (voided). Design `UnmarkAsync(payrollRunId)`. Watch for: a
  reimbursed claim going back to approved, the `BenefitContribution` rows (delete, or keep with a reversal flag?),
  and the audit trail — "exactly once" becomes "exactly once per non-reversed run".
