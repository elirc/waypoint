# 12 — The hire flow and contracts

*Entry dated 15–16 November 2026. Written by the People agent.*

> **You will learn:** how to build a multi-step form on a server-rendered site so that a half-finished hire survives closing the browser; how to validate contract terms against country law in one place; how a state machine with two version numbers models "amended but not yet signed"; and what an electronic signature has to record to be worth anything.
> **Code:** `src/Waypoint.Domain/People/Hiring.cs`, `src/Waypoint.Domain/People/Contract.cs`, `src/Waypoint.Application/People/Hiring.cs`, `src/Waypoint.Application/People/Contracts.cs`, `src/Waypoint.Infrastructure/People/PeopleAdapters.cs` (`TemplateContractRenderer`), pages `HireStart`, `HireWizard`, `ContractsList`, `ContractDetail`, `MyProfile`.

## The problem

Hannah in HR hires Lukas Weber in Germany. She needs to enter who he is, what he earns, when he starts and the terms of his agreement. Three of those terms are limited by German law in our catalogue: probation may be at most 180 days, notice at least 28 days, paid leave at least 20 days a year. If Hannah types 7 days of notice, the system must say no **before** an agreement is generated, not after Lukas has signed it.

Then the agreement itself. It is written from the hire data, sent to Lukas, signed by him, countersigned by the company. A year later he is promoted. The agreement changes, and he must sign the new text. Between the promotion and his signature, *which terms apply?*

## Options we considered

### Where does a half-finished wizard live?

The site is server-rendered (static SSR): each step is a normal page and a normal form post. There is no JavaScript state to lean on.

- **Hidden fields carried from step to step.** No storage needed. Rejected: close the tab and everything is gone, and every step must re-validate fields it cannot show errors for.
- **Session or cookie.** Survives navigation, not a change of device, and a colleague cannot pick the hire up. It also grows: a scope-of-work paragraph does not belong in a cookie.
- **A `HireDraft` row (chosen).** Each step saves a few columns and moves `ReachedStep` forward. The draft is listed on `/hire` with "Resume". Any HR colleague in the organization can continue it. The cost is a table and some abandoned rows; "Discard" exists for those.

Every column of `HireDraft` is nullable, because a draft is incomplete by definition. That is also why it stores `decimal? CompensationAmount` and `string? CompensationCurrency` instead of a `Money`: the house rule forbids a nullable `Money`, and a draft can have an amount before it has a currency.

### Validate per step, or at the end?

Both, and it is the same code. `HireRules` holds four small validators. A step runs its own. `HiringService.CreateAsync` runs **all four again** when the draft becomes a worker, because a draft saved last week may no longer be valid: the start date may now be in the past, or the email may have been taken by another hire.

Rejected: validating only in the page. The API's `POST /api/v1/workers` would then accept terms the wizard refuses. One rule, two front doors, zero copies.

### How to model "amended, waiting for signature"?

- **One status, one version.** After an amendment the contract is "awaiting signature" and that is all we know. Rejected: it cannot answer "what is in force right now?", which is the only question that matters in a dispute.
- **A new `Contract` row per amendment.** Each row is simple. But "the worker's agreement" becomes a query (latest non-terminated?), and the one-contract-per-worker unique index, which protects against double hires, is lost.
- **One contract, two version numbers (chosen).** `CurrentVersion` is the newest text. `ActiveVersion` is the newest text **both** parties signed. Normally they are equal. After an amendment they differ, and the old terms stay in force until both signatures are on the new text.

```csharp
public int Amend(ContractTerms terms, DateTimeOffset now)
{
    Guard.Against(Status == ContractStatus.Terminated, "invalid_transition", "A terminated contract cannot be amended.");
    ApplyTerms(terms);
    CurrentVersion++;
    WorkerSignedAt = null;
    if (Status != ContractStatus.Draft)
    {
        Status = ContractStatus.AwaitingSignature;   // a signature covers exactly one text, and that text changed
        SentAt = now;
    }

    Raise(new ContractAmended(Id, WorkerId, CurrentVersion));
    return CurrentVersion;
}
```

`ActiveVersion` is not touched. Only `Countersign` moves it.

### What is an "e-signature" here?

A signature has to prove four things. **Intent**: the person meant to agree. **Identity**: it was this person. **Integrity**: this is the text they agreed to. **Context**: when and from where.

What we store, in an immutable `ContractSignature` row:

| Proves | Stored |
|---|---|
| Intent | A ticked "I have read and agree" box (required) and their full name, typed |
| Identity | The id of the authenticated login that submitted the form |
| Integrity | The SHA-256 hash of the exact text of the version |
| Context | UTC timestamp, IP address, browser user agent |

The hash matters most. The sign form carries the hash of the text the signer was shown as a hidden field. If HR amends the agreement while the worker still has the old page open, the worker's submit carries the old hash, and the domain refuses:

```csharp
Guard.Against(!string.Equals(presentedHash, version.ContentHash, StringComparison.Ordinal),
    "document_changed", "The contract changed after you opened it. Reload the page and read the current version before signing.");
```

**What a real integration would add.** A provider such as a qualified e-signature service adds things we cannot produce ourselves: a second identity check (a code sent by SMS, or a government e-ID), a tamper-evident sealed PDF with a certificate chain, a trusted timestamp from an independent authority, a signed audit trail held by a third party, and legal validity per country (some countries require a "qualified" signature or wet ink for employment contracts). Our rows would still exist; they would hold the provider's envelope id and the sealed document's hash. Rejected for this build because it needs an external account, webhooks and a callback flow, none of which can be verified here.

Also rejected: signing through the API. An API key is a machine. `CountersignContract` calls `RequireUserId()`, and the sign endpoints are not mapped at all.

### Where does the text come from?

`IContractRenderer` is a port in the application layer; `TemplateContractRenderer` in Infrastructure implements it with two plain-text templates. The body uses one convention: a line starting with `# ` is a heading.

Rejected: HTML bodies. They would need sanitising on the way in and trust on the way out. Plain text means a job title of `<script>` is printed as those eight characters, and the text that is hashed is exactly the text on screen. Rejected: generating a PDF. There is no PDF library in the allowed packages; the page has a print stylesheet instead, and that is listed as a gap.

## What we built and in what order

1. `ContractTermsPolicy` and its tests. The loop test "the statutory defaults are valid in every country" caught nothing, which is the point of having it before the wizard pre-fills those defaults.
2. `HireDraft` with one subtle method: changing type or country **resets** compensation and terms, because currency and statutory limits depend on them. Stale values would be wrong, not merely old.
3. `Contract`, `ContractVersion`, `ContractSignature` and the state-machine tests.
4. `HiringService` — the single code path that turns data into a `Worker` (Draft), a draft `Contract` with version 1, and the first row of pay history. The wizard's `CompleteHire` and the API's `HireWorker` both call it.
5. `ContractIssuer` — renders a version inside the *caller's* unit of work, so "change the worker" and "issue the matching text" commit together.
6. Pages. The wizard is one page, `/hire/{id}?step=n`. A step can be opened only if `n <= ReachedStep`; anything else falls back to the furthest step.

Completing a draft twice must not create two workers. Three layers: the use case checks `draft.Status`; the draft row has a concurrency token, so the second of two simultaneous saves fails; and `workers(organization_id, email)` is unique.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| Terms below the legal minimum | `ContractTermsPolicy` in wizard, API and amendments | `HireTests.Terms_are_checked_against_the_countrys_statutory_limits`, `ContractTests.Amendments_are_validated_and_must_change_something` |
| A contractor is given paid leave (looks like disguised employment) | Policy refuses leave/probation for contractors | `Contractors_get_no_probation_or_leave_and_must_have_a_scope` |
| Double submit creates two hires | Status check + row version + unique email | `HireTests.Completing_a_draft_twice_creates_one_worker` |
| Worker signs a text that has changed | Hash in the form must equal the current version's hash | `ContractTests.Signing_needs_consent_the_right_name_and_the_current_text` |
| Somebody else signs for the worker | Contract is loaded by `Id AND WorkerId == caller's worker`; the id never comes from the form | `ContractTests.A_worker_never_sees_a_draft_and_never_another_workers_agreement` |
| Amendment silently replaces signed terms | `ActiveVersion` only moves on countersign | `ContractTests.An_amendment_to_an_active_agreement_keeps_the_old_version_in_force_until_both_sign_again` |
| Line endings differ between Windows and Linux, so the hash differs | Renderer normalises to `\n` | `ContractRendererTests.Employment_agreement_states_the_money_and_the_negotiated_terms` |
| A working person's agreement is "terminated" by one click | `TerminateContract` refuses for Active/Offboarding workers | `ContractTests.Termination_is_for_withdrawn_offers_not_for_people_who_are_working` |

## What actually went wrong while building it

**The first integration run was 52 of 56.** One failure was my own test: it expected exactly one `worker.created` event and forgot that the test's own setup had created a manager. Three failures were one real defect, described in chapter 13.

**A test I had to rewrite before it ran.** I wrote "change compensation effective today for a freshly activated hire" and, reading it back, saw it could not pass: the helper hires people with a start date 30 days ahead, and the use case (correctly) refuses a pay change that takes effect before the start date. The test was wrong about the business, and reading it against the rule showed that before the compiler or the database had a chance to. The helper got a `startDate` parameter.

**A helper that would have posted a field twice.** The test helper for signing read the content hash from the page and added it to the posted fields. But the generic form helper already carries every hidden field over, as a browser does. The hash would have been sent twice. Caught by reading the helper it called.

**No "withdrawn" state for a worker.** If an offer is withdrawn, the agreement can be terminated, but the worker stays in Draft or Onboarding forever: the foundation's `Worker` has no transition from there to Ended, and adding a status value would change an enum that two other modules switch on. This is a real gap, reported in the handoff, not papered over.

**Raises are not blocked on signature.** A pay change issues an amendment *and* takes effect on its date whether or not the worker has signed. That is right for a raise and wrong for a pay cut, which needs consent first. The rule "decreases wait for signature" is not built.

## Working with an agent on this

The brief's sentence "explain in the journal what a real integration would add" told the agent that a typed-name signature was the intended scope, and stopped it from either faking a provider or refusing to build signing at all. Naming the boundary of a feature is as useful as naming the feature.

What needed to be explicit and was not: which party signs first, and whether amendments keep the old terms in force. Both are decisions in this chapter, with their rejected alternatives, so integration can overrule them knowingly.

Verified by: state-machine unit tests; integration tests that sign as a real invited worker through `/me/profile`; and, in the running demo, signing Aiko's amended agreement as Aiko (wrong name refused, missing tick refused, correct name accepted) and countersigning as the owner.

A prompt worth reusing:

> List every state this document can be in and, for each, answer: which text is legally in force, who must act next, and what happens if the text changes right now.

## Exercises

- **Junior:** Add a "Download as text" link on the contract page that returns the version body as a `.txt` file through `IFileStorage` rules (or a new endpoint that calls `GetContract`). Done when a people manager gets 403/redirect and HR gets the exact body whose SHA-256 equals the fingerprint on the page.
- **Mid-level:** Make pay *decreases* wait for the worker's signature: the `CompensationChange` stays Scheduled until the amendment that announced it is countersigned, even if its date has passed. Watch out for: the daily job applying it anyway, the amendment being superseded by a second amendment, and what payroll should be told if the date passes unsigned.
