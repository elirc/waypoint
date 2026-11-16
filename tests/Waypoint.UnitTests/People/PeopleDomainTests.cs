using Waypoint.Application.People;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.People;

namespace Waypoint.UnitTests.People;

internal static class Make
{
    public static readonly DateOnly Today = new(2026, 11, 16);
    public static readonly DateTimeOffset Now = new(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);

    public static Worker Employee(string country = "DE", decimal salary = 60_000m, WorkerStatus status = WorkerStatus.Active, DateOnly? start = null)
    {
        var worker = Worker.Create(Guid.NewGuid(), WorkerType.EorEmployee, "Lukas", "Weber", "lukas@example.test", country, "Engineer",
            new Money(salary, CountryCatalog.Get(country).Currency), PayBasis.Annual, start ?? new DateOnly(2025, 1, 6));
        Advance(worker, status, start ?? new DateOnly(2025, 1, 6));
        return worker;
    }

    public static Worker Contractor(decimal rate = 4_800m, string currency = "EUR", PayBasis basis = PayBasis.Monthly)
    {
        var worker = Worker.Create(Guid.NewGuid(), WorkerType.Contractor, "Sofia", "Marin", "sofia@example.test", "ES", "Designer", new Money(rate, currency), basis, new DateOnly(2025, 5, 12));
        Advance(worker, WorkerStatus.Active, new DateOnly(2025, 5, 12));
        return worker;
    }

    public static Contract ContractFor(Worker worker, ContractTerms? terms = null) =>
        Domain.People.Contract.Draft(worker.OrganizationId, worker.Id, worker.Type == WorkerType.EorEmployee ? ContractKind.Employment : ContractKind.Contractor,
            terms ?? ContractTermsPolicy.Defaults(worker.Type, CountryCatalog.Find(worker.CountryCode)) with { ScopeOfWork = worker.Type == WorkerType.Contractor ? "Brand design" : null });

    private static void Advance(Worker worker, WorkerStatus status, DateOnly start)
    {
        if (status != WorkerStatus.Draft)
        {
            worker.StartOnboarding();
        }

        if (status is WorkerStatus.Active or WorkerStatus.Offboarding or WorkerStatus.Ended)
        {
            worker.Activate(start);
        }

        worker.ClearDomainEvents();
    }
}

public sealed class CostCalculatorTests
{
    [Fact]
    public void German_salary_is_priced_line_by_line_with_capped_contributions()
    {
        var germany = CountryCatalog.Get("DE");

        var estimate = EmploymentCostCalculator.Calculate(germany, 60_000m, "USD", 1.08m, new Money(599m, "USD"));

        Assert.Equal(new Money(13_290m, "EUR"), estimate.AnnualContributions); // 5,580 + 5,130 + 780 + 1,080 + 720
        Assert.Equal(new Money(73_290m, "EUR"), estimate.AnnualEmploymentCost);
        Assert.Equal(new Money(6_107.50m, "EUR"), estimate.MonthlyEmploymentCost);
        Assert.Equal(new Money(79_153.20m, "USD"), estimate.AnnualEmploymentCostBilling);
        Assert.Equal(new Money(6_596.10m, "USD"), estimate.MonthlyEmploymentCostBilling);
        Assert.Equal(new Money(7_195.10m, "USD"), estimate.TotalMonthlyBilling);
        Assert.Equal(new Money(86_341.20m, "USD"), estimate.TotalAnnualBilling);
    }

    [Fact]
    public void A_contribution_cap_limits_the_basis_not_the_rate()
    {
        var germany = CountryCatalog.Get("DE");

        var estimate = EmploymentCostCalculator.Calculate(germany, 200_000m, "EUR", 1m, Money.Zero("EUR"));

        // Pension is 9.3% of at most 96,600 — not of 200,000.
        Assert.Equal(new Money(8_983.80m, "EUR"), estimate.Contributions.Single(c => c.Code == "PENSION").Amount);
        // Accident insurance has no cap.
        Assert.Equal(new Money(2_400m, "EUR"), estimate.Contributions.Single(c => c.Code == "ACCIDENT").Amount);
    }

    [Fact]
    public void Yen_amounts_never_have_decimals_at_any_step()
    {
        var japan = CountryCatalog.Get("JP");

        var estimate = EmploymentCostCalculator.Calculate(japan, 9_200_000m, "USD", 0.0066m, new Money(599m, "USD"));

        Assert.Equal(new Money(1_312_180m, "JPY"), estimate.AnnualContributions);
        Assert.Equal(new Money(876_015m, "JPY"), estimate.MonthlyEmploymentCost);
        Assert.All(estimate.Contributions, line => Assert.Equal(decimal.Truncate(line.Amount.Amount), line.Amount.Amount));
        Assert.Equal(new Money(69_380.39m, "USD"), estimate.AnnualEmploymentCostBilling); // 10,512,180 × 0.0066 = 69,380.388
    }

    [Fact]
    public void Monthly_yen_figure_is_rounded_not_truncated()
    {
        var japan = CountryCatalog.Get("JP");

        var estimate = EmploymentCostCalculator.Calculate(japan, 5_000_000m, "JPY", 1m, Money.Zero("JPY"));

        // 5,000,000 + 457,500 + 250,000 + 45,000 + 15,000 + 18,000 = 5,785,500; / 12 = 482,125 exactly.
        Assert.Equal(new Money(482_125m, "JPY"), estimate.MonthlyEmploymentCost);
        Assert.Equal(estimate.AnnualEmploymentCost, estimate.AnnualEmploymentCostBilling); // same currency, rate 1: nothing changes
    }

    [Fact]
    public void A_usd_fee_shown_to_a_yen_client_is_whole_yen()
    {
        var fee = FeeSchedule.MonthlyFee(WorkerType.EorEmployee, "JPY");

        Assert.Equal("JPY", fee.Currency);
        Assert.Equal(decimal.Truncate(fee.Amount), fee.Amount);
        Assert.InRange(fee.Amount, 90_000m, 92_000m); // 599 / 0.0066
    }

    [Theory]
    [InlineData(0, 1.0)]
    [InlineData(-5, 1.0)]
    [InlineData(50_000, 0)]
    [InlineData(50_000, -1.2)]
    public void Nonsense_inputs_are_rejected(double salary, double rate)
    {
        var ex = Assert.Throws<DomainException>(() => EmploymentCostCalculator.Calculate(CountryCatalog.Get("DE"), (decimal)salary, "USD", (decimal)rate, new Money(599m, "USD")));

        Assert.Contains(ex.Code, new[] { "invalid_salary", "invalid_fx_rate" });
    }

    [Fact]
    public void The_fee_must_already_be_in_the_billing_currency()
    {
        var ex = Assert.Throws<DomainException>(() => EmploymentCostCalculator.Calculate(CountryCatalog.Get("DE"), 50_000m, "GBP", 0.85m, new Money(599m, "USD")));

        Assert.Equal("currency_mismatch", ex.Code);
    }

    [Fact]
    public void Reference_rates_are_identity_for_one_currency_and_keep_small_rates_precise()
    {
        Assert.Equal(1m, ReferenceFx.Rate("EUR", "EUR"));
        Assert.Equal(0.00065m, ReferenceFx.Rate("NGN", "USD")); // would be 0.0007 at four decimals: an 8% error
        Assert.InRange(ReferenceFx.Rate("EUR", "GBP") * ReferenceFx.Rate("GBP", "EUR"), 0.9999m, 1.0001m);
    }

    [Fact]
    public void Every_catalogue_country_can_be_priced_in_every_known_currency()
    {
        foreach (var country in CountryCatalog.All)
        {
            foreach (var currency in Currencies.All)
            {
                var estimate = EmploymentCostCalculator.Calculate(country, 1_000_000m, currency, ReferenceFx.Rate(country.Currency, currency), FeeSchedule.MonthlyFee(WorkerType.EorEmployee, currency));
                Assert.True(estimate.TotalAnnualBilling.Amount > 0m, $"{country.Code} in {currency}");
                Assert.Equal(estimate.TotalAnnualBilling.Rounded(), estimate.TotalAnnualBilling);
            }
        }
    }

    [Fact]
    public void A_saved_quote_is_a_snapshot_of_the_estimate()
    {
        var estimate = EmploymentCostCalculator.Calculate(CountryCatalog.Get("NG"), 21_600_000m, "USD", 0.00065m, new Money(599m, "USD"));

        var quote = Quote.Create(Guid.NewGuid(), "Customer success lead, Lagos", estimate, ReferenceFx.AsOf, false, Guid.NewGuid(), "Hannah Reyes");

        Assert.Equal(0.00065m, quote.FxRate);
        Assert.Equal(estimate.Contributions.Count, quote.Lines().Count);
        Assert.Equal(estimate.Contributions.Sum(c => c.Amount.Amount), quote.Lines().Sum(l => l.Amount));
        Assert.Equal(QuoteStatus.Open, quote.Status);
    }

    [Fact]
    public void Converting_a_quote_is_idempotent_and_a_converted_quote_cannot_be_archived()
    {
        var estimate = EmploymentCostCalculator.Calculate(CountryCatalog.Get("DE"), 60_000m, "EUR", 1m, Money.Zero("EUR"));
        var quote = Quote.Create(Guid.NewGuid(), "Engineer", estimate, ReferenceFx.AsOf, false, null, "system");
        var first = Guid.NewGuid();

        quote.MarkConverted(first);
        quote.MarkConverted(Guid.NewGuid());

        Assert.Equal(first, quote.ConvertedWorkerId);
        Assert.Equal("quote_converted", Assert.Throws<DomainException>(quote.Archive).Code);
    }
}

public sealed class ContractTermsPolicyTests
{
    [Fact]
    public void Statutory_defaults_are_valid_in_every_country()
    {
        foreach (var country in CountryCatalog.All)
        {
            var problems = ContractTermsPolicy.Validate(WorkerType.EorEmployee, country, ContractTermsPolicy.Defaults(WorkerType.EorEmployee, country));
            Assert.True(problems.Count == 0, $"{country.Code}: {string.Join("; ", problems.Select(p => p.Message))}");
        }
    }

    [Theory]
    [InlineData(181, 28, 20, "probationDays")] // Germany: probation is at most 180 days
    [InlineData(180, 27, 20, "noticePeriodDays")] // at least 28 days of notice
    [InlineData(180, 28, 19, "paidLeaveDays")] // at least 20 days of leave
    [InlineData(-1, 28, 20, "probationDays")]
    [InlineData(0, 181, 20, "noticePeriodDays")]
    [InlineData(0, 28, 61, "paidLeaveDays")]
    public void German_terms_outside_the_statutory_band_are_rejected(int probation, int notice, int leave, string field)
    {
        var problems = ContractTermsPolicy.Validate(WorkerType.EorEmployee, CountryCatalog.Get("DE"), new ContractTerms(probation, notice, leave, null));

        Assert.Equal(field, Assert.Single(problems).Field);
    }

    [Fact]
    public void The_exact_statutory_limits_are_accepted()
    {
        Assert.Empty(ContractTermsPolicy.Validate(WorkerType.EorEmployee, CountryCatalog.Get("DE"), new ContractTerms(180, 28, 20, null)));
        Assert.Empty(ContractTermsPolicy.Validate(WorkerType.EorEmployee, CountryCatalog.Get("US"), new ContractTerms(0, 0, 0, null)));
    }

    [Fact]
    public void Contractors_get_no_probation_or_leave_and_must_have_a_scope()
    {
        var problems = ContractTermsPolicy.Validate(WorkerType.Contractor, null, new ContractTerms(30, 120, 10, " "));

        Assert.Equal(new[] { "noticePeriodDays", "paidLeaveDays", "probationDays", "scopeOfWork" }, problems.Select(p => p.Field).Order(StringComparer.Ordinal));
        Assert.Empty(ContractTermsPolicy.Validate(WorkerType.Contractor, null, new ContractTerms(0, 14, 0, "Brand design")));
    }

    [Fact]
    public void An_employee_without_a_supported_country_cannot_be_validated()
    {
        Assert.Equal("countryCode", Assert.Single(ContractTermsPolicy.Validate(WorkerType.EorEmployee, null, new ContractTerms(0, 30, 20, null))).Field);
    }
}

public sealed class HireDraftTests
{
    [Fact]
    public void Steps_unlock_in_order_and_remember_the_furthest_reached()
    {
        var draft = HireDraft.Start(Guid.NewGuid(), Guid.NewGuid(), "Hannah Reyes");
        Assert.Equal(1, draft.ReachedStep);

        draft.SetBasics(WorkerType.EorEmployee, "jp");
        draft.SetPerson("Aiko", "Tanaka", " Aiko@Example.test ", "Designer", null, null);

        Assert.Equal(3, draft.ReachedStep);
        Assert.Equal("JP", draft.CountryCode);
        Assert.Equal("aiko@example.test", draft.Email);
        Assert.Equal("JPY", draft.CompensationCurrency);
        Assert.Equal(30, draft.NoticePeriodDays); // statutory default pre-filled
    }

    [Fact]
    public void Changing_the_country_resets_everything_that_depended_on_it()
    {
        var draft = HireDraft.Start(Guid.NewGuid(), Guid.NewGuid(), "Hannah Reyes");
        draft.SetBasics(WorkerType.EorEmployee, "DE");
        draft.SetPerson("Lukas", "Weber", "l@example.test", "Engineer", null, null);
        draft.SetCompensation(60_000m, "EUR", PayBasis.Annual, new DateOnly(2027, 1, 4));
        draft.SetTerms(new ContractTerms(180, 60, 30, null));

        draft.SetBasics(WorkerType.EorEmployee, "GB");

        Assert.Null(draft.CompensationAmount);
        Assert.Equal("GBP", draft.CompensationCurrency);
        Assert.Equal(28, draft.PaidLeaveDays);
        Assert.Equal(2, draft.ReachedStep); // the person step is still valid, compensation must be re-entered
        Assert.Equal("Lukas", draft.FirstName);
    }

    [Fact]
    public void Saving_the_same_basics_again_keeps_later_steps()
    {
        var draft = HireDraft.Start(Guid.NewGuid(), Guid.NewGuid(), "Hannah Reyes");
        draft.SetBasics(WorkerType.EorEmployee, "DE");
        draft.SetPerson("Lukas", "Weber", "l@example.test", "Engineer", null, null);
        draft.SetCompensation(60_000m, "EUR", PayBasis.Annual, new DateOnly(2027, 1, 4));

        draft.SetBasics(WorkerType.EorEmployee, "DE");

        Assert.Equal(60_000m, draft.CompensationAmount);
        Assert.Equal(4, draft.ReachedStep);
    }

    [Fact]
    public void A_completed_or_discarded_draft_is_frozen()
    {
        var done = HireDraft.Start(Guid.NewGuid(), Guid.NewGuid(), "Hannah Reyes");
        done.MarkCompleted(Guid.NewGuid());
        var discarded = HireDraft.Start(Guid.NewGuid(), Guid.NewGuid(), "Hannah Reyes");
        discarded.Discard();

        Assert.Equal("draft_closed", Assert.Throws<DomainException>(() => done.SetBasics(WorkerType.Contractor, "ES")).Code);
        Assert.Equal("draft_closed", Assert.Throws<DomainException>(() => done.MarkCompleted(Guid.NewGuid())).Code);
        Assert.Equal("draft_closed", Assert.Throws<DomainException>(discarded.Discard).Code);
    }
}

public sealed class ContractTests
{
    [Fact]
    public void Happy_path_goes_draft_sent_signed_active_and_raises_an_event_at_each_step()
    {
        var contract = Make.ContractFor(Make.Employee());

        contract.Send(Make.Now);
        contract.RecordWorkerSignature(Make.Now.AddHours(2));
        contract.Countersign(Make.Now.AddHours(3));

        Assert.Equal(ContractStatus.Active, contract.Status);
        Assert.Equal(1, contract.ActiveVersion);
        Assert.True(contract.IsInForce());
        Assert.Equal(new[] { "contract.sent", "contract.signed", "contract.activated" }, contract.DomainEvents.Select(e => e.EventType));
    }

    [Fact]
    public void Steps_cannot_be_skipped_or_repeated()
    {
        var contract = Make.ContractFor(Make.Employee());

        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => contract.RecordWorkerSignature(Make.Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => contract.Countersign(Make.Now)).Code);
        contract.Send(Make.Now);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => contract.Send(Make.Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => contract.Countersign(Make.Now)).Code);
        contract.RecordWorkerSignature(Make.Now);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => contract.RecordWorkerSignature(Make.Now)).Code);
    }

    [Fact]
    public void Amending_an_active_contract_needs_new_signatures_while_the_old_version_stays_in_force()
    {
        var contract = Make.ContractFor(Make.Employee());
        contract.Send(Make.Now);
        contract.RecordWorkerSignature(Make.Now);
        contract.Countersign(Make.Now);

        var version = contract.Amend(contract.GetTerms() with { PaidLeaveDays = 25 }, Make.Now.AddDays(30));

        Assert.Equal(2, version);
        Assert.Equal(ContractStatus.AwaitingSignature, contract.Status);
        Assert.Equal(1, contract.ActiveVersion);
        Assert.True(contract.IsInForce());
        Assert.False(contract.IsSignedByWorker());
        Assert.Null(contract.WorkerSignedAt);

        contract.RecordWorkerSignature(Make.Now.AddDays(31));
        contract.Countersign(Make.Now.AddDays(32));
        Assert.Equal(2, contract.ActiveVersion);
    }

    [Fact]
    public void Amending_a_draft_keeps_it_a_draft_and_amending_a_sent_contract_voids_the_pending_signature()
    {
        var draft = Make.ContractFor(Make.Employee());
        draft.Amend(draft.GetTerms(), Make.Now);
        Assert.Equal(ContractStatus.Draft, draft.Status);
        Assert.Equal(2, draft.CurrentVersion);

        var signedByWorker = Make.ContractFor(Make.Employee());
        signedByWorker.Send(Make.Now);
        signedByWorker.RecordWorkerSignature(Make.Now);
        signedByWorker.Amend(signedByWorker.GetTerms(), Make.Now);
        Assert.Equal(ContractStatus.AwaitingSignature, signedByWorker.Status);
        Assert.Equal(0, signedByWorker.ActiveVersion);
    }

    [Fact]
    public void A_terminated_contract_is_final()
    {
        var contract = Make.ContractFor(Make.Employee());
        contract.Terminate(Make.Now, "Offer withdrawn");

        Assert.False(contract.IsInForce());
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => contract.Terminate(Make.Now, "again")).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => contract.Amend(contract.GetTerms(), Make.Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => contract.Send(Make.Now)).Code);
    }

    [Fact]
    public void A_signature_binds_to_the_exact_text_through_its_hash()
    {
        var contract = Make.ContractFor(Make.Employee());
        var version = ContractVersion.Create(contract, 1, "employment-v1", "# Agreement\n\nSalary 60,000 EUR", "Initial agreement", "Hannah Reyes");
        var tampered = ContractVersion.Hash("# Agreement\n\nSalary 66,000 EUR");

        var signature = ContractSignature.Create(version, SignerRole.Worker, Guid.NewGuid(), "Lukas Weber", Make.Now, "203.0.113.9", "test", version.ContentHash);

        Assert.Equal(64, version.ContentHash.Length);
        Assert.Equal(version.ContentHash, signature.ContentHash);
        Assert.NotEqual(version.ContentHash, tampered);
        Assert.Equal("document_changed", Assert.Throws<DomainException>(() => ContractSignature.Create(version, SignerRole.Worker, Guid.NewGuid(), "Lukas Weber", Make.Now, null, null, tampered)).Code);
        Assert.Equal("document_changed", Assert.Throws<DomainException>(() => ContractSignature.Create(version, SignerRole.Worker, Guid.NewGuid(), "Lukas Weber", Make.Now, null, null, null)).Code);
    }

    [Theory]
    [InlineData("Lukas Weber", true)]
    [InlineData("  lukas   WEBER ", true)]
    [InlineData("Lukas", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("Lukas Webber", false)]
    public void A_typed_signature_must_be_the_signers_name(string? typed, bool expected)
    {
        Assert.Equal(expected, ContractSignature.NameMatches(typed, "Lukas Weber"));
    }
}

public sealed class ContractRendererTests
{
    private static readonly TemplateContractRenderer Renderer = new();

    private static ContractDocumentData Data(Worker worker, ContractTerms terms, DateOnly? effective = null) => new(
        worker.Type == WorkerType.EorEmployee ? ContractKind.Employment : ContractKind.Contractor, 1, "Acme Robotics, Inc.", "500 Howard Street",
        worker.FullName, worker.Email, worker.CountryCode, worker.JobTitle, worker.Compensation, worker.PayBasis, effective, worker.StartDate, terms);

    [Fact]
    public void Employment_agreement_states_the_money_and_the_negotiated_terms()
    {
        var worker = Make.Employee("ES", 42_000m);

        var rendered = Renderer.Render(Data(worker, new ContractTerms(90, 30, 24, null)));

        Assert.Equal(TemplateContractRenderer.EmploymentTemplate, rendered.TemplateKey);
        Assert.Contains("42,000.00 EUR", rendered.Body);
        Assert.Contains("24 days of paid annual leave", rendered.Body);
        Assert.Contains("first 90 days", rendered.Body);
        Assert.Contains("30 days of written notice", rendered.Body);
        Assert.Contains("paid in 14 instalments", rendered.Body); // Spain
        Assert.Contains("6 January 2025", rendered.Body);
        Assert.DoesNotContain('\r', rendered.Body); // one line-ending everywhere, or the hash would differ between Windows and Linux
    }

    [Fact]
    public void A_scheduled_pay_change_prints_its_effective_date()
    {
        var rendered = Renderer.Render(Data(Make.Employee("JP", 9_800_000m), new ContractTerms(0, 30, 10, null), new DateOnly(2027, 1, 1)));

        Assert.Contains("9,800,000 JPY with effect from 1 January 2027", rendered.Body);
        Assert.Contains("There is no probation period.", rendered.Body);
    }

    [Fact]
    public void Contractor_agreement_promises_no_employment_benefits_and_prints_the_scope()
    {
        var rendered = Renderer.Render(Data(Make.Contractor(55m, "USD", PayBasis.Hourly), new ContractTerms(0, 14, 0, "Brand identity for the 2027 launch")));

        Assert.Equal(TemplateContractRenderer.ContractorTemplate, rendered.TemplateKey);
        Assert.Contains("55.00 USD per hour worked", rendered.Body);
        Assert.Contains("Brand identity for the 2027 launch", rendered.Body);
        Assert.Contains("No paid leave", rendered.Body);
        Assert.DoesNotContain("probation", rendered.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_same_data_always_renders_the_same_text()
    {
        var worker = Make.Employee();
        var terms = new ContractTerms(180, 28, 20, null);

        Assert.Equal(ContractVersion.Hash(Renderer.Render(Data(worker, terms)).Body), ContractVersion.Hash(Renderer.Render(Data(worker, terms)).Body));
    }
}

public sealed class DocumentRequirementTests
{
    private static DocumentRequirement Requirement(string type = DocumentTypes.WorkAuthorization) => DocumentRequirement.Create(Guid.NewGuid(), Guid.NewGuid(), type);

    private static WorkerDocument Upload(DocumentRequirement requirement, DateOnly? expiresOn = null)
    {
        var document = WorkerDocument.Create(requirement, Guid.NewGuid(), "permit.pdf", expiresOn, Make.Now, "Aiko Tanaka");
        requirement.Submit(document.Id);
        return document;
    }

    private static DocumentRequirement Approved(DateOnly? expiresOn)
    {
        var requirement = Requirement(DocumentTypes.GovernmentId);
        var document = Upload(requirement, expiresOn);
        requirement.Approve(document.Id, expiresOn);
        return requirement;
    }

    [Fact]
    public void Status_follows_the_review_before_anything_is_approved()
    {
        var requirement = Requirement();
        Assert.Equal(ComplianceStatus.Missing, requirement.Evaluate(Make.Today));

        var document = Upload(requirement, Make.Today.AddYears(1));
        Assert.Equal(ComplianceStatus.PendingReview, requirement.Evaluate(Make.Today));

        requirement.Reject(document.Id, "Blurry");
        Assert.Equal(ComplianceStatus.Rejected, requirement.Evaluate(Make.Today));
        Assert.False(requirement.IsSatisfied(Make.Today));
    }

    [Theory]
    [InlineData(61, ComplianceStatus.Valid)]
    [InlineData(60, ComplianceStatus.ExpiringSoon)] // the warning window is inclusive
    [InlineData(1, ComplianceStatus.ExpiringSoon)]
    [InlineData(0, ComplianceStatus.ExpiringSoon)] // a document is valid THROUGH its expiry date
    [InlineData(-1, ComplianceStatus.Expired)]
    public void Expiry_boundaries(int daysFromToday, ComplianceStatus expected)
    {
        var requirement = Approved(Make.Today.AddDays(daysFromToday));

        Assert.Equal(expected, requirement.Evaluate(Make.Today));
        Assert.Equal(expected != ComplianceStatus.Expired, requirement.IsSatisfied(Make.Today));
    }

    [Fact]
    public void A_document_without_an_expiry_date_stays_valid()
    {
        Assert.Equal(ComplianceStatus.Valid, Approved(null).Evaluate(Make.Today.AddYears(30)));
    }

    [Fact]
    public void A_valid_document_wins_over_its_replacement_until_it_expires()
    {
        var requirement = Approved(Make.Today.AddDays(10));
        var replacement = Upload(requirement, Make.Today.AddYears(2));

        Assert.Equal(ComplianceStatus.ExpiringSoon, requirement.Evaluate(Make.Today)); // old one still valid
        Assert.Equal(ComplianceStatus.PendingReview, requirement.Evaluate(Make.Today.AddDays(11))); // old one expired, new one in review

        requirement.Reject(replacement.Id, "Wrong person");
        Assert.Equal(ComplianceStatus.ExpiringSoon, requirement.Evaluate(Make.Today));
        Assert.Equal(ComplianceStatus.Rejected, requirement.Evaluate(Make.Today.AddDays(11)));
    }

    [Fact]
    public void Waiving_satisfies_the_requirement_and_blocks_uploads()
    {
        var requirement = Requirement();
        requirement.Waive("German citizen");

        Assert.Equal(ComplianceStatus.Waived, requirement.Evaluate(Make.Today));
        Assert.True(requirement.IsSatisfied(Make.Today));
        Assert.Equal("requirement_waived", Assert.Throws<DomainException>(() => requirement.Submit(Guid.NewGuid())).Code);

        requirement.Unwaive();
        Assert.Equal(ComplianceStatus.Missing, requirement.Evaluate(Make.Today));
    }

    [Fact]
    public void Only_the_document_in_review_can_be_decided()
    {
        var requirement = Requirement();
        Upload(requirement);

        Assert.Equal("not_pending", Assert.Throws<DomainException>(() => requirement.Approve(Guid.NewGuid(), null)).Code);
        Assert.Equal("not_pending", Assert.Throws<DomainException>(() => requirement.Reject(Guid.NewGuid(), "x")).Code);
    }

    [Fact]
    public void A_work_permit_cannot_be_approved_without_an_expiry_date_or_already_expired()
    {
        var requirement = Requirement(DocumentTypes.WorkAuthorization);

        Assert.Equal("expiry_required", Assert.Throws<DomainException>(() => Upload(requirement).Approve(Make.Now, "Hannah", null, Make.Today)).Code);
        Assert.Equal("already_expired", Assert.Throws<DomainException>(() => Upload(requirement).Approve(Make.Now, "Hannah", Make.Today.AddDays(-1), Make.Today)).Code);

        var ok = Upload(requirement);
        ok.Approve(Make.Now, "Hannah", Make.Today, Make.Today);
        Assert.Equal(DocumentStatus.Approved, ok.Status);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => ok.Reject(Make.Now, "Hannah", "changed my mind")).Code);
    }

    [Theory]
    [InlineData(61, 0)]
    [InlineData(60, 1)]
    [InlineData(31, 1)]
    [InlineData(30, 2)]
    [InlineData(8, 2)]
    [InlineData(7, 3)]
    [InlineData(0, 3)]
    [InlineData(-1, 4)]
    public void Reminder_stage_depends_on_days_left(int daysLeft, int expectedStage)
    {
        var requirement = Requirement();
        var document = Upload(requirement);
        document.Approve(Make.Now, "Hannah", Make.Today.AddDays(400), Make.Today);

        Assert.Equal(expectedStage, document.NoticeStageDue(Make.Today.AddDays(400 - daysLeft)));
    }

    [Fact]
    public void Unknown_document_types_are_rejected_and_bank_details_is_not_an_upload()
    {
        Assert.Equal("unknown_document_type", Assert.Throws<DomainException>(() => Requirement("selfie")).Code);
        Assert.DoesNotContain(DocumentTypes.BankDetails, DocumentTypes.RequiredFor(CountryCatalog.Get("DE")));
        Assert.Contains(DocumentTypes.WorkAuthorization, DocumentTypes.RequiredFor(CountryCatalog.Get("DE")));
        Assert.DoesNotContain(DocumentTypes.WorkAuthorization, DocumentTypes.RequiredFor(CountryCatalog.Get("IN")));
        Assert.Equal(new[] { DocumentTypes.GovernmentId, DocumentTypes.TaxId }, DocumentTypes.RequiredFor(null));
    }

    [Fact]
    public void Checklist_completion_is_idempotent()
    {
        var item = ChecklistItem.Create(Guid.NewGuid(), Guid.NewGuid(), ChecklistPhase.Onboarding, null, ChecklistKinds.BankDetails, "Add bank details", true, true, 20);

        item.Complete(Make.Now, "Aiko Tanaka");
        item.Complete(Make.Now.AddDays(3), "Somebody Else");

        Assert.Equal(Make.Now, item.CompletedAt);
        Assert.Equal("Aiko Tanaka", item.CompletedByName);
        item.Reopen();
        Assert.Equal(ChecklistStatus.Open, item.Status);
        Assert.Null(item.CompletedAt);
    }
}

public sealed class BankAccountRulesTests
{
    [Theory]
    [InlineData("DE89 3704 0044 0532 0130 00")]
    [InlineData("gb29-nwbk-6016-1331-9268-19")]
    [InlineData("FR1420041010050500013M02606")]
    [InlineData("ES9121000418450200051332")]
    public void Real_format_ibans_pass_the_checksum(string iban)
    {
        Assert.Null(BankAccountRules.Problem(BankAccountRules.Normalize(iban)));
    }

    [Theory]
    [InlineData("DE89370400440532013001")] // last digit changed
    [InlineData("DE98370400440532013000")] // check digits swapped
    public void A_mistyped_iban_is_caught(string iban)
    {
        Assert.Contains("typo", BankAccountRules.Problem(iban));
    }

    [Theory]
    [InlineData("0012345678901", true)] // a domestic account number is not an IBAN and is not checksummed
    [InlineData("1234", false)]
    [InlineData("", false)]
    [InlineData("12345678901234567890123456789012345", false)]
    [InlineData("12AB!567", false)]
    public void Plain_account_numbers_only_need_a_sane_shape(string account, bool ok)
    {
        Assert.Equal(ok, BankAccountRules.Problem(BankAccountRules.Normalize(account)) is null);
    }

    [Fact]
    public void Only_the_last_four_characters_are_ever_displayed()
    {
        Assert.Equal("3000", BankAccountRules.Last4("DE89370400440532013000"));
        Assert.Equal("•••• 3000", BankAccountRules.Mask("3000"));
    }
}

public sealed class CompensationChangeTests
{
    [Fact]
    public void A_recorded_change_does_nothing_to_the_worker_until_it_is_applied()
    {
        var worker = Make.Employee("DE", 60_000m);

        var change = CompensationChange.Record(worker, new Money(66_000m, "EUR"), PayBasis.Annual, Make.Today.AddDays(30), "Promotion", Guid.NewGuid(), "Hannah Reyes", Make.Now);

        Assert.Equal(CompensationChangeStatus.Scheduled, change.Status);
        Assert.Equal(new Money(60_000m, "EUR"), worker.Compensation);
        Assert.Equal("not_due", Assert.Throws<DomainException>(() => change.Apply(worker, Make.Today, Make.Now)).Code);
        Assert.Empty(worker.DomainEvents);
    }

    [Fact]
    public void Applying_moves_the_amount_raises_the_event_once_and_cannot_be_repeated()
    {
        var worker = Make.Employee("DE", 60_000m);
        var change = CompensationChange.Record(worker, new Money(66_000m, "EUR"), PayBasis.Annual, Make.Today, "Promotion", null, "system", Make.Now);

        change.Apply(worker, Make.Today, Make.Now);

        Assert.Equal(new Money(66_000m, "EUR"), worker.Compensation);
        Assert.Equal(new Money(60_000m, "EUR"), change.Previous);
        var raised = Assert.IsType<WorkerCompensationChanged>(Assert.Single(worker.DomainEvents));
        Assert.Equal(Make.Today, raised.EffectiveFrom);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => change.Apply(worker, Make.Today, Make.Now)).Code);
        Assert.Single(worker.DomainEvents);
    }

    [Fact]
    public void Yen_is_rounded_to_whole_units_and_an_unchanged_amount_is_refused()
    {
        var worker = Make.Employee("JP", 9_200_000m);

        var change = CompensationChange.Record(worker, new Money(9_800_000.4m, "JPY"), PayBasis.Annual, Make.Today, "Raise", null, "system", Make.Now);

        Assert.Equal(new Money(9_800_000m, "JPY"), change.New);
        Assert.Equal("no_change", Assert.Throws<DomainException>(() => CompensationChange.Record(worker, new Money(9_200_000.3m, "JPY"), PayBasis.Annual, Make.Today, "Raise", null, "system", Make.Now)).Code);
    }

    [Fact]
    public void A_cancelled_change_can_never_be_applied()
    {
        var worker = Make.Employee();
        var change = CompensationChange.Record(worker, new Money(70_000m, "EUR"), PayBasis.Annual, Make.Today.AddDays(5), "Raise", null, "system", Make.Now);

        change.Cancel();

        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => change.Apply(worker, Make.Today.AddDays(5), Make.Now)).Code);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(change.Cancel).Code);
    }

    [Fact]
    public void The_opening_entry_has_no_previous_amount()
    {
        var worker = Make.Contractor(55m, "USD", PayBasis.Hourly);

        var initial = CompensationChange.Initial(worker, new DateOnly(2025, 5, 12), null, "system", Make.Now);

        Assert.True(initial.IsInitial);
        Assert.Equal(Money.Zero("USD"), initial.Previous);
        Assert.Equal(new Money(55m, "USD"), initial.New);
        Assert.Equal(CompensationChangeStatus.Applied, initial.Status);
    }
}

public sealed class OffboardingPolicyTests
{
    private static readonly DateOnly Start = new(2025, 1, 6);

    private static OffboardingRequest Request(OffboardingReason reason, int endInDays, WorkerType type = WorkerType.EorEmployee, int contractNotice = 60, int statutory = 28, int probation = 180, bool waived = false, string? detail = null, int noticeDaysAgo = 0, DateOnly? start = null) =>
        new(type, reason, Make.Today.AddDays(-noticeDaysAgo), Make.Today.AddDays(endInDays), start ?? Start, contractNotice, statutory, probation, waived, detail);

    [Fact]
    public void A_resignation_must_respect_the_contractual_notice()
    {
        Assert.Equal("endDate", Assert.Single(OffboardingPolicy.Validate(Request(OffboardingReason.Resignation, 59), Make.Today)).Field);
        Assert.Empty(OffboardingPolicy.Validate(Request(OffboardingReason.Resignation, 60), Make.Today));
        Assert.Empty(OffboardingPolicy.Validate(Request(OffboardingReason.Resignation, 50, noticeDaysAgo: 10), Make.Today)); // notice was given ten days ago
    }

    [Fact]
    public void An_agreed_early_release_waives_the_notice()
    {
        Assert.Empty(OffboardingPolicy.Validate(Request(OffboardingReason.Resignation, 3, waived: true), Make.Today));
    }

    [Fact]
    public void A_termination_owes_the_longer_of_contract_and_statute_and_needs_a_written_reason()
    {
        var shortContract = Request(OffboardingReason.Termination, 20, contractNotice: 14, statutory: 28, detail: "Role made redundant in the reorganisation");
        Assert.Equal(28, OffboardingPolicy.RequiredNoticeDays(shortContract));
        Assert.Equal("endDate", Assert.Single(OffboardingPolicy.Validate(shortContract, Make.Today)).Field);

        var noReason = Request(OffboardingReason.Termination, 60, detail: "  ");
        Assert.Equal("detail", Assert.Single(OffboardingPolicy.Validate(noReason, Make.Today)).Field);
    }

    [Fact]
    public void A_resigning_employee_owes_only_the_contract_notice_even_if_the_statute_is_longer()
    {
        Assert.Equal(14, OffboardingPolicy.RequiredNoticeDays(Request(OffboardingReason.Resignation, 14, contractNotice: 14, statutory: 28)));
    }

    [Fact]
    public void Dismissal_without_notice_needs_a_documented_cause()
    {
        var thin = Request(OffboardingReason.Termination, 0, waived: true, detail: "Gross misconduct");
        var documented = Request(OffboardingReason.Termination, 0, waived: true, detail: "Gross misconduct: falsified expense claims, confirmed by audit on 12 Nov");

        Assert.Equal("detail", Assert.Single(OffboardingPolicy.Validate(thin, Make.Today)).Field);
        Assert.Empty(OffboardingPolicy.Validate(documented, Make.Today));
    }

    [Fact]
    public void Notice_is_short_during_probation()
    {
        var inProbation = Request(OffboardingReason.Resignation, 7, start: Make.Today.AddDays(-30));
        var afterProbation = Request(OffboardingReason.Resignation, 7, start: Make.Today.AddDays(-181));

        Assert.True(OffboardingPolicy.InProbation(inProbation));
        Assert.Empty(OffboardingPolicy.Validate(inProbation, Make.Today));
        Assert.False(OffboardingPolicy.InProbation(afterProbation));
        Assert.NotEmpty(OffboardingPolicy.Validate(afterProbation, Make.Today));
    }

    [Fact]
    public void Contract_end_is_for_contractors_only_and_needs_no_notice()
    {
        Assert.Equal("reason", Assert.Single(OffboardingPolicy.Validate(Request(OffboardingReason.ContractEnd, 5), Make.Today)).Field);
        Assert.Empty(OffboardingPolicy.Validate(Request(OffboardingReason.ContractEnd, 0, WorkerType.Contractor, contractNotice: 30, statutory: 0, probation: 0), Make.Today));
    }

    [Fact]
    public void A_contractor_termination_uses_the_contract_notice_only()
    {
        var request = Request(OffboardingReason.Termination, 14, WorkerType.Contractor, contractNotice: 14, statutory: 28, probation: 0, detail: "Project cancelled by the customer");

        Assert.Equal(14, OffboardingPolicy.RequiredNoticeDays(request));
        Assert.Empty(OffboardingPolicy.Validate(request, Make.Today));
    }

    [Fact]
    public void Dates_must_make_sense()
    {
        var past = Request(OffboardingReason.Resignation, -1, waived: true);
        var futureNotice = Request(OffboardingReason.Resignation, 90, noticeDaysAgo: -2);
        var beforeStart = Request(OffboardingReason.Resignation, 90, start: Make.Today.AddDays(5));

        Assert.Contains(OffboardingPolicy.Validate(past, Make.Today), p => p.Field == "endDate");
        Assert.Contains(OffboardingPolicy.Validate(futureNotice, Make.Today), p => p.Field == "noticeGivenOn");
        Assert.Contains(OffboardingPolicy.Validate(beforeStart, Make.Today), p => p.Field == "noticeGivenOn");
    }

    [Fact]
    public void A_case_summarises_itself_for_the_worker_record_and_closes_once()
    {
        var offboarding = OffboardingCase.Start(Guid.NewGuid(), Guid.NewGuid(), Request(OffboardingReason.ContractEnd, 10, WorkerType.Contractor, detail: " Project delivered "), "Hannah Reyes");

        Assert.Equal("Contract end: Project delivered", offboarding.Summary());
        offboarding.Complete(Make.Now);
        Assert.Equal("invalid_transition", Assert.Throws<DomainException>(() => offboarding.Cancel(Make.Now)).Code);
    }
}

public sealed class WorkerPersonalDetailsTests
{
    [Fact]
    public void Details_are_complete_once_phone_birth_date_and_address_are_present()
    {
        var worker = Make.Employee();
        Assert.False(worker.HasPersonalDetails());

        worker.UpdatePersonalDetails(" +49 30 901820 ", new DateOnly(1991, 11, 2), null, "Kastanienallee 12, Berlin", " ", null, Make.Today);

        Assert.True(worker.HasPersonalDetails());
        Assert.Equal("+49 30 901820", worker.Phone);
        Assert.Null(worker.EmergencyContactName);
    }

    [Fact]
    public void Implausible_birth_dates_are_rejected()
    {
        var worker = Make.Employee();

        Assert.Equal("invalid_date_of_birth", Assert.Throws<DomainException>(() => worker.UpdatePersonalDetails("1", Make.Today.AddYears(-15), null, "x", null, null, Make.Today)).Code);
        Assert.Equal("invalid_date_of_birth", Assert.Throws<DomainException>(() => worker.UpdatePersonalDetails("1", new DateOnly(1890, 1, 1), null, "x", null, null, Make.Today)).Code);
    }
}
