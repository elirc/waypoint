# 01 — The product: what an Employer of Record actually sells

> **You will learn:** how to study a product category before writing code, how to turn "clone X" into a
> scope you can finish, and how to decide what to leave out on purpose.
> **Code:** nothing yet. This chapter is the thinking that happened before the first file.

## The problem

The request was one sentence: *build a production-quality clone of a global employment platform, in C# and .NET.*

"Clone" is a trap word. Copy the screens and you get a hollow demo. Copy the name, logo or wording and
you have taken something that is not yours. What is worth reproducing is the **job the product does**
and the **hard parts that make it a business**. So the first hour went on understanding the business.

### What these companies sell

A company in the United States wants to hire Aiko, a designer who lives in Japan. To employ her
directly it would need a Japanese legal entity, a Japanese payroll, knowledge of Japanese labour law,
and someone to file Japanese social insurance. That takes months and a lot of money.

An **Employer of Record** already has an entity in Japan. It becomes Aiko's legal employer: it signs
the employment contract, runs her payroll, pays her taxes and social contributions. The US company
directs her daily work and pays the EOR an invoice: Aiko's total employment cost plus a monthly fee.

The same platforms also manage **independent contractors** (the worker invoices, the platform pays),
because most customers have both. Around those two cores sit the things every employer needs:
onboarding, documents, time off, expenses, benefits.

### The actors

| Actor | Wants | In Waypoint |
|---|---|---|
| Client company — owner/admin | To run everything, control who has access | `Owner`, `Admin` roles |
| Client company — HR | To hire, onboard, stay compliant | `HrManager` |
| Client company — finance | To approve payroll and pay invoices | `FinanceManager` |
| Client company — team lead | To approve leave and expenses for their reports | `PeopleManager` |
| Worker — employee or contractor | To sign, get paid, take leave, claim expenses | `Worker` + a linked worker record |
| The platform's own staff | To keep the system healthy | platform admin flag |

Writing this table early paid for itself: it became the permission model almost unchanged.

### The flows that are the product

1. **Quote** — "what will it cost to employ someone on ¥9.2M in Japan?" (salary + employer costs + fee).
2. **Hire** — capture the role, generate a compliant contract, get it signed.
3. **Onboard** — collect documents and bank details, check them, activate the worker.
4. **Pay** — run monthly payroll per country: gross → taxes and contributions → net; approve; pay.
5. **Bill** — invoice the client in *their* currency for payroll funding plus fees.
6. **Manage** — time off, expenses and benefits, all of which change what payroll pays.
7. **Offboard** — end the engagement lawfully, pay the final amount, stop everything afterwards.

Notice that flows 4–6 are tangled: unpaid leave reduces pay, approved expenses add to it, benefits
deduct from it. That tangle is the central design problem of the system and the reason chapter 03
spends so long on *seams*.

## Options we considered

### How much of the category to build

- **Everything a market leader has** (visas, equity, entity management, 180 countries). Rejected: most
  of that is operations and legal partnerships, not software. Building screens for services that do
  not exist behind them would be decoration.
- **A thin demo of one flow** (say, only payroll). Rejected: the interesting engineering is in how
  the flows meet. One flow alone would never force a decision about tenancy, permissions or money.
- **Chosen: the seven flows above, end to end, for fifteen countries, with the external world
  simulated behind interfaces.** Deep enough that every hard problem appears; narrow enough to finish
  and verify.

### What to simulate, and how honestly

A real platform moves real money and files real taxes. We cannot and should not. The rule adopted:

> Anything that touches the outside world sits behind an interface, has a deterministic simulated
> implementation, and the journal says exactly what a real integration would add.

| Real-world thing | In Waypoint | What a real one adds |
|---|---|---|
| Bank payouts | `IPaymentGateway` with a simulator | Webhooks, reconciliation, settlement delays, chargebacks |
| E-signature | Typed name + timestamp + IP + content hash | A signature provider, identity verification, certificate trail |
| Tax rules | Simplified brackets and rates in code | Licensed tax engines, yearly updates, edge cases by the hundred |
| Email | Logged unless SMTP is configured | Deliverability, templates, bounce handling |
| File storage | Local disk behind `IFileStorage` | Object storage, virus scanning, retention policies |

The country data deserves its own warning, repeated in the code: **the rates are illustrative.** They
are shaped like the real thing (caps, brackets, 13th-month pay, zero-decimal yen) because the *shape*
is what stresses the design. They are not advice.

### What to call it

- **Reuse the original's name and look.** Rejected outright: that is someone else's brand.
- **Chosen: an original name and visual identity ("Waypoint").** A clone of a product *category* is
  normal engineering practice — every payroll system has pay runs. Copying a specific company's
  identity is not.

## What we built and in what order

Nothing was built in this phase. Its output was three short lists that everything else hangs off:

1. the actor table above (→ roles and permissions, chapter 05);
2. the seven flows (→ three modules: People = 1–3 and 7, Pay = 4–5, Manage = 6; chapter 04);
3. the simulation table (→ the ports in `src/Waypoint.Application/Abstractions/Ports.cs`).

## How it can go wrong

- **Scope by screenshot.** Listing screens instead of flows produces pages with no behaviour behind
  them. Guard: every feature in a brief is phrased as something a named actor achieves.
- **Fake depth.** A "payroll" that multiplies salary by 0.7 teaches nothing. Guard: the briefs name
  the hard cases explicitly (proration, zero-decimal currencies, paying twice, approving your own run).
- **Silent simulation.** A simulated payment that looks real is a lie waiting to be believed. Guard:
  the simulator is named as one, lives behind a port, and the journal states the gap.

## What actually went wrong

Two assignments in the first draft of the module split were wrong, and both for the same reason.

**Expenses started in the Pay module**, because reimbursements are paid through payroll. But an
expense claim is submitted, reviewed and approved exactly like a leave request, by the same people,
and has nothing to do with gross-to-net maths. It moved to Manage, and the question "then how does
payroll learn about it?" produced the `IPayrollInputProvider` seam (chapter 03).

**The dashboard was first given to the Manage module** as a page. A dashboard shows headcount, the
next payroll and pending approvals — data owned by all three modules. Whoever owned the page would
have had to reach into the other two. It became a thin foundation page that asks every module for
its contribution (`IDashboardContributor`).

The pattern: when a feature is assigned by *where its result shows up* instead of by *who owns its
data*, the assignment forces one module to know another's internals. Assign by data ownership, then
add a seam for the place the results meet. For the same reason the worker portal is not a module —
it is a set of pages, one per module, under `/me`.

## Working with an agent on this

Product discovery is the part to do *with* a model, in conversation, not hand off to one. Useful
prompts are questions that expose what you have not thought about:

> "List the ways unpaid leave, expenses and benefits each change a payslip. For each, say what has to
> be true so it is applied exactly once."

The answer to that one became the `IPayrollInputProvider` interface.

## Exercises

- **Junior:** Pick a product you use daily. Write its actor table and its five core flows in one page.
  Then mark each flow with the external systems it depends on. You have just written the first page
  of a design document.
- **Mid-level:** Waypoint supports EOR employees and contractors. A third engagement type exists in
  the market: the client has its own entity and wants *payroll only*. Write down which of the seven
  flows change, which stay identical, and what you would add to `WorkerType`. Decide whether it is a
  new worker type or a new property of the organization — and what evidence would change your mind.
