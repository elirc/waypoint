using System.Text;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Application.People;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;

namespace Waypoint.Infrastructure.People;

/// <summary>
/// Gives every People screen something realistic to show for the demo organization: signed agreements, an amendment
/// waiting for a signature, documents in every compliance state, a scheduled raise, an offboarding in progress,
/// saved quotes and a half-finished hire. Dates are relative to today so the demo never goes stale.
/// It drives the DOMAIN METHODS (not SQL), so seeded rows obey the same state machines as real ones.
/// </summary>
public sealed class PeopleDemoSeeder(IAppDb db, IContractRenderer renderer, IFileStorage storage, ISensitiveDataProtector protector, IAuditLog audit, TimeProvider clock) : IDemoSeeder
{
    private static readonly byte[] SamplePdf = Encoding.ASCII.GetBytes(
        "%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj\n" +
        "3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 300 144]>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n");

    private DemoSeedContext _context = null!;
    private Organization _organization = null!;
    private DateOnly _today;
    private DateTimeOffset _now;

    public int Order => 100;

    public async Task SeedAsync(DemoSeedContext context, CancellationToken ct)
    {
        _context = context;
        _now = clock.GetUtcNow();
        _today = DateOnly.FromDateTime(_now.UtcDateTime);
        _organization = await db.Set<Organization>().FirstAsync(o => o.Id == context.OrganizationId, ct);

        var emily = await WorkerAsync("emily.clarke", ct);
        var lukas = await WorkerAsync("lukas.weber", ct);
        var aiko = await WorkerAsync("aiko.tanaka", ct);
        var priya = await WorkerAsync("priya.nair", ct);
        var james = await WorkerAsync("james.okoro", ct);
        var camille = await WorkerAsync("camille.laurent", ct);
        var sofia = await WorkerAsync("sofia.marin", ct);
        var mateo = await WorkerAsync("mateo.silva", ct);
        var grace = await WorkerAsync("grace.lim", ct);
        var daniel = await WorkerAsync("daniel.ortiz", ct);

        // ── Engaged workers: a fully signed agreement, personal and bank details, documents ──
        await EngagedAsync(emily, "+44 20 7946 0102", new DateOnly(1988, 5, 17), "British", "14 Canal Street, Manchester M1 3HE", "GB29NWBK60161331926819", "NWBKGB2L", "NatWest", ct,
            (DocumentTypes.WorkAuthorization, Doc.Approved, _today.AddDays(25)), (DocumentTypes.GovernmentId, Doc.Approved, new DateOnly(2031, 4, 30)));
        await EngagedAsync(lukas, "+49 30 901820", new DateOnly(1991, 11, 2), "German", "Kastanienallee 12, 10435 Berlin", "DE89370400440532013000", "COBADEFFXXX", "Commerzbank", ct,
            (DocumentTypes.WorkAuthorization, Doc.Waived, null), (DocumentTypes.GovernmentId, Doc.Approved, new DateOnly(2032, 8, 15)));
        await EngagedAsync(aiko, "+81 3 5550 1234", new DateOnly(1994, 2, 9), "Japanese", "2-11-3 Meguro, Meguro-ku, Tokyo 153-0063", "0012345678901", "0005", "MUFG Bank", ct,
            (DocumentTypes.WorkAuthorization, Doc.Expired, _today.AddDays(-15)), (DocumentTypes.GovernmentId, Doc.Approved, new DateOnly(2030, 1, 31)));
        await EngagedAsync(priya, "+91 80 5550 7788", new DateOnly(1996, 7, 21), "Indian", "221 Indiranagar 2nd Stage, Bengaluru 560038", "50100234567891", "HDFC0000123", "HDFC Bank", ct,
            (DocumentTypes.ProofOfAddress, Doc.Pending, null), (DocumentTypes.TaxId, Doc.Rejected, null));
        await EngagedAsync(james, "+234 1 555 0199", new DateOnly(1989, 9, 30), "Nigerian", "7 Admiralty Way, Lekki Phase 1, Lagos", "0123456789", "058", "GTBank", ct,
            (DocumentTypes.GovernmentId, Doc.Missing, null));
        await EngagedAsync(camille, "+33 1 55 50 12 12", new DateOnly(1992, 3, 4), "French", "18 rue Oberkampf, 75011 Paris", "FR1420041010050500013M02606", "PSSTFRPPPAR", "La Banque Postale", ct,
            (DocumentTypes.WorkAuthorization, Doc.Waived, null), (DocumentTypes.GovernmentId, Doc.Approved, _today.AddDays(48)));
        await EngagedAsync(sofia, "+34 91 555 0144", new DateOnly(1993, 12, 12), "Spanish", "Calle de Fuencarral 45, 28004 Madrid", "ES9121000418450200051332", "CAIXESBBXXX", "CaixaBank", ct,
            (DocumentTypes.WorkAuthorization, Doc.Waived, null));
        await EngagedAsync(mateo, "+55 11 5550 3321", new DateOnly(1990, 6, 6), "Brazilian", "Rua Augusta 1500, Sao Paulo, SP 01304-001", "000123456", "0001", "Banco do Brasil", ct,
            (DocumentTypes.TaxId, Doc.Pending, null));

        // ── Lukas: an applied raise, with the amendment signed by both sides (two contract versions to browse) ──
        if (lukas is not null)
        {
            var raise = CompensationChange.Record(lukas, new Money(90_000m, "EUR"), PayBasis.Annual, _today.AddDays(-45), "Annual review", _context.OwnerUserId, "Olivia Bennett", _now.AddDays(-50));
            db.Set<CompensationChange>().Add(raise);
            var contract = await ContractAsync(lukas, ct);
            raise.Apply(lukas, _today, _now.AddDays(-45));
            raise.LinkContractVersion(contract.Amend(contract.GetTerms(), _now.AddDays(-50)));
            var version = Version(contract, lukas, "Compensation changed to 90,000.00 EUR (per year)", null);
            Sign(contract, version, lukas, _now.AddDays(-48), _now.AddDays(-47));
            audit.Record("worker.compensation_changed", nameof(Worker), lukas.Id, "Changed Lukas Weber's compensation from 86,000.00 EUR to 90,000.00 EUR");
        }

        // ── Aiko: a raise scheduled for the future; its amendment is waiting for her signature (sign in as her to try it) ──
        if (aiko is not null)
        {
            var effective = new DateOnly(_today.Year + 1, 1, 1);
            var scheduled = CompensationChange.Record(aiko, new Money(9_800_000m, "JPY"), PayBasis.Annual, effective, "Promotion to Senior Product Designer", _context.OwnerUserId, "Olivia Bennett", _now.AddDays(-2));
            db.Set<CompensationChange>().Add(scheduled);
            var contract = await ContractAsync(aiko, ct);
            scheduled.LinkContractVersion(contract.Amend(contract.GetTerms(), _now.AddDays(-2)));
            Version(contract, aiko, $"Compensation changed to 9,800,000 JPY (per year) from {effective:yyyy-MM-dd}", (scheduled.New, PayBasis.Annual, effective));
            audit.Record("worker.compensation_changed", nameof(Worker), aiko.Id, $"Scheduled a change of Aiko Tanaka's compensation from 9,200,000 JPY to 9,800,000 JPY, effective {effective:yyyy-MM-dd}");
        }

        // ── Camille: resigned, working her notice ──
        if (camille is not null)
        {
            var contract = await ContractAsync(camille, ct);
            var request = new OffboardingRequest(camille.Type, OffboardingReason.Resignation, _today.AddDays(-10), _today.AddDays(contract.NoticePeriodDays - 10), camille.StartDate, contract.NoticePeriodDays, 30, contract.ProbationDays, false, "Moving to a role closer to family");
            var offboarding = OffboardingCase.Start(camille.OrganizationId, camille.Id, request, "Hannah Reyes");
            db.Set<OffboardingCase>().Add(offboarding);
            camille.BeginOffboarding(request.EndDate, offboarding.Summary());
            var order = 0;
            foreach (var (kind, title, required) in ChecklistKinds.Offboarding)
            {
                var item = ChecklistItem.Create(camille.OrganizationId, camille.Id, ChecklistPhase.Offboarding, offboarding.Id, kind, title, required, false, order += 10);
                if (kind == ChecklistKinds.Handover)
                {
                    item.Complete(_now.AddDays(-3), "Hannah Reyes");
                }

                db.Set<ChecklistItem>().Add(item);
            }

            audit.Record("worker.offboarding_started", nameof(Worker), camille.Id, $"Started offboarding Camille Laurent (resignation); last working day {request.EndDate:yyyy-MM-dd}");
        }

        // ── Grace: onboarding, invited but has not accepted yet. Daniel: a fresh hire still in draft. ──
        if (grace is not null)
        {
            var contract = Draft(grace);
            Version(contract, grace, "Initial agreement", null);
            contract.Send(_now.AddDays(-4));
            var order = 0;
            foreach (var (kind, title) in ChecklistKinds.Onboarding)
            {
                db.Set<ChecklistItem>().Add(ChecklistItem.Create(grace.OrganizationId, grace.Id, ChecklistPhase.Onboarding, null, kind, title, true, true, order += 10));
            }

            foreach (var type in DocumentTypes.RequiredFor(CountryCatalog.Find(grace.CountryCode)))
            {
                db.Set<DocumentRequirement>().Add(DocumentRequirement.Create(grace.OrganizationId, grace.Id, type));
            }

            // A pending invitation whose link nobody knows: use "Resend invitation" on the onboarding page to get a fresh one.
            db.Set<Invitation>().Add(Invitation.Create(grace.OrganizationId, grace.Email, grace.FullName, OrgRole.Worker, grace.Id, Tokens.Hash(Tokens.NewToken()), _context.OwnerUserId, _now.AddDays(-4)));
            db.Set<CompensationChange>().Add(CompensationChange.Initial(grace, grace.StartDate ?? _today, _context.OwnerUserId, "Olivia Bennett", _now.AddDays(-6)));
            audit.Record("worker.onboarding_started", nameof(Worker), grace.Id, "Started onboarding Grace Lim");
        }

        if (daniel is not null)
        {
            Version(Draft(daniel), daniel, "Initial agreement", null);
            db.Set<CompensationChange>().Add(CompensationChange.Initial(daniel, daniel.StartDate ?? _today, _context.OwnerUserId, "Olivia Bennett", _now.AddDays(-1)));
            audit.Record("worker.hired", nameof(Worker), daniel.Id, "Created Daniel Ortiz as an EOR employee in MX");
        }

        // ── Saved quotes and a half-finished hire ──
        foreach (var (label, country, gross) in new[] { ("Senior product designer, Tokyo", "JP", 8_500_000m), ("Backend engineer, Berlin", "DE", 78_000m), ("Support lead, Manila", "PH", 1_450_000m) })
        {
            var profile = CountryCatalog.Get(country);
            var estimate = EmploymentCostCalculator.Calculate(profile, gross, _organization.BillingCurrency, ReferenceFx.Rate(profile.Currency, _organization.BillingCurrency), FeeSchedule.MonthlyFee(WorkerType.EorEmployee, _organization.BillingCurrency));
            db.Set<Quote>().Add(Quote.Create(context.OrganizationId, label, estimate, ReferenceFx.AsOf, false, context.OwnerUserId, "Olivia Bennett"));
        }

        var draft = HireDraft.Start(context.OrganizationId, context.OwnerUserId, "Olivia Bennett");
        draft.SetBasics(WorkerType.EorEmployee, "NL");
        draft.SetPerson("Noah", "Bakker", "noah.bakker@acme.test", "Solutions Engineer", "Sales", emily?.Id);
        db.Set<HireDraft>().Add(draft);
    }

    private enum Doc
    {
        Approved,
        Pending,
        Rejected,
        Expired,
        Missing,
        Waived,
    }

    private async Task<Worker?> WorkerAsync(string emailPrefix, CancellationToken ct) =>
        _context.Ids.TryGetValue($"worker:{emailPrefix}@acme.test", out var id) ? await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == id, ct) : null;

    private async Task<Contract> ContractAsync(Worker worker, CancellationToken ct) =>
        db.Set<Contract>().Local.FirstOrDefault(c => c.WorkerId == worker.Id) ?? await db.Set<Contract>().FirstAsync(c => c.WorkerId == worker.Id, ct);

    private Contract Draft(Worker worker)
    {
        var kind = worker.Type == WorkerType.EorEmployee ? ContractKind.Employment : ContractKind.Contractor;
        var defaults = ContractTermsPolicy.Defaults(worker.Type, CountryCatalog.Find(worker.CountryCode));
        var contract = Contract.Draft(worker.OrganizationId, worker.Id, kind, defaults with { ScopeOfWork = kind == ContractKind.Contractor ? $"{worker.JobTitle} services for the {worker.Department ?? "product"} team, delivered remotely." : null });
        db.Set<Contract>().Add(contract);
        return contract;
    }

    private ContractVersion Version(Contract contract, Worker worker, string summary, (Money Amount, PayBasis Basis, DateOnly From)? compensation)
    {
        var rendered = renderer.Render(new ContractDocumentData(
            contract.Kind, contract.CurrentVersion, _organization.LegalName, _organization.Address, worker.FullName, worker.Email, worker.CountryCode, worker.JobTitle,
            compensation?.Amount ?? worker.Compensation, compensation?.Basis ?? worker.PayBasis, compensation?.From, worker.StartDate, contract.GetTerms()));
        var version = ContractVersion.Create(contract, contract.CurrentVersion, rendered.TemplateKey, rendered.Body, summary, "Olivia Bennett");
        db.Set<ContractVersion>().Add(version);
        return version;
    }

    private void Sign(Contract contract, ContractVersion version, Worker worker, DateTimeOffset workerSignedAt, DateTimeOffset countersignedAt)
    {
        contract.RecordWorkerSignature(workerSignedAt);
        // Demo workers without a portal login "signed on paper": the owner's id stands in as the recording user.
        db.Set<ContractSignature>().Add(ContractSignature.Create(version, SignerRole.Worker, worker.UserId ?? _context.OwnerUserId, worker.FullName, workerSignedAt, "203.0.113.24", "Demo seed", version.ContentHash));
        contract.Countersign(countersignedAt);
        db.Set<ContractSignature>().Add(ContractSignature.Create(version, SignerRole.Company, _context.OwnerUserId, "Olivia Bennett", countersignedAt, "198.51.100.7", "Demo seed", version.ContentHash));
    }

    private async Task EngagedAsync(Worker? worker, string phone, DateOnly dateOfBirth, string nationality, string address, string account, string routing, string bankName, CancellationToken ct, params (string Type, Doc State, DateOnly? ExpiresOn)[] special)
    {
        if (worker is null)
        {
            return;
        }

        var start = worker.StartDate ?? _today;
        var hiredAt = new DateTimeOffset(start.AddDays(-21).ToDateTime(new TimeOnly(9, 30)), TimeSpan.Zero);
        var contract = Draft(worker);
        var version = Version(contract, worker, "Initial agreement", null);
        contract.Send(hiredAt.AddDays(1));
        Sign(contract, version, worker, hiredAt.AddDays(3), hiredAt.AddDays(4));

        worker.UpdatePersonalDetails(phone, dateOfBirth, nationality, address, "Alex " + worker.LastName, phone, _today);
        var bank = BankDetails.Create(worker.OrganizationId, worker.Id);
        var normalized = BankAccountRules.Normalize(account);
        bank.Set(worker.FullName, bankName, worker.CountryCode, worker.Type == WorkerType.EorEmployee ? CountryCatalog.Get(worker.CountryCode).Currency : worker.Compensation.Currency, protector.Protect(normalized), protector.Protect(routing), BankAccountRules.Last4(normalized));
        db.Set<BankDetails>().Add(bank);
        db.Set<CompensationChange>().Add(CompensationChange.Initial(worker, start, _context.OwnerUserId, "Olivia Bennett", hiredAt));

        foreach (var type in DocumentTypes.RequiredFor(CountryCatalog.Find(worker.CountryCode)))
        {
            var requirement = DocumentRequirement.Create(worker.OrganizationId, worker.Id, type);
            db.Set<DocumentRequirement>().Add(requirement);
            var (_, state, expiresOn) = special.FirstOrDefault(s => s.Type == type, (type, Doc.Approved, type == DocumentTypes.WorkAuthorization ? _today.AddYears(2) : null));
            switch (state)
            {
                case Doc.Missing:
                    break;
                case Doc.Waived:
                    requirement.Waive($"{nationality} citizen: no work authorization needed");
                    break;
                case Doc.Pending:
                    await UploadAsync(requirement, worker, null, _now.AddDays(-1), ct);
                    break;
                case Doc.Rejected:
                    var rejected = await UploadAsync(requirement, worker, null, _now.AddDays(-6), ct);
                    rejected.Reject(_now.AddDays(-5), "Hannah Reyes", "The scan is cropped: the tax number is not fully visible.");
                    requirement.Reject(rejected.Id, "The scan is cropped: the tax number is not fully visible.");
                    break;
                case Doc.Expired:
                    // Approved a year ago with a date that has since passed: approval is dated in the past so the domain rule ("not already expired") holds.
                    var lapsed = await UploadAsync(requirement, worker, expiresOn, hiredAt.AddDays(5), ct);
                    lapsed.Approve(hiredAt.AddDays(6), "Hannah Reyes", expiresOn, DateOnly.FromDateTime(hiredAt.UtcDateTime));
                    requirement.Approve(lapsed.Id, expiresOn);
                    break;
                default:
                    var approved = await UploadAsync(requirement, worker, expiresOn, hiredAt.AddDays(5), ct);
                    approved.Approve(hiredAt.AddDays(6), "Hannah Reyes", expiresOn, DateOnly.FromDateTime(hiredAt.UtcDateTime));
                    requirement.Approve(approved.Id, expiresOn);
                    break;
            }
        }

        audit.Record("worker.hired", nameof(Worker), worker.Id, $"Created {worker.FullName} as {(worker.Type == WorkerType.EorEmployee ? "an EOR employee" : "a contractor")} in {worker.CountryCode}");
        audit.Record("contract.countersigned", nameof(Worker), worker.Id, "Countersigned agreement v1; it is now active");
        audit.Record("worker.activated", nameof(Worker), worker.Id, $"Activated {worker.FullName}; start date {start:yyyy-MM-dd}");
    }

    private async Task<WorkerDocument> UploadAsync(DocumentRequirement requirement, Worker worker, DateOnly? expiresOn, DateTimeOffset uploadedAt, CancellationToken ct)
    {
        using var content = new MemoryStream(SamplePdf);
        var file = await storage.SaveAsync(content, $"{requirement.DocumentType.Replace('_', '-')}-{worker.LastName.ToLowerInvariant()}.pdf", "application/pdf", "worker_document", worker.Id, Permissions.ComplianceManage, ct);
        var document = WorkerDocument.Create(requirement, file.Id, file.FileName, expiresOn, uploadedAt, worker.FullName);
        db.Set<WorkerDocument>().Add(document);
        requirement.Submit(document.Id);
        return document;
    }
}
