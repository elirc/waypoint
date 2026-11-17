# The Waypoint engineering journal

This journal is the second deliverable of the project, next to the software. It is written for a
**junior or mid-level engineer** who wants to learn how a production-grade business application is designed
and how to build one by *directing AI agents* instead of typing every line.

Read it in order the first time. Each chapter is a dated entry from the build: what we were trying to do,
the options on the table, what we chose and why, what we rejected and why, what went wrong, and what to practise.

## Contents

| # | Chapter | Written by |
|---|---|---|
| 00 | [How to read this journal](00-how-to-read-this.md) | Orchestrator (Fable) |
| 01 | [The product: what an Employer of Record actually sells](01-the-product.md) | Orchestrator (Fable) |
| 02 | [Choosing the stack](02-choosing-the-stack.md) | Orchestrator (Fable) |
| 03 | [Architecture: a modular monolith with executable rules](03-architecture.md) | Orchestrator (Fable) |
| 04 | [Build order: why the foundation came first](04-build-order.md) | Orchestrator (Fable) |
| 05 | [The foundation, decision by decision](05-the-foundation.md) | Orchestrator (Fable) |
| 06 | [Agentic engineering: briefs, ownership, worktrees, verification](06-agentic-engineering.md) | Orchestrator (Fable) |
| 10 | [The People domain model](10-people-domain-model.md) | People agent (Fable) |
| 11 | [The cost calculator and saved quotes](11-cost-calculator-and-quotes.md) | People agent (Fable) |
| 12 | [The hire flow and contracts](12-hire-flow-and-contracts.md) | People agent (Fable) |
| 13 | [Onboarding and documents](13-onboarding-and-documents.md) | People agent (Fable) |
| 14 | [Compliance, compensation changes and offboarding](14-compliance-and-offboarding.md) | People agent (Fable) |
| 20 | [The Pay domain model](20-pay-domain-model.md) | Pay agent (Fable) |
| 21 | [The gross-to-net engine](21-gross-to-net-engine.md) | Pay agent (Fable) |
| 22 | [Payroll runs and approval](22-payroll-runs-and-approval.md) | Pay agent (Fable) |
| 23 | [Contractor invoices and payments](23-contractor-invoices-and-payments.md) | Pay agent (Fable) |
| 24 | [FX and client billing](24-fx-and-client-billing.md) | Pay agent (Fable) |
| 25 | [Money movement: the failure modes, one by one](25-money-movement-failure-modes.md) | Pay agent (Fable) |
| 30 | [Time off: a ledger, not a number](30-time-off-ledger-and-policies.md) | Manage agent (Fable) |
| 31 | [Expenses and reimbursement](31-expenses-and-reimbursement.md) | Manage agent (Fable) |
| 32 | [Benefits](32-benefits.md) | Manage agent (Fable) |
| 33 | [The payroll seam: three features feed payroll without knowing it exists](33-payroll-seam.md) | Manage agent (Fable) |
| 34 | [Webhooks and SSRF](34-webhooks-and-ssrf.md) | Manage agent (Fable) |
| 35 | [Audit log, reports and the operations console](35-audit-reporting-and-operations.md) | Manage agent (Fable) |
| 90 | [Integration: merging three agents' work](90-integration.md) | Orchestrator (Opus) |
| 91 | [Independent review and the defect table](91-review-and-defects.md) | Orchestrator (Opus) |
| 92 | [Retrospective and what to build next](92-retrospective.md) | Orchestrator (Opus) |

Chapters 00–06 were written before and during the parallel build; module chapters by the agent that built the
module; 90–92 after integration. The Pay agent stopped before integration and the remaining work was finished
with Claude Opus (chapter 90 explains). Where a later chapter corrects an earlier one, the earlier chapter carries a
dated integration note rather than being silently rewritten.

## Chapter template (module chapters must follow it)

```markdown
# NN — Title

> **You will learn:** three or four concrete things.
> **Code:** the folders/files this chapter explains.

## The problem
What the business needs, in plain language, with one worked example (real numbers, real dates).

## Options we considered
For each real alternative: what it is, when it is the right choice, why we did not pick it here.
(At least two rejected options per significant decision. "We didn't think about it" is not an option.)

## What we built and in what order
The sequence of steps and why that sequence (what each step unlocked or de-risked).
Show the important 10–30 lines of code, not everything; link to files for the rest.

## How it can go wrong
The failure modes this design guards against (races, retries, partial failure, wrong tenant, rounding)
and the test that proves each guard works.

## What actually went wrong while building it
Honest notes: bugs found, wrong first attempts, things the tests caught. No invented drama, no hiding.

## Working with an agent on this
What the brief said, what the agent needed to be told explicitly, how the result was verified,
and one prompt a reader could reuse.

## Exercises
- **Junior:** a small, safe change with a clear definition of done.
- **Mid-level:** a design-level change (new rule, new failure mode, new seam) and what to watch out for.
```

House style: plain English, short sentences, define every domain term the first time (EOR, gross-to-net,
accrual, four-eyes, idempotency, outbox). Explain *why* before *how*. Prefer a concrete example to an
abstract claim. Never write "simply" or "just".