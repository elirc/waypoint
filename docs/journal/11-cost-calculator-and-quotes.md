# 11 — The cost calculator and saved quotes

*Entry dated 15–16 November 2026. Written by the People agent.*

> **You will learn:** how to compute money in two currencies without ever losing a cent or inventing half a yen; why an exchange rate needs more decimal places than the amounts it converts; why a saved quote must be a snapshot; and how to make a read-only calculation bookmarkable.
> **Code:** `src/Waypoint.Domain/People/CostEstimate.cs`, `src/Waypoint.Domain/People/Quote.cs`, `src/Waypoint.Application/People/Quotes.cs`, `src/Waypoint.Web/Components/Pages/People/CostCalculator.razor`, `tests/Waypoint.UnitTests/People/PeopleDomainTests.cs` (`CostCalculatorTests`).

## The problem

Before Acme hires Aiko, finance asks one question: *what will she cost us per month, in dollars?*

Her salary is the smaller part of the answer. An employer also pays **employer contributions**: social insurance amounts that are owed on top of the gross salary and never appear on the payslip. And Waypoint charges a **management fee** for being the legal employer.

A worked example, with the numbers the application produces. Aiko is offered a gross salary of 9,200,000 JPY a year.

| Line | Rule in the country catalogue | Per year (JPY) |
|---|---|---|
| Gross salary | | 9,200,000 |
| Employees' pension | 9.15% of at most 7,800,000 | 713,700 |
| Health insurance | 5% | 460,000 |
| Employment insurance | 0.9% | 82,800 |
| Workers' accident insurance | 0.3% | 27,600 |
| Child-rearing contribution | 0.36% of at most 7,800,000 | 28,080 |
| **Total employment cost** | | **10,512,180** |

Acme is billed in US dollars. At an indicative rate of 1 JPY = 0.0066 USD the year costs 69,380.39 USD. Add the fee of 599 USD a month (7,188 a year) and the answer to finance is **76,568.39 USD a year, 6,380.70 USD a month**.

Three things in that small table can go wrong: the cap on the pension line, the yen (which has no cents), and the exchange rate.

## Options we considered

### Where does the exchange rate come from?

**FX** means foreign exchange: the price of one currency in another.

- **Ask the Pay module.** It will need rates for invoices. But the rules of the build say modules talk only through the seams in `Ports.cs`, and there is no FX seam. Guessing another agent's type names is forbidden. Rejected for now; noted for integration.
- **A database table of daily rates fed by a provider.** This is what production needs. It also needs a provider contract, a refresh job, staleness alarms and a decision about weekends. That is a module of its own, not a detail of a quote screen.
- **A small table of indicative rates in code, with its date, and an optional rate typed by the user (chosen).** `ReferenceFx` holds "US dollars per unit" for each supported currency and one `AsOf` date. The page prints the rate and the date next to every converted figure, and says that invoices will use the rate on the day payroll is funded. A user with a bank quote can type their own rate.

The principle: when you cannot make a number exact, make its assumption impossible to miss.

### Recalculate a saved quote, or freeze it?

- **Store only the inputs (country, salary) and recompute when the quote is opened.** Small and always "up to date". Rejected: a quote is something a manager approved. If Germany's pension cap changes in January, the quote approved in November must still show November's number, or nobody can explain the difference later.
- **Freeze everything (chosen).** `Quote.Create` copies every amount, the rate, the rate's date and the contribution lines. The lines are stored as one JSON column because they are only ever read together with their quote.

### GET or POST for the calculation?

A calculation changes nothing. So the form uses `method="get"`: the inputs go into the query string (`/tools/cost-calculator?country=JP&salary=9200000`), the result page can be bookmarked or pasted into a chat, and the browser's back button works. Only **saving** a quote is a POST with an antiforgery token.

Rejected: an interactive widget that recalculates on every keystroke (`@rendermode InteractiveServer`). `CLAUDE.md` allows it for pure domain code, and this calculator is pure. But the page also lists saved quotes from the database, and a mixed page is where the "one DbContext per request" trap bites. A full round-trip per calculation is fast enough and has no moving parts.

## What we built and in what order

1. **The pure calculator, with unit tests, before any page.** It reuses the foundation's `StatutoryCalculator` for the contribution lines and adds conversion and fee:

```csharp
var employer = StatutoryCalculator.EmployerCost(country, annualGross);
var annualCost = employer.TotalCost;

// Annual figures are the source of truth. Monthly figures are annual / 12, rounded once, for budgeting:
// twelve rounded months need not add back up to the annual number, and the UI says so.
var monthlyCost = (annualCost / 12m).Rounded();
var annualCostBilling = annualCost.ConvertTo(billing, fxRate);
var monthlyCostBilling = (annualCostBilling / 12m).Rounded();
var fee = monthlyFee.Rounded();
var annualFee = (fee * 12m).Rounded();
```

   Every value is a `Money` (a decimal amount plus a currency code). `Money` refuses to add yen to dollars; the only way across is `ConvertTo` with an explicit rate. `.Rounded()` rounds to the currency's own minor unit: two decimals for USD, **zero for JPY**.

2. **One function shared by "calculate" and "save".** `QuoteMath.BuildAsync` validates the inputs and prices them. `CalculateCost` returns its result; `SaveQuote` stores it. A saved quote can therefore never differ from what was on screen a second earlier.

3. **The column for the rate.** The foundation maps every `decimal` to `decimal(19,4)`. That is right for money. It is wrong for rates:

```csharp
// The global decimal(19,4) would turn NGN→USD 0.00065 into 0.0007 (an 8% error). FX rates need more decimals than money.
builder.Property(q => q.FxRate).HasPrecision(18, 8);
```

4. **The page**, then **quote → hire**: "Start a hire from this quote" creates a hire draft with country and salary filled in, and the quote is marked Converted when that hire is created (chapter 12).

Permissions: any staff role with `workers.read` may calculate (finance and people managers run numbers too). Saving, listing and converting need `workers.manage`.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| A cap is applied to the rate instead of the salary | `StatutoryCalculator` caps the *basis* | `A_contribution_cap_limits_the_basis_not_the_rate` |
| Half a yen appears somewhere | `.Rounded()` at every step; test asserts whole numbers | `Yen_amounts_never_have_decimals_at_any_step` |
| A USD fee shown to a JPY-billed client has decimals | Fee is converted, then rounded in the target currency | `A_usd_fee_shown_to_a_yen_client_is_whole_yen` |
| A small rate is rounded away in the database | `HasPrecision(18, 8)` | `QuoteTests.A_quote_is_saved_from_the_page_and_keeps_a_small_fx_rate_exactly` |
| Yen and dollars are added | `Money` throws `currency_mismatch` | `The_fee_must_already_be_in_the_billing_currency` |
| A quote changes after the catalogue changes | Snapshot columns + JSON lines | `A_saved_quote_is_a_snapshot_of_the_estimate` |
| Another tenant opens a quote by id | Tenant filter → 404 | `Saving_needs_workers_manage_and_quotes_are_tenant_scoped` |
| A combination of country and currency crashes | Loop over all 15 countries × 19 currencies | `Every_catalogue_country_can_be_priced_in_every_known_currency` |

That last test is cheap insurance. It took four lines and it exercises 285 combinations, including the three-decimal Kuwaiti dinar.

## What actually went wrong while building it

**The precision problem was found by arithmetic, not by a failing test.** While typing the Nigerian naira rate (0.00065) into the reference table, I checked it against the foundation's convention of four decimal places. 0.00065 becomes 0.0007. On a 21,600,000 NGN salary that is an error of more than a thousand dollars a year. The column got its own precision *and* a test that saves a naira quote through the real page and reads the rate back. The lesson is not "I was careful". It is: when a convention says "all decimals are money", look for the decimals that are not money.

**A "custom rate" between a currency and itself.** If the client is billed in EUR and the employee is paid in EUR, a typed rate of 1.1 would silently inflate the bill by 10%. `QuoteMath` ignores a custom rate when both currencies are the same. I noticed this while writing the page hint ("units of the totals currency per 1 unit of local currency") and asking what that sentence means when the two are identical.

**Monthly times twelve is not annual.** 76,568.39 / 12 = 6,380.6992, shown as 6,380.70. Twelve of those is 76,568.40, one cent more than the annual figure. There is no fix; it is how rounding works. The decision was which number is the truth (the annual one) and to print the assumption on the page instead of hiding it.

**Finance cannot save a quote.** Saving needs `workers.manage`, which finance does not hold. That was a deliberate, quick decision to avoid inventing "my own quotes" visibility rules. It may be the wrong product call; it is listed in the handoff.

## Working with an agent on this

The brief said: "in local currency and the client's billing currency (state the FX assumption clearly)". The words in brackets did real work. Without them an agent will happily multiply by a constant and show a clean number.

What the agent needed to decide alone: where rates come from when no seam exists. The safe pattern is to solve it locally, label it as indicative, store the rate used, and report the missing seam upward — not to reach into another module.

Verification: the worked example in this chapter is the output of the running application for the demo organization, and the same numbers are asserted in `Yen_amounts_never_have_decimals_at_any_step`.

A prompt worth reusing:

> For every number this feature shows, tell me: its currency, where it is rounded, and which other number it must add up to. Then write one test with a zero-decimal currency and one with a rate smaller than 0.001.

## Exercises

- **Junior:** The calculator shows employer contributions only. Add a second card, "What the employee takes home", using `StatutoryCalculator.EmployeeContributions` and `IncomeTax`. Done when a unit test pins the German net pay for 60,000 EUR and the page labels it as an estimate.
- **Mid-level:** Replace `ReferenceFx` with a port, `IFxRates.GetAsync(from, to, date)`, backed by a table of daily rates. Decide what happens when today's rate is missing (fail, use yesterday's, use the last known?), make the quote record which date's rate it used, and keep saved quotes unchanged. Watch out for: a rate and its inverse disagreeing, and tests that depend on today's date.
