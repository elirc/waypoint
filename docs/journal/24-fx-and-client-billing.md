# 24 — FX and client billing

> **You will learn:** how to store exchange rates so that history never changes; why a document must carry
> the rate it was converted with; how to hand out invoice numbers with no gaps and no duplicates under
> concurrency; why issued invoices are corrected with credit notes; how to make a report agree with the
> invoices.
> **Code:** `src/Waypoint.Domain/Pay/Fx.cs`, `ClientInvoice.cs`, `src/Waypoint.Application/Pay/FxRates.cs`,
> `Billing.cs`, `Reports.cs`, `src/Waypoint.Infrastructure/Pay/PayAdapters.cs` (`InvoiceNumberAllocator`),
> pages `BillingPage`, `ClientInvoicePage`, `FxRatesPage`, `PayrollReportsPage`,
> `tests/Waypoint.IntegrationTests/Pay/BillingTests.cs`.

## The problem

Waypoint pays people in fifteen currencies and bills each client in one. Somewhere a euro amount becomes a
dollar amount. *FX* (foreign exchange) is that conversion; the *rate* is "how many dollars for one euro".
Rates move every day, and an invoice must not.

Example. On 23 October the Germany run is approved: total cost EUR 10,194.52. Acme's rate for October is
1 EUR = 1.0835 USD, so the funding line on `INV-0008` is USD 11,045.76, plus a USD 599.00 management fee:
USD 11,644.76, due in 14 days. On 1 November the rate becomes 1.0790. If anything recomputed, the invoice
Acme already paid would now "be" USD 11,000.89 — a USD 44.87 hole in the books that nobody created.

So: the rate table changes over time; documents freeze the rate at the moment of conversion; reports use
the frozen rate too.

## Options we considered

**The rate table.** *Chosen:* effective-dated rows: "from this date, 1 `BaseCurrency` = `Rate`
`QuoteCurrency`", with eight decimal places (JPY→USD is about 0.0066; four decimals would lose 40% of the
precision). Rows are facts: a new rate is a new row with a later date. A rate that has not started yet may
be removed; one that is in effect may not.
- *Rejected: one current rate per pair, edited in place.* Simplest, and nobody could ever answer "what
  rate did we use in September?" from the table. (Documents carry their own rate, so billing would survive
  — but audit would not.)
- *Rejected: fetch live rates from a provider at conversion time.* The right source for a real platform,
  as an *input* to this table (a daily job that inserts rows). Calling a rate API inside the approval
  transaction would make payroll approval fail when a third party is down.

**No rate entered.** *Chosen:* a built-in reference table (`ReferenceFxRates`, illustrative, crossed
through USD) is the fallback, and the quote says where it came from ("organization rate" or "reference
rate"). A brand-new organization can be billed on day one.
- *Rejected: refuse to approve payroll until finance enters a rate.* Safe, and a terrible first experience:
  the first approval of every new client would fail.
- *Rejected: silently use the reference rate.* The invoice shows the source and effective date of every
  rate on the line it applied to.

**Where the rate is stored once used.** *Chosen:* on the document. A client invoice line stores the source
amount (EUR 10,194.52), the rate (1.0835), its effective date and its source; the payroll run stores the
rate used for its funding. `FxRateLookup` is called exactly once per conversion; nothing looks a rate up
again for a document that exists.
- *Rejected: store only the converted amount.* Then nobody can explain the number.
- *Rejected: store a foreign key to the `fx_rates` row.* Looks normalised. But the reference fallback has
  no row, and a foreign key invites a join that "helpfully" picks up a corrected rate later.

**Converting totals or parts.** *Chosen:* convert the run total once for the invoice line.
- *Rejected: convert each payslip and add.* 200 rounded conversions drift from one conversion of the sum by
  a few cents, and the invoice would not equal total × rate. (The cost report *does* convert per department,
  because it has to; a test accepts a one-cent difference there and says why.)

**Invoice numbers.** Many jurisdictions require invoice numbers to be sequential without gaps: a missing
number looks like a deleted invoice. *Chosen:* a counter row per organization and series, incremented by
one atomic statement inside the transaction that inserts the invoice:

```sql
INSERT INTO invoice_counters (id, organization_id, series, last_number, created_at, updated_at)
VALUES (@id, @organization, @series, 1, @now, @now)
ON CONFLICT (organization_id, series)
DO UPDATE SET last_number = invoice_counters.last_number + 1, updated_at = EXCLUDED.updated_at
RETURNING last_number
```

The statement takes a row lock that is held until the transaction ends. A concurrent issuer *waits*, then
gets the next number (no duplicates). If the transaction rolls back, the increment rolls back with it (no
gaps).
- *Rejected: a database `SEQUENCE`.* The standard tool for ids, and deliberately non-transactional: a
  rolled-back transaction keeps its number, so every failed approval would burn one.
- *Rejected: `SELECT MAX(number) + 1`.* Two transactions read the same maximum. With a unique index one of
  them fails and must retry; under load it becomes a retry loop.
- *Rejected: assign the number when the draft is created.* A deleted draft would leave a gap. Drafts have
  no number; issuing assigns it.
- The price: issuing invoices for one organization is serialised. That is exactly the requirement.

**When the client is invoiced for payroll.** *Chosen:* inside the approval transaction (chapter 22).
- *Rejected: an outbox subscriber on `payroll_run.approved`.* More decoupled, and it would retry on its
  own. But if no rate can be found the failure would happen in the background, eight retries deep, where
  nobody is looking. In the transaction, the approver sees the error and the run stays unapproved.

**Correcting an issued invoice.** *Chosen:* credit notes — a second numbered document (its own series,
`CN-0001`) that reduces what is owed. Crediting everything outstanding on an unpaid invoice voids it.
- *Rejected: edit or delete the invoice.* The client has the original PDF. Their copy and ours would
  differ, with the same number.

**Funding before payout.** *Chosen:* an approved run can only be paid out when its invoice is paid in
full. An EOR that pays salaries before the client has funded them is lending money.
- *Rejected: pay out regardless and chase the invoice.* A business decision some providers make for trusted
  clients; it would be a per-client credit limit, not the absence of a rule.

## What we built and in what order

1. **`FxRate`, `FxQuote`, `ReferenceFxRates`** and their unit tests (conversion rounds in the *target*
   currency: 599 USD × 151.5151 = 90,757.54… → 90,758 JPY, no fraction of a yen).
2. **`ClientInvoice`**: draft → `AddLine` → `Issue(series, sequence, …)` → `RecordPayment` / `ApplyCredit`.
   Lines can only be added to a draft; the first failing call after `Issue` is `invoice_issued`.
3. **`InvoiceNumberAllocator`** in Infrastructure, behind the port `IInvoiceNumberAllocator`. It refuses to
   run outside a transaction, because a number handed out without one could be burned by a later failure.
4. **`ClientBilling.IssueForRunAsync`** — what an approval invoices:
   - *payroll funding*: gross + reimbursements + employer contributions, converted once;
   - *management fee*: USD 599 per employee, converted to the billing currency;
   - *contractor pass-through*: every contractor invoice paid up to the end of the run's month and not yet
     billed, converted at today's rate, and marked as billed on this invoice;
   - *contractor fee*: USD 49 per contractor per calendar month of payment — a query for existing fee lines
     on non-void invoices makes sure the same contractor-month is never charged twice.
5. **Manual contractor billing** for organizations with no payroll: "draft an invoice" → review → "issue".
   Deleting the draft releases the contractor payments so they can be billed again.
6. **Payments and credit notes**, then the pages, then **the cost report**: final payslips grouped in SQL by
   month, country and department, converted with the rate each run captured. CSV export goes through
   `Csv.Text`, which neutralises cells that a spreadsheet would run as formulas (a department called
   `=HYPERLINK(...)` is written as `'=HYPERLINK(...)`).

"Overdue" is derived (`Issued` and due date before today), as decided in chapter 20; the list filter and
the dashboard count use the same expression in SQL.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| A later rate changes an existing invoice or report | rate stored on the line and on the run | `The_rate_is_captured_on_the_document_and_later_rates_never_change_it` |
| A future-dated rate is used early | lookup takes the newest row with `EffectiveFrom <= date` | same test (a December rate exists and is ignored in November) |
| Two invoices get the same number, or a number is skipped | counter row lock inside the issuing transaction; unique index as backstop | `Invoices_issued_at_the_same_moment_get_consecutive_numbers…` (6 concurrent approvals → INV-0001…0006); `A_number_is_only_used_if_the_transaction_commits…` |
| A run is invoiced twice | unique index on `client_invoices.payroll_run_id` | the two-approvers test in chapter 22 |
| A bank transfer is recorded twice | pre-check + unique (invoice, reference) | `Client_payments_are_recorded_once_per_bank_reference_and_settle_the_invoice` (sequential → 409; 4 parallel → one accepted) |
| An overpayment, a future date, half a cent | validation in the use case and guards on the entity | same test |
| An issued invoice is edited or deleted | `invoice_issued`; credit notes only | `Issued_invoices_are_corrected_with_numbered_credit_notes_and_a_full_credit_voids_them` |
| A contractor payment is billed twice, or charged two fees in a month | `BilledOnInvoiceId`; fee lines keyed by contractor and month | `Paid_contractor_invoices_are_passed_through_once_with_one_fee_per_contractor_and_month` |
| Yen invoices with decimals | conversion rounds in the target currency | `An_organization_billed_in_yen_gets_whole_yen_invoices` |
| The report disagrees with the invoices | same captured rate; final payslips only | `The_cost_report_counts_approved_payroll_only_agrees_with_the_invoices_and_exports_safe_csv` |
| A formula in an exported cell | `Csv.Text` prefixes `= + - @` with an apostrophe | the same test, and `CsvAndParsingTests` |
| Payroll paid before it is funded | use case checks the funding invoice | `Payroll_is_not_paid_out_until_the_client_has_funded_it` |

## What actually went wrong while building it

- **"Paid before now" missed a payment made now.** The manual draft collected contractor invoices with
  `PaidAt < now`. The integration tests run on a frozen clock, so the payment and the draft happened at the
  same instant, and the draft came back "there are no paid contractor invoices waiting" while the page above
  it said there was one. On a moving clock this would almost never happen — which is the worst kind of bug.
  The draft has no reason for a cut-off at all; it now passes "no cut-off", and the payroll path keeps its
  real one (the end of the run's month).
- **One invalid amount lit up two forms.** The invoice page has a payment form and a credit-note form, and
  both commands have a property called `amount`. Field errors are keyed by command property, so an
  unreadable payment amount showed its error under the credit amount as well. A test that counted
  `.field-error` elements expected 2 and found 3. The page now only passes the errors to the form that was
  posted.
- **An unreadable credit amount would have meant "credit everything".** In the credit-note command, a
  missing amount means "all that is outstanding" (useful for the API). The page parses the text field
  itself; text that is not a number parses to nothing — which the command would have read as "everything".
  This was noticed while wiring the handler, before it ran: the page rejects unreadable text itself, and the
  page test posts "all of it" as the amount.
- **The tests passed alone and failed together.** The first full test run returned HTTP 429 from the API in
  four billing tests. The foundation limits the API to 300 requests a minute per credential, and
  cookie-authenticated clients are partitioned by IP address — in the test host every client has the same
  one. Each test class stayed under the limit by itself; the whole suite did not. The Pay test host now
  switches the limiter off (rate limiting is not what these tests are about), and the observation is in the
  handoff because it will bite the other modules' tests too — and, in production, every user behind one
  office NAT shares that bucket.

## Working with an agent on this

The brief's sentence on numbering was: *"Sequential, gap-free invoice numbers per organization (and a test
proving two concurrent issues cannot collide)."* Without the parenthesis an agent writes `MAX + 1`, runs
one request, and reports success. With it, the first thing to design is the test — six approvals fired
with `Task.WhenAll` — and `MAX + 1` cannot pass it.

"Rate captured on the document at the moment of conversion and never recomputed afterwards" did the same
job for FX: the test adds a new rate *after* issuing and asserts the invoice, the run and the report are
unchanged.

Something the brief did not say and the agent had to decide: what to do when no rate exists. The fallback
table and the "source" label on every quote are that decision.

How it was verified: 13 integration tests on billing, FX and reports; the demo seeder issues twelve invoices
through the same code and a test asserts their numbers are `INV-0001` to `INV-0012`; and the pages were
exercised in the running app as the finance persona (record a payment, see the run become payable).

A prompt you can reuse:

> Numbers for <document> must be sequential per <owner> with no gaps and no duplicates. Before writing the
> allocator, write (1) a test that issues N documents concurrently and asserts the numbers are exactly
> 1..N, and (2) a test that allocates inside a transaction, rolls back, and asserts the next allocation
> returns the same number. Do not use a database sequence or MAX+1; explain in a comment why not.

## Exercises

- **Junior:** Add the organization's rate *source* to the FX page's history table as a column ("entered by",
  from `CreatedByUserId`), and show "Waypoint" for reference rates in the "in use" table. *Done when:* an
  integration test adds a rate as finance and finds their name in the row; the table still scrolls
  horizontally inside its card at 375 px.
- **Mid-level:** Add an FX margin. Waypoint converts at the reference rate plus a percentage per client
  (say 1.5%) and must show both the mid rate and the applied rate on the invoice. Decide where the margin
  is configured, which of the two rates the payroll cost *report* should use, and how a credit note for a
  line converted with a margin is calculated. Watch out for: rounding the rate versus rounding the amount
  (they give different cents), and tests that currently assert `amount == source × rate`.
