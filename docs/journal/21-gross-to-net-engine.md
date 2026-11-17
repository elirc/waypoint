# 21 — The gross-to-net engine

> **You will learn:** how to turn an annual salary into a payslip with pure functions; why you round every line
> *before* you add; how proration, unpaid leave and 13th/14th salaries fit one formula; how to test a calculator
> with worked examples that a human can check.
> **Code:** `src/Waypoint.Domain/Pay/GrossToNet.cs`, `src/Waypoint.Domain/Pay/PayPeriod.cs`,
> `tests/Waypoint.UnitTests/Pay/GrossToNetTests.cs`.

## The problem

*Gross-to-net* is the calculation that starts from what the employer promised (gross pay) and ends at what
arrives in the employee's bank account (net pay). In between sit *employee social contributions* (pension,
health insurance and so on, withheld from pay), *income tax*, and other deductions. Beside it sit the
*employer contributions*: money the employer pays on top of gross. The employee never sees it in their
account, but the client company is billed for it.

A worked example, the one every test in this module leans on. Lukas-like employee in Germany, EUR 60,000 a
year, October 2026 (22 working days), nothing unusual:

| Step | Arithmetic | Amount (EUR) |
|---|---|---|
| Base pay | 60,000 / 12 | 5,000.00 |
| Annualised gross | 5,000.00 × 12 | 60,000.00 |
| Pension 9.3% | 60,000 × 0.093 = 5,580 → / 12 | 465.00 |
| Health 8.55% | 60,000 × 0.0855 = 5,130 → / 12 | 427.50 |
| Unemployment 1.3% | 780 → / 12 | 65.00 |
| Long-term care 1.8% | 1,080 → / 12 | 90.00 |
| **Employee social total** | | **1,047.50** |
| Tax base | 60,000 − 12,570 (social) − 12,096 (allowance) | 35,334.00 |
| Income tax | 17,000 × 14% + 18,334 × 30% = 7,880.20 → / 12 | 656.68 |
| **Net pay** | 5,000.00 − 1,047.50 − 656.68 | **3,295.82** |
| Employer contributions | the same four + accident insurance 1.2% (60.00) | 1,107.50 |
| **Total cost** | 5,000.00 + 1,107.50 | **6,107.50** |

The country rates come from `CountryCatalog` (foundation). They are illustrative, not tax advice — the
chapter is about the *shape* of the calculation, which is the same whatever the rates are.

## Options we considered

**Where the engine lives.** *Chosen:* a static, pure function in the Domain project:
`GrossToNetCalculator.Calculate(GrossToNetInput) → GrossToNetResult`. No database, no clock, no services.
- *Rejected: a calculation service in the Application layer that loads the worker and their inputs.* That is
  the natural first idea, and the right one for a calculation that is mostly lookups. Here it would mean
  every edge case needs a database to test. With a pure function, the 65 engine test cases run in well
  under a second.
- *Rejected: SQL (a stored procedure or a view).* Right when the calculation is set-based and the data is
  huge. Wrong here: the rules are branching, per-person logic, and Postgres would hide the rounding decisions
  inside expressions that nobody unit-tests.

**How to work out monthly tax from annual tax tables.** The country data is annual (brackets, caps,
allowance). *Chosen:* annualise the month (× 12), apply the annual rules with the foundation's
`StatutoryCalculator`, divide by 12. Each month stands alone.
- *Rejected: cumulative year-to-date withholding* (tax due on all pay so far this year, minus tax already
  withheld). This is what several real payrolls do and it is more accurate: a bonus in March is taxed at the
  rate the *year* justifies, not as if every month had a bonus. It was rejected for this build because the
  engine would stop being a function of one period — it would need every earlier payslip as input, and a
  correction in an earlier month would ripple forward. That is a good mid-level exercise (see below), not a
  first version.
- *Rejected: official monthly withholding tables per country.* The only correct answer for a real EOR, and
  out of reach for a catalogue of fifteen illustrative countries.

The price of the choice, stated plainly so nobody mistakes it for a feature: in a month with a bonus the
engine over-withholds (the bonus is annualised too), and a mid-month starter's first payslip is taxed as if
they earned half a salary all year. Both are in the class doc comment and in the tests.

**When to round.** *Chosen:* round every line to the currency's minor unit as it is created, then add the
rounded lines. Totals are sums of what is printed.
- *Rejected: carry full precision and round the totals.* The total would be "more exact", and the payslip
  would not add up: three lines showing 33.33 with a total of 100.00. An employee who adds up their own
  payslip is right to complain. A payslip is a document first and a calculation second.
- *Rejected: `double`.* 0.1 + 0.2 ≠ 0.3 in binary floating point. Money is `decimal` everywhere (rule 5 of
  the working agreement), wrapped in `Money` so that currencies cannot be mixed by accident.

**What the engine takes as input.** *Chosen:* its own small vocabulary, `PayItem` (earning, reimbursement,
deduction, unpaid leave days). The application layer maps the cross-module `PayrollInput` and the manual
adjustments onto it.
- *Rejected: let the engine take `PayrollInput` directly.* It lives in the Application project; the Domain
  may not depend on it (the architecture test would fail the build). The mapping is ten lines and buys an
  engine that knows nothing about modules.

## What we built and in what order

1. **`PayPeriod` and `PayrollCalendar` first.** Proration needs "working days between two dates", so the
   calendar came before the calculator. Working days are Monday to Friday; public holidays are paid days, so
   they are deliberately not subtracted.
2. **The full-month happy path**, with the German example above as the first test.
3. **Proration.** One formula covers starters, leavers and unpaid leave:

   ```csharp
   // One division at the end keeps the intermediate value exact for as long as decimal allows.
   Money Share(decimal days) => Round(input.AnnualSalary * days / (country.SalaryMonthsPerYear * workingDays), currency);
   ```

   Base pay is `Share(paidDays)`, where `paidDays` counts working days between
   `max(employment start, period start)` and `min(employment end, period end)`.
4. **Unpaid leave** as *negative earning lines*, so the reduction is visible on the payslip and lowers tax
   and contributions (it reduces gross, unlike a deduction).
5. **13th and 14th salaries.** `SalaryMonthsPerYear` is 13 in the Philippines and Brazil and 14 in Spain.
   Dividing the annual salary by 14 and paying 12 times would silently underpay by two instalments, so the
   engine adds an "extra salary instalment" line in December (13th) and in June and December (14th). One
   test adds up twelve Spanish months and expects exactly the annual salary.
6. **Statutory lines**, by calling the foundation calculator with the annualised gross and dividing each
   line by 12.
7. **Deductions and reimbursements.** A deduction comes off net pay after tax. A reimbursement is added to
   net pay and is never part of gross, so it is never taxed.
8. **The property test** over every country in the catalogue: the lines add up to the totals, every amount
   fits the currency, the result is deterministic.

The whole method, as the class comment states it:

```text
1. Base = annual salary / salary months per year, prorated by working days employed in the month.
2. Gross = base − unpaid leave + extra salary instalment + taxable earnings.
3. Statutory amounts = annual rules applied to (gross × 12), divided by 12.
4. Income tax base = annualised gross − annualised employee social contributions.
5. Net = gross − employee contributions − income tax − deductions + reimbursements.
6. Every line is rounded to the currency's minor unit BEFORE it is summed.
```

## How it can go wrong

| Failure | Guard | Test that proves it |
|---|---|---|
| Yen shown with decimals, or a fraction of a yen paid | every line goes through `Money.Rounded()`, which uses 0 decimals for JPY | `Japan_has_no_minor_unit_so_every_line_is_a_whole_number_of_yen` |
| A payslip that does not add up | totals are sums of rounded lines | `For_every_country_the_payslip_adds_up_and_every_amount_fits_the_currency` (45 cases) |
| Several unpaid-leave lines leave or take a stray cent | each line is the difference of two rounded *running totals* | `Several_unpaid_leave_lines_can_never_take_more_than_the_base_pay_even_after_rounding` |
| Unpaid leave larger than the days payable | capped at paid days | `Unpaid_leave_is_capped_at_the_days_that_were_payable` |
| Someone not employed in the period gets a payslip | `not_employed_in_period` | two tests, one for "starts later", one for "already left" |
| A reimbursement is taxed | it is a separate category that never enters gross | `A_bonus_is_taxed_a_deduction_is_taken_after_tax_and_a_reimbursement_is_never_taxed` |
| Contributions ignore the annual cap | the cap is applied to the annualised gross | `Contribution_caps_apply_to_the_annualised_salary` |
| Deductions exceed pay | the engine reports negative net; `PayrollRun.Submit` refuses to submit it | `Deductions_larger_than_pay_produce_negative_net…` and the run test `An_empty_run_or_one_with_negative_net_pay_cannot_be_submitted` |

The cumulative rounding deserves a closer look, because the naive version looks fine until a specific
number meets it. EUR 61,000 a year is 5,083.33 a month. A whole month of unpaid leave arrives as three
requests of 7, 7 and 8 days:

```text
Rounding each line on its own:   1,617.42 + 1,617.42 + 1,848.48 = 5,083.32   → one cent of pay for a month not worked
Rounding the running total:      1,617.42,  1,617.43,  1,848.48 = 5,083.33   → exactly the base
```

```csharp
var amount = Share(unpaidTotal + days) - Share(unpaidTotal);   // difference of two rounded running totals
```

The same technique (often called *largest remainder* or *cumulative rounding*) is how you split any amount
into parts that must add back up to the whole — instalments, cost allocations, invoice lines.

## What actually went wrong while building it

- **The first unpaid-leave code rounded each line on its own** and then had a guard that threw
  `negative_gross` "if rounding pushes gross below zero". Writing the comment for that guard is what exposed
  the problem: an exception that blocks a whole country's payroll because of a cent is not a guard, it is an
  outage. The line-by-line rounding was replaced with the running-total version before the first test run,
  and the guard was deleted. The test above pins the 61,000 case.
- **Culture-sensitive formatting slipped into descriptions.** `$"{days:0.##} days"` and, later,
  `$"… at {rate:0.########}"` format with the server's current culture; on a German server the payslip
  would read "1,5 days". Both now use `CultureInfo.InvariantCulture` /
  `FormattableString.Invariant`. Nothing failed — it was found by re-reading the code with "what if the
  server is not en-US?" in mind, and the CSV test now switches the culture to de-DE on purpose.
- **The expected values were not trusted until they were computed twice.** The tests' numbers came from an
  independent 80-line Python re-implementation of the method (using `decimal`), not from running the C# code
  and pasting its output. The two agreed on all 18 scenarios the first time, which says more about the
  simplicity of the method than about care — but pasting the engine's own output into its test would have
  proved nothing.

## Working with an agent on this

The brief asked for an engine that is "pure, in Domain … deterministic and exhaustively unit-tested with
worked examples written out in the tests", and to "state the simplification in the journal". Three things
made that instruction work:

- *"Pure, in Domain"* is checkable: the architecture tests fail if the Domain touches EF Core or the clock.
  An agent does not have to remember the rule.
- *"Worked examples written out"* changes what the tests look like. Compare `Assert.Equal(3295.82m, net)`
  with the comment block above `Germany_full_month_worked_example`: a reviewer can verify the second with a
  calculator, so the test documents the method as well as pinning it.
- *"State the simplification"* gives permission to simplify and an obligation to say so. Without it an
  agent tends either to over-build (fifteen countries of real withholding tables) or to hide the shortcut.

How it was verified: 160 Pay unit test cases, of which 65 are this engine; an independent calculation of the
expected figures; and, later, the same figures appearing on real payslip pages in the running app.

A prompt you can reuse:

> Write a pure function `Calculate(input) → result` for <calculation>. No I/O, no clock, `decimal` only.
> Round every output line to the currency's minor unit before summing. For each rule, write one test whose
> comment shows the arithmetic by hand with real numbers, and one property test over all <catalogue entries>
> asserting that the lines add up to the totals. List every simplification you made in the doc comment.
> Do not derive expected values by running your own code.

## Exercises

- **Junior:** Add a fourth salary pattern: a country that pays a 13th salary split half in June and half in
  December. Change `ExtraInstalmentName` (and the amount) and add a test that twelve months still add up to
  the annual salary. *Done when:* the new test and all existing tests pass, and the property test did not
  need changing.
- **Mid-level:** Replace the per-period annualisation of income tax with cumulative year-to-date
  withholding: tax this month = tax due on (year-to-date taxable pay, annualised by months elapsed) minus
  tax already withheld. The engine must stay pure, so the earlier figures have to arrive as input. Watch
  out for: the first month of employment mid-year, a negative result (refund) after an unpaid month, and
  what a correction to an already-approved month now means for later ones.
