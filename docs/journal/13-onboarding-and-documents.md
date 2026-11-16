# 13 — Onboarding and documents

*Entry dated 15–16 November 2026. Written by the People agent.*

> **You will learn:** how to reuse another module's use case and still keep one transaction; how to answer "what is this person waiting on?" from one function; how uploaded files are restricted to their owner and to compliance staff; and how to store a bank account number so that a database dump, the audit log and the screen never show it.
> **Code:** `src/Waypoint.Domain/People/Onboarding.cs`, `src/Waypoint.Application/People/Onboarding.cs`, `src/Waypoint.Application/People/DocumentsAndSelfService.cs`, `src/Waypoint.Infrastructure/People/PeopleAdapters.cs` (`DataProtectionSensitiveDataProtector`), pages `OnboardingPipeline`, `WorkerProfile`, `MyProfile`, `FieldErrorList`.

## The problem

Lukas has been hired on paper. Before his first day in Berlin, several things must be true: he has a login to the worker portal, his personal details are on file, payroll knows his bank account, his agreement is signed by both sides, and Waypoint holds an approved ID, tax number, proof of address and work authorization — the four uploads Germany's entry in the country catalogue requires.

Half of that is Lukas's work, half is HR's. Nobody should have to ask "where are we with Lukas?" in a chat. The onboarding page has to say it: *3 of 7 complete; waiting on HR to review the proof of address, and on the company to countersign.*

Two parts of this are sensitive. Identity documents must be readable by the worker and by compliance staff, and by nobody else. Bank details are the classic target of payroll fraud: change the account number, collect somebody's salary.

## Options we considered

### How does the worker get a login?

The foundation already has `InviteMember`: it creates a single-use, expiring invitation and emails a link. The brief said to use it with `OrgRole.Worker`.

The interesting part is the transaction. House rule 8 says one `SaveChangesAsync` per use case. `StartOnboarding` changes the worker, sends the contract, creates the checklist and the document requirements — and then calls `InviteMember`, which saves.

- **Call `InviteMember` first, then save our own changes.** Two commits. If the second fails, the worker has an invitation to an onboarding that does not exist.
- **Copy the invitation logic into People.** One commit, but two copies of security-sensitive code (token hashing, revoking older invitations).
- **Queue our changes, then call `InviteMember` last (chosen).** Use cases in one request share one scoped `DbContext`. When `InviteMember` calls `SaveChangesAsync`, it flushes *everything* tracked: its invitation and all of our rows, in one database transaction. Either all of it exists or none of it does.

This works because of how dependency-injection scopes work, which is subtle enough that the class comment says so. The email is sent by `InviteMember` after the commit, so a mail failure cannot undo the onboarding.

One more case: the person may **already** sign in to this organization — a staff member being put on payroll. Inviting them again would fail ("already a member"). `StartOnboarding` looks for a membership with the worker's email first; if one exists it links that login to the worker and sends no invitation.

### One checklist table for everything, or two kinds of rows?

The first design was one `ChecklistItem` per thing to do, including one per document. Then came the compliance screen (chapter 14): "show every missing or expiring document across the workforce, filtered and paged". Document tasks that vanish from attention when onboarding ends cannot answer that. A work permit matters for the whole engagement.

So there are two kinds of rows:

- `ChecklistItem` — the three standard tasks (personal details, bank details, sign the agreement). They are **system tracked**: nobody ticks them. The use case that saves bank details ticks "Add bank details" in the same transaction.
- `DocumentRequirement` — "this worker must hold a valid document of this type", one row per type, created from the country's list when onboarding starts and kept for as long as the worker is engaged.

The onboarding page and the compliance page read the same requirement rows. There is nothing to keep in sync, because there is only one copy.

Rejected: deriving everything at read time with no rows at all (the list would silently change if the catalogue changes, and HR could not waive or add a requirement for one person). HR needs both: a German citizen needs no work permit, so the requirement can be **waived with a reason**; a role may need a degree certificate, so one can be **added**.

### How to protect bank details?

"Sensitive" needs to become specific decisions:

| Question | Decision |
|---|---|
| Who may write them? | Only the worker. HR cannot type an account number for someone else. |
| What is stored? | Holder, bank, country, currency, last four characters in clear; account number and routing code **encrypted**. |
| Who sees what? | Worker and HR see `•••• 3000`. Roles with `payroll.manage` can reveal the full number, one worker at a time. |
| What is logged? | "X changed their bank details" and "Y viewed X's full bank details". Never the number. |
| What happens on change? | The worker and payroll staff are notified: an unexpected change is a fraud signal. |

For the encryption itself:

- **Plain text plus masking in the UI.** Rejected: a database backup, a support query or a log of SQL parameters shows every account.
- **Encrypt in PostgreSQL (`pgcrypto`).** The key would travel in SQL statements and the database could decrypt on its own. Rejected.
- **A payments provider's vault that returns a token.** The best answer: the number never touches our database. Needs a provider; out of reach here, and the right exercise for later.
- **ASP.NET Core Data Protection behind a port (chosen).** `ISensitiveDataProtector` in the application layer, an adapter in Infrastructure. Authenticated encryption, key rotation, and a *purpose string* so that a cookie's key can never decrypt a bank account. No new package: the framework already uses it for cookies and antiforgery tokens.

The honest limit: the key ring. In development it lives in the user profile. In production it must be stored somewhere shared, encrypted and backed up. Lose it and every stored account is unreadable. That is why `Unprotect` returns `null` instead of throwing, and the reveal use case answers "ask the worker to enter them again".

## What we built and in what order

1. Domain rows and `DocumentTypes` (which types exist, which need an expiry date).
2. **`OnboardingReader.BuildAsync`** — the one function that computes progress and blockers. It takes a list of workers and runs four queries however many workers there are, so the pipeline page does not issue one query per row:

```csharp
waiting.AddRange(tasks.Where(t => t.IsRequired && t.Status != ChecklistStatus.Done).Select(t => t.Title));
waiting.AddRange(required.Where(r => r.Status is not (ComplianceStatus.Valid or ComplianceStatus.ExpiringSoon or ComplianceStatus.Waived))
    .Select(r => r.Status switch
    {
        ComplianceStatus.PendingReview => $"HR to review: {r.Label}",
        ComplianceStatus.Rejected => $"Upload again: {r.Label}",
        ComplianceStatus.Expired => $"Expired: {r.Label}",
        _ => $"Upload: {r.Label}",
    }));
```

   The pipeline, the profile, the worker's own page, the worker's dashboard **and the activation gate** all call it. "Ready to activate" on screen and "may be activated" in the use case cannot disagree, because they are the same list being empty.

3. `StartOnboarding`, `ActivateWorker`, `ResendWorkerInvitation`, `ManageRequirements`.
4. Uploads and review. A file goes through the foundation's `IFileStorage` with two arguments that decide who can ever download it:

```csharp
var file = await storage.SaveAsync(command.Content, command.FileName!, command.ContentType!,
    "worker_document", worker.Id, Permissions.ComplianceManage, ct);
```

   Owner worker = the person the document is about. Required permission = `compliance.manage`. `/files/{id}` answers 404 to everyone else, including finance and the worker's own manager.
5. Self-service: `/me/profile` with five tabs, each a plain form.
6. `ReviewWorkerDocument` with a four-eyes rule (**four-eyes** = a second person must approve): nobody reviews a document about themselves, even if their role could.

Activation re-checks everything on the server at the moment of the click. A button that was visible on a page loaded five minutes ago proves nothing.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| Onboarding half-created if the invite fails | One `SaveChanges` through the shared context | `OnboardingTests.Starting_onboarding_twice_is_refused_and_a_resent_invitation_replaces_the_old_link` (the checklist count stays 3), `ContractTests.Termination_is_for_withdrawn_offers_not_for_people_who_are_working` (a failed start leaves the worker in Draft) |
| Worker activated with missing documents | `ActivateWorker` calls the same reader as the page | `OnboardingTests.Activation_names_what_is_still_missing` |
| An `.exe` renamed to `.pdf` is uploaded | Allowed types in the use case + magic-number check in storage | `OnboardingTests.Uploads_are_validated_reviewed_and_a_rejection_reaches_the_worker` |
| A failed upload leaves an orphan row | Validation runs before storage; storage deletes its file on error | same test (`StoredFile` count is 0) |
| A colleague or finance downloads a passport | File owner + required permission | `OnboardingTests.Only_the_owner_and_compliance_staff_can_download_a_document` |
| HR approves their own document | `currentUser.WorkerId == document.WorkerId` → forbidden | `OnboardingTests.Approving_a_work_permit_needs_an_expiry_date_and_nobody_reviews_their_own_documents` |
| Account number readable in the database, the page, the API or the audit log | Encryption + mask + no values in audit | `OnboardingTests.Bank_details_are_encrypted_masked_restricted_and_never_audited` |
| A mistyped IBAN | ISO 13616 mod-97 checksum | `BankAccountRulesTests.A_mistyped_iban_is_caught` |
| An old invitation link still works after a resend | `InviteMember` revokes pending invitations | `OnboardingTests.Starting_onboarding_twice_is_refused_and_a_resent_invitation_replaces_the_old_link` |

## What actually went wrong while building it

**"Please fix the highlighted fields" with nothing highlighted.** This is the defect the first integration run found, three times. The documents tab has compact row forms: a date and an Approve button, a reason and a Reject button, a file and an Upload button. They have no room for the kit's `<Field>` wrapper, which is what shows a message next to an input. So when HR rejected a document without a reason, the banner appeared — and the actual message ("Reason is required") was nowhere on the page. The use case was right; the page hid its answer.

The tests caught it because they assert on the specific message, not on "some error appeared". The fix is a small `FieldErrorList` component that lists the messages under the banner, used only when a row form failed (so that forms with proper `<Field>`s do not show each message twice). I would not have found this by reading my own page: I knew what the error was supposed to be.

**The pipeline hid its most important blocker.** The "waiting on" cell showed the first four items and "and 1 more". With four documents in review, the fifth item — "Company to countersign the agreement", the only one that is HR's own job — was the one cut off. Found while writing the journey test and predicting what the page would say. The cell now shows six.

**A debugging detour that was the tool's fault.** During the manual run, searching the directory for "aiko" returned nothing, and for a few minutes it looked like the search was broken. It was my smoke script: it built the cookie file name with `echo … | tr`, the newline became a trailing underscore, and I was reading a cookie jar that did not exist, so every request was an anonymous redirect. When a check fails, check the checker.

**Not verified in a browser.** The pages were exercised over HTTP as every persona, and the HTML was checked for unwrapped tables, inline styles and hard-coded colours. The browser automation tool was not connected, so 375-pixel layout and dark mode were **not** looked at with eyes. One overflow was found by reasoning (a 64-character hash in a hint) and fixed; there may be others.

## Working with an agent on this

The brief was specific where it mattered: "Bank details are sensitive: store only what is needed, mask in the UI, restrict who can read them, and never write them to audit data or logs." Four clauses, four testable properties, and the test for them is the longest in the module. Compare that with a brief that says "handle bank details securely": an agent would have to guess what you would have accepted.

What the agent had to be told by the codebase rather than the brief: only the page component may call use cases, one after another. `WorkerProfile` loads up to three use cases per tab, strictly in sequence, and passes data down to `TaskList` as parameters.

A prompt worth reusing:

> For this sensitive field, list every place its value could appear — database column, API response, HTML (including a form re-rendered after a validation error), audit data, logs, notifications, exports — and write one assertion per place that it is absent or masked.

## Exercises

- **Junior:** Workers cannot see *why* a requirement exists. Add the country name to the help text ("Required for employment in Germany") on `/me/profile?tab=documents`. Done when a contractor in Spain and an employee in Germany each see their own country, and no use case signature changed.
- **Mid-level:** Uploaded bytes are written to disk before the database commit. If `SaveChanges` then fails, the file is orphaned. Design the clean-up: a sweep that deletes files with no `StoredFile` row, or a two-phase "pending → committed" flag? Watch out for deleting a file whose transaction is still open, and for the same problem in reverse (row committed, file missing).
