# 32 — Benefits

> **You will learn:** how to model eligibility as a question with an explanation instead of a boolean; how
> enrollment windows and a new-hire window combine; why cover runs in whole months; and why an enrollment
> keeps a copy of the price it was agreed at.
> **Code:** `src/Waypoint.Domain/Benefits/Benefits.cs`, `src/Waypoint.Application/Benefits/Benefits.cs`,
> `src/Waypoint.Web/Components/Pages/Manage/{BenefitsPage,MyBenefits}.razor`,
> `tests/Waypoint.IntegrationTests/Manage/BenefitTests.cs`.

## The problem

Benefits are what make an offer competitive: private health cover in Germany, a pension top-up, a wellness
allowance in Japan. Each plan belongs to one country, costs the employer something each month, and may cost the
worker something too — taken from their pay.

A worked example. Acme offers "Private health top-up" in Germany: the employer pays 180 EUR a month, the
employee 45 EUR. Lukas enrolls on 20 January. His cover starts on **1 February** and 45 EUR is deducted in
February's payroll and every month after. In March he opts out on the 10th: cover and contributions run to
**31 March** and then stop.

## Options we considered

**When cover starts**

- *The day of enrollment.* Then January's contribution is 12/31 of 45 EUR — a part-month amount, with rounding,
  for every enrollment.
- **The first day of the next month (chosen).** No part months ever exist. It is also what most insurers do.

**What an enrollment remembers**

- *Only a link to the plan; read the price from the plan.* Rejected: HR raising the contribution to 60 EUR would
  silently change what Lukas agreed to.
- **A copy of both amounts at enrollment (chosen).** Changing the plan affects future enrollments. This is the
  same idea as storing the FX rate on an expense claim: keep the facts a decision was based on.

**How to say "not eligible"**

- *`bool IsEligible(worker)`.* The page then has to guess why.
- **`string? IneligibilityReason(worker)` (chosen).** Null means eligible; otherwise it is the sentence shown to
  the person. One method serves the rule and the explanation, so they cannot disagree.

**Declining a plan**

- *No record: not enrolled means declined.* Then HR cannot tell "said no" from "has not looked".
- **A `Waived` row (chosen)**, replaced if the worker later enrolls.

## What we built and in what order

1. `BenefitPlan` with its invariants: costs in the country's currency and its decimals, a window with both dates
   or neither, and the eligibility explanation.
2. `BenefitEnrollment`: `Enroll`, `Waive`, `End`, and `CoveredMonths(upTo)` — the list of months payroll may
   charge. This one small method is what chapter 33 builds on.

   ```csharp
   public bool IsOpenFor(DateOnly today, DateOnly? workerStartDate)
   {
       if (EnrollmentOpensOn is not { } opens || EnrollmentClosesOn is not { } closes) return true;
       if (today >= opens && today <= closes) return true;
       return workerStartDate is { } start && today >= start && today <= start.AddDays(NewHireWindowDays);
   }
   ```

3. Use cases: HR manages plans; workers enroll, decline and opt out; HR may enroll someone **outside** the window
   (a "qualifying life event" such as a birth) but never someone the plan does not cover.
4. Pages: one staff page (`/benefits`, with `?plan=` for the detail) and one card per plan for workers.

One eligibility rule is easy to miss: the contribution is deducted from pay, so it must be in the worker's pay
currency. A contractor paid in dollars cannot join a plan that deducts euros — unless the plan costs them nothing.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| Enrolling twice | check, plus a unique index on (plan, worker) for live rows | `Hr_adds_a_plan_on_the_page…` (second attempt → 409) |
| A worker in another country guesses the plan id | `IneligibilityReason` in the use case | same test |
| Enrolling after the window closed | `IsOpenFor`, bypassed only by the HR use case | `Eligibility_and_enrollment_windows_are_enforced…` |
| Opting out before cover began still costs a month | `End` sets the end before the start | `Opting_out_before_cover_begins_leaves_no_covered_month…` |
| Plan price change alters existing deductions | amounts copied to the enrollment | `An_enrollment_keeps_the_contribution_it_was_made_with…` |
| 10,000.5 JPY | decimals checked per currency | `Plan_validation_reports_fields_and_respects_zero_decimal_currencies` |

## What actually went wrong while building it

- **The "enroll" endpoint returned 404 for a worker enrolling themselves.** Same cause as in chapter 31: an
  optional JSON body made a body-less POST fall through to the catch-all route.
- **An edit form that forgot the country.** On the edit form the country is shown in a disabled input (it cannot
  change, because it fixes the currency). Disabled inputs are not posted, so after a validation error the page
  would have re-rendered with an empty country. Spotted on re-reading the page; it now refills the country from
  the loaded plan.
- **A design shortcut to be honest about:** archiving a plan does not end existing enrollments, and there is no
  bulk "end everyone" action. HR ends them one by one.

## Working with an agent on this

The brief listed the nouns (plans, eligibility, windows, enroll, opt out) and one hard requirement: contributions
"flow to payroll as `Deduction` inputs … for each month enrolled". That last phrase drove the design more than
anything else — whole months, a copied price, and `CoveredMonths` all exist to make it easy and exact.

A prompt worth reusing:

> "For every rule that can stop a user, show me the sentence they will read. If two rules can both apply, which
> message wins and why?"

## Exercises

- **Junior:** show the employer's total monthly benefit cost per country on `/benefits`. Done when the number is
  computed by the database (a grouped query), covered by a test with two countries, and never adds two currencies.
- **Mid-level:** add dependants (a partner, children) with a per-dependant contribution. Watch for: the copied
  price becomes a calculation, adding a dependant mid-year is a change with an effective month, and the payroll
  input for a month must still be produced exactly once (read chapter 33 first).
