# 91 — Independent review and the defect table

> **You will learn:** how to commission a review that finds real problems instead of confirming your own;
> how to triage findings; why two of the worst defects in this project were *design* errors rather than
> coding slips; and how each fix was proven.
> **Code:** `tests/Waypoint.IntegrationTests/CrossModule/ReviewFindingTests.cs`,
> `tests/Waypoint.UnitTests/Foundation/ReviewFindingUnitTests.cs`, commit `c2f8497`.

## The problem

By the end of integration (chapter 90) the system had 690 passing tests, a clean UI sweep and an orchestrator
who had read most of the code. That is exactly the moment a review is least likely to be done well by the
person who did the work: they know what the code is *supposed* to do, and they read it that way.

## How the review was set up

A fresh agent (Claude Opus) with no access to this journal's integration chapter or to the orchestrator's
conclusions. Its brief, in full intent:

- **Goal:** find real defects before release in a multi-tenant HR and payroll system built quickly by several
  agents. "Assume there are bugs."
- **Read-only.** It could not build or run anything (the orchestrator was building in the same folder), so every
  claim had to come from tracing code.
- **Priority list of defect classes**, most damaging first: tenant isolation, authorization, money, state
  machines and races, input/output security. Each with *where to look* (every `IgnoreQueryFilters`, every
  raw SQL call, every non-tenant entity, every self-approval path).
- **Evidence standard:** file and line, a concrete scenario (who does what, with what input, what goes wrong),
  severity, a suggested fix — and only for findings traced end to end from the endpoint to the query. Doubts were
  to be reported separately as "suspicious, not confirmed".
- **Coverage report:** finish with the areas checked and found sound, so silence could be told apart from
  "did not look".

Three choices in that brief did most of the work. *Giving it the code and not the conclusions* kept it from
confirming what the orchestrator believed. *Demanding a scenario* filtered out style opinions. *Asking what it
found sound* made the review auditable: you can see that it checked both `IgnoreQueryFilters` calls and every
`Membership` query, so their absence from the findings means something.

## The findings

| # | Severity | Defect | Root cause | Fix | Proof |
|---|---|---|---|---|---|
| F1 | **High** | Anyone with `workers.manage` could invite an address they control as an *existing* worker, accept, and become that worker: read their payslips, then change their bank details so the next payroll paid the attacker. The "your bank details changed" alert went to the attacker too. | The foundation's `InviteMember` trusted the `workerId` and email it was given. The People module's own onboarding always passed the worker's email — but the generic API did not have to. | Worker invitations must use the address on the worker record and only while the worker has no login; `Worker.LinkUser` refuses to move an existing link; unique index on `memberships(organization_id, worker_id)`. | `F1_a_worker_invitation_cannot_hijack…`, `A_workers_login_link_cannot_be_moved…` |
| F2 | **High** | The client's own finance user could record a "payment" they never made (or pay a cent and credit-note the rest), which marked the funding invoice paid and released payroll — Waypoint pays out with no money received. The same role could credit away Waypoint's fees and set the FX rates the client is billed at. | A **domain modelling** error: `billing.manage` was given to client roles. In an Employer of Record, recording that the client paid is the *provider's* act, not the customer's. | `billing.manage` is now a platform-operated permission: no organization role holds it, not even a client Owner; only Waypoint operators (platform-admin users) do. | `F2_the_client_cannot_fund_its_own_payroll…`, `Permission_matrix_keeps_duties_separated`, the 403 assertion in the FX test |
| F3 | Medium | Removing a €5,000 bonus while someone else clicked *Calculate* on a draft run could leave the bonus on the payslips with no adjustment row explaining it. | Adjusting a draft writes only the adjustment row, so the run's concurrency token never changes and cannot detect the race. | Calculate, add-adjustment and remove-adjustment all lock the run first (`LockForUpdateAsync`, the tool built for the payout deadlock in chapter 90). | Covered by the run locking path; the existing concurrent-calculation tests still pass |
| F4 | Low | A stolen session survived the victim changing their password; removing someone's operator flag did not take effect until their cookie expired. | Sessions were revalidated against the membership's security stamp, which only rotated on role changes. | Password change rotates every membership's stamp (and re-issues the current session so the user stays signed in); validation also re-checks the operator flag. | `F4_changing_a_password_invalidates_every_other_session` |
| F5 | Low | With email not configured, invitation links — which are credentials — were written to the logs. | The development fallback logged whole email bodies. | Log recipient and subject only. | Code review (logging is not asserted) |
| F6 | Low | Contractor invoices accepted HTML, CSV and text attachments, although the error message promised PDF/PNG/JPEG. | Validated against the platform's full content-type list instead of the upload list other modules used. | One named set, `StoredFile.UploadableDocumentTypes`. | `Only_documents_and_images_can_be_uploaded…` |

Two items from the reviewer's "suspicious, not confirmed" list were cheap and clearly right, so they were fixed
too: an HR manager could change **their own** salary and adjust **their own** leave balance. Self-approval was
guarded everywhere else; these two paths had been missed. Test: `Staff_cannot_change_their_own_pay_or_leave_balance`.

## Triage: what was not changed, and why

| Reviewer's note | Decision |
|---|---|
| The JSON API accepts session cookies without an antiforgery token; `SameSite=Lax` protects against other sites but not against a sibling subdomain. | Accepted for now and recorded. The fix (require a custom header or a token for cookie-authenticated API writes) changes every client; it belongs in the production checklist in chapter 92, not in a late patch. |
| An approver may type an FX rate up to ±50% from the suggested one; a colluding manager could inflate a reimbursement. | Accepted as a product trade-off (real rates on receipts vary). Narrowing the band is chapter 31's exercise. |
| `LockForUpdateAsync` locks by id without a tenant predicate. | Accepted: it only locks, never reads or writes, and ids are unguessable. |
| Webhook delivery errors show the private IP a blocked host resolved to. | Accepted, low value to an attacker; recorded. |
| Contractor invoices can be paid before the client funds them (Waypoint fronts the money and bills it afterwards). | Not raised by the reviewer; noticed while fixing F2. It is a credit-risk *product* decision, not a defect. Recorded for the product owner. |

Triage is part of the review. "Fix everything" is not a plan; each finding gets a decision and a reason, and
the reasons are written down where the next engineer will find them.

## Why the worst two were not coding slips

Read F1 and F2 again. Neither is a missing `if` in otherwise sound code.

- **F1** existed because a *foundation* use case was general (invite anyone, link any worker) and the *module*
  that used it happened to call it safely. Safety lived in the caller's habits, not in the code that owned the
  rule. The fix moved the rule to where the data is owned — the use case, the entity, the database.
- **F2** was a wrong model of the business. The permission table in chapter 05 was written from the client's
  point of view ("finance manages billing") and nobody asked *whose* billing. An EOR's invoice to its client is
  the EOR's document. The fix was a few lines in the permission model and about fifty test call sites — the test changes
  were the expensive part, because the wrong assumption had been baked into how the tests acted.

Both were invisible to the 690 tests, because the tests were written from the same assumptions. That is the
argument for an independent reviewer: not that it is smarter, but that it does not share your assumptions.

## What the review confirmed as sound

Equally useful, and the reason the absence of other findings can be trusted. The reviewer traced and found
correct: both `IgnoreQueryFilters` uses (token-hash lookups); every query on the non-tenant `Membership`, `User`
and `Organization` entities; tenant pinning in the outbox dispatcher, the webhook sender and the People jobs; the
operations console; the cross-tenant write guard; people-manager scoping for workers, leave, expenses and
contractor invoices; payslip privacy; self-approval guards on leave, expenses, contractor invoices and documents;
payroll four-eyes; the bank-details reveal permission; contract signatures bound to a content hash; `Money`
rounding including yen; exactly-once inclusion of payroll inputs; payment idempotency keys; gap-free invoice
numbers; CSV formula escaping; and the webhook SSRF guard.

## Working with an agent on this

The reusable part is the brief. Its skeleton:

```markdown
Review <system> for real defects before release. Assume there are bugs. READ-ONLY.
Orient with <rules file> and <seams file>. Layout: <one line per project>.
Hunt, in priority order: <defect classes, each with where to look>.
For each finding: file:line, concrete scenario, severity, suggested fix.
Only report what you traced end to end; list doubts separately.
Finish with the areas you checked and found sound.
```

And the discipline afterwards: **re-verify every finding yourself before fixing it.** All six here were
confirmed by reading the cited lines (F2 turned out to be wider than reported — the FX table was the same flaw).
A reviewer's confidence is not evidence; the code is.

## Exercises

- **Junior:** Remove the email check from `InviteMember` and run `F1_a_worker_invitation_cannot_hijack…`. Read
  the failure message. Then put it back and explain why the unique index on `memberships` is still worth having
  when the use case already checks.
- **Mid-level:** Close the subdomain-CSRF gap from the triage table. Decide between requiring a custom header on
  cookie-authenticated API writes and requiring the antiforgery token; consider API-key clients, the Blazor
  pages and `fetch` from a future SPA. Write the test that fails today.
- **Mid-level:** Write the review brief for *your* codebase at work, using the skeleton above. Run it with an
  agent that has not seen your design documents. Compare its "found sound" list with what you believed was safe.
