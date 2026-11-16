# The Waypoint engineering journal

This journal is the second deliverable of the project, next to the software. It is written for a
**junior or mid-level engineer** who wants to learn how a production-grade business application is designed
and how to build one by *directing AI agents* instead of typing every line.

Read it in order the first time. Each chapter is a dated entry from the build: what we were trying to do,
the options on the table, what we chose and why, what we rejected and why, what went wrong, and what to practise.

## Contents

| # | Chapter | Written by |
|---|---|---|
| 00 | [How to read this journal](00-how-to-read-this.md) | Orchestrator |
| 01 | [The product: what an Employer of Record actually sells](01-the-product.md) | Orchestrator |
| 02 | [Choosing the stack](02-choosing-the-stack.md) | Orchestrator |
| 03 | [Architecture: a modular monolith with executable rules](03-architecture.md) | Orchestrator |
| 04 | [Build order: why the foundation came first](04-build-order.md) | Orchestrator |
| 05 | [The foundation, decision by decision](05-the-foundation.md) | Orchestrator |
| 06 | [Agentic engineering: briefs, ownership, worktrees, verification](06-agentic-engineering.md) | Orchestrator |
| 10–19 | People: hiring, contracts, onboarding, compliance, offboarding | People agent |
| 20–29 | Pay: payroll, contractor payments, billing | Pay agent |
| 30–39 | Manage: time off, expenses, benefits, integrations, reporting | Manage agent |
| 90 | [Integration: merging three agents' work](90-integration.md) | Orchestrator |
| 91 | [Review findings and the defect table](91-review-and-defects.md) | Orchestrator |
| 92 | [Retrospective and what to build next](92-retrospective.md) | Orchestrator |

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