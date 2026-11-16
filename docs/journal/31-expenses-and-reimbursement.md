# 31 — Expenses and reimbursement

> **You will learn:** how to move a claim through a state machine with rejection and resubmission; why the
> exchange rate is confirmed by a person and stored on the claim; how to handle a file upload safely in a
> server-rendered form; and how a "possible duplicate" warning differs from a rule.
> **Code:** `src/Waypoint.Domain/Expenses/ExpenseClaim.cs`, `src/Waypoint.Application/Expenses/Expenses.cs`,
> `src/Waypoint.Web/Components/Pages/Manage/{MyExpenses,ExpensesPage,ExpenseDetailPage}.razor`,
> `tests/Waypoint.IntegrationTests/Manage/ExpenseTests.cs`.

## The problem

Workers spend their own money for work and want it back. The company wants to repay only what is legitimate,
only once, and in the currency the worker is paid in.

A worked example. Aiko works in Japan and is paid in yen. She buys a software licence for **19.99 USD** on a
personal card. Finance approves the claim and confirms a rate of 150 JPY per USD. 19.99 × 150 = 2,998.5 — but the
yen has no minor unit, so she is repaid **2,999 JPY** in her next payslip. The claim remembers the 19.99 USD, the
rate 150 and the 2,999 JPY, so an auditor can redo the sum.

## Options we considered

**Where the exchange rate comes from**

- *Look it up in the Pay module's FX table.* The natural answer in a finished product. Not available: modules do
  not reference each other, and the Pay module is being built in parallel.
- *Call a rate API at approval.* Rejected: a network call inside an approval, and a rate nobody chose.
- **The approver confirms a rate, and it is stored on the claim (chosen).** The form is pre-filled with an
  *indicative* rate (`IndicativeRates`, a small table in code). The stored rate is what moves money; the
  indicative one only suggests and screens.

**How to compare a claim with a policy limit in another currency**

- *One limit per currency.* Exact, and nineteen times the configuration.
- *No comparison across currencies.* Then a limit of 75 USD means nothing to a team in Lagos.
- **Convert the limit at the indicative rate (chosen).** It is a screening check: the consequence of being over is
  "write a justification", not "lose money", so an approximate rate is good enough — and the code says so.

**Duplicates: block or warn**

- *Block a second claim with the same worker, date, category and amount.* Rejected: two identical taxi fares on
  one day are normal.
- **Warn the approver (chosen).** The list shows a badge, the detail page links to the twin. A person decides.

**Who can claim**

Reimbursement travels through payroll. Contractors are not on payroll, so a contractor's approved claim would
sit in "approved" forever. We chose to say that up front ("add expenses to your invoice") rather than accept a
claim we cannot pay.

## What we built and in what order

1. **The entity and its transitions.** Submitted → Approved → Reimbursed, Submitted → Rejected → Submitted
   (resubmission keeps the same id and counts submissions), and Withdrawn. `Approve` converts and rounds:

   ```csharp
   var reimbursement = Amount.ConvertTo(target, fxRate);            // rounds to the pay currency's minor unit
   Guard.Against(reimbursement.Amount <= 0m, "invalid_fx_rate", "That rate converts the claim to nothing…");
   // Every guard has passed: only now does the claim change.
   Status = ExpenseClaimStatus.Approved;
   FxRate = fxRate;
   Reimbursement = reimbursement;
   ```

2. **Validation in the use case**, so the page and the API report the same field errors: date not in the future
   and not older than 90 days, amount fits the currency's decimals, justification when over the limit.
3. **The receipt.** The use case receives a `ReceiptUpload(Stream, FileName, ContentType)`; it only calls
   `IFileStorage.SaveAsync` after every other check has passed, with the worker as owner and `expenses.approve`
   as the permission. The file is served only by `/files/{id}`.
4. **Approval with a sanity band.** A confirmed rate more than 50% away from the indicative one is refused with
   "check the direction of the rate". The classic mistake is typing USD-per-JPY (0.0066) where JPY-per-USD (150)
   is wanted — a factor of twenty thousand.
5. **Pages.** The self-service form posts `multipart/form-data` and the page reads the file from
   `HttpContext.Request.Form.Files`. Static server rendering has no interactive `InputFile`.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| Half a yen | amounts must equal themselves rounded to the currency | `Submission_reports_every_invalid_field_and_rejects_fractions_of_a_yen` |
| Inverted exchange rate | ±50% band around the indicative rate | `Finance_approves_a_foreign_currency_claim…` |
| A rate stored with too few decimals | `FxRate` column is `numeric(20,8)`, not the default `(19,4)` | same test reads the stored rate back |
| A renamed executable uploaded as a PDF | storage checks the magic number | `Worker_submits_a_claim_with_a_receipt…` |
| A colleague downloads someone's receipt | file owner or permission, else 404 | same test |
| A manager approves their own claim | self-check → 403 | `People_manager_reviews_only_direct_reports_claims_and_never_their_own` |
| Approving twice | state machine → 422 | `Declined_claim_is_corrected_and_resubmitted…` |

## What actually went wrong while building it

- **Eight failing tests, one cause.** The first full run of the integration tests failed eight times with a
  baffling `404 Not Found` on `POST /api/v1/expenses/{id}/approve`. The handler had an optional body parameter
  (`ApproveExpenseBody? body`). In ASP.NET Core a body parameter adds "this endpoint accepts `application/json`"
  to the route. A POST with no body has no `Content-Type`, so it no longer *matched* that endpoint and fell through
  to the foundation's catch-all `/api/{**rest}`, which answers 404. The same trap hit "enroll in a plan". The fix
  reads the optional body by hand (`OptionalBodyAsync` in `ManageEndpoints.cs`).
- **The failure was hidden for a while by the tests themselves.** Several tests called the approve endpoint as an
  *arrange* step and did not check the result. The step silently returned 404 and a later, unrelated assertion
  failed. Every arrange call now ends in `.OkAsync()`, which fails on the spot with the response body.
- **`Approve` changed the claim before its last guard.** The first version set `Status = Approved` and then
  checked that the reimbursement was positive. In the application that is harmless (the exception aborts the
  request, nothing is saved), but a domain method that throws should leave the object untouched. Found while
  writing the unit test for a tiny rate.
- **Default decimal precision.** The foundation maps every `decimal` to `numeric(19,4)`. An NGN→EUR rate of
  0.00060185 would have been stored as 0.0006 — a 0.3% error on every such reimbursement. Caught by reading the
  conventions before writing the configuration, not by a test; the mapping now carries a comment.

## Working with an agent on this

The brief was explicit about the awkward part: "you need a conversion rate: accept it on approval and store it
on the claim — you cannot see the Pay module's FX table". Without that sentence an agent will happily invent a
dependency on a table it cannot see.

What needed deciding without guidance: the indicative-rate table, the sanity band, and excluding contractors.
All three are recorded above so the integrator can overrule them.

A prompt worth reusing:

> "For each money amount in this feature, tell me its currency, where it is rounded, to how many decimals, and
> which test uses a zero-decimal currency."

## Exercises

- **Junior:** require a receipt for claims above 25 units of the organization's billing currency. Done when the
  use case returns a `receipt` field error, the form shows it next to the file input, and a test covers both
  sides of the threshold.
- **Mid-level:** add per-diem claims (a fixed daily allowance by country, no receipt). Watch for: the limit and
  duplicate rules no longer mean the same thing, the amount is derived rather than entered, and the report by
  category must not double count.
