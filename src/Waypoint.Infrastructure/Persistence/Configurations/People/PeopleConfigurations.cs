using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;

namespace Waypoint.Infrastructure.Persistence.Configurations.People;

// Conventions already give us snake_case, the tenant filter, xmin, enums as strings and Money as two columns.
// What is stated here is what makes each table CORRECT under concurrency: the unique indexes are the last line of
// defence when two requests race past the same "does it exist yet?" check in a use case.

internal sealed class QuoteConfiguration : IEntityTypeConfiguration<Quote>
{
    public void Configure(EntityTypeBuilder<Quote> builder)
    {
        builder.ToTable("quotes");
        builder.Property(q => q.Label).HasMaxLength(120);
        builder.Property(q => q.CountryCode).HasMaxLength(2);
        builder.Property(q => q.BillingCurrency).HasMaxLength(3);
        // The global decimal(19,4) would turn NGN→USD 0.00065 into 0.0007 (an 8% error). FX rates need more decimals than money.
        builder.Property(q => q.FxRate).HasPrecision(18, 8);
        builder.Property(q => q.LinesJson).HasColumnType("jsonb");
        builder.Property(q => q.CreatedByName).HasMaxLength(160);
        builder.HasIndex(q => new { q.OrganizationId, q.Status });
    }
}

internal sealed class HireDraftConfiguration : IEntityTypeConfiguration<HireDraft>
{
    public void Configure(EntityTypeBuilder<HireDraft> builder)
    {
        builder.ToTable("hire_drafts");
        builder.Property(d => d.CountryCode).HasMaxLength(2);
        builder.Property(d => d.FirstName).HasMaxLength(80);
        builder.Property(d => d.LastName).HasMaxLength(80);
        builder.Property(d => d.Email).HasMaxLength(254);
        builder.Property(d => d.JobTitle).HasMaxLength(120);
        builder.Property(d => d.Department).HasMaxLength(120);
        builder.Property(d => d.CompensationCurrency).HasMaxLength(3);
        builder.Property(d => d.ScopeOfWork).HasMaxLength(2000);
        builder.Property(d => d.CreatedByName).HasMaxLength(160);
        builder.HasIndex(d => new { d.OrganizationId, d.Status });
    }
}

internal sealed class ContractConfiguration : IEntityTypeConfiguration<Contract>
{
    public void Configure(EntityTypeBuilder<Contract> builder)
    {
        builder.ToTable("contracts");
        builder.Property(c => c.ScopeOfWork).HasMaxLength(2000);
        builder.Property(c => c.TerminationReason).HasMaxLength(500);
        // One agreement per worker; changes are versions of it. Also makes "create the hire twice" fail loudly.
        builder.HasIndex(c => c.WorkerId).IsUnique();
        builder.HasIndex(c => new { c.OrganizationId, c.Status });
        builder.HasOne<Worker>().WithMany().HasForeignKey(c => c.WorkerId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ContractVersionConfiguration : IEntityTypeConfiguration<ContractVersion>
{
    public void Configure(EntityTypeBuilder<ContractVersion> builder)
    {
        builder.ToTable("contract_versions");
        builder.Property(v => v.TemplateKey).HasMaxLength(60);
        builder.Property(v => v.ContentHash).HasMaxLength(64);
        builder.Property(v => v.ChangeSummary).HasMaxLength(300);
        builder.Property(v => v.CreatedByName).HasMaxLength(160);
        builder.HasIndex(v => new { v.ContractId, v.VersionNumber }).IsUnique();
        builder.HasOne<Contract>().WithMany().HasForeignKey(v => v.ContractId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ContractSignatureConfiguration : IEntityTypeConfiguration<ContractSignature>
{
    public void Configure(EntityTypeBuilder<ContractSignature> builder)
    {
        builder.ToTable("contract_signatures");
        builder.Property(s => s.SignerName).HasMaxLength(160);
        builder.Property(s => s.IpAddress).HasMaxLength(64);
        builder.Property(s => s.UserAgent).HasMaxLength(300);
        builder.Property(s => s.ContentHash).HasMaxLength(64);
        // A version is signed at most once per party — a double-clicked "Sign" cannot create two signatures.
        builder.HasIndex(s => new { s.ContractVersionId, s.Role }).IsUnique();
        builder.HasOne<ContractVersion>().WithMany().HasForeignKey(s => s.ContractVersionId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ChecklistItemConfiguration : IEntityTypeConfiguration<ChecklistItem>
{
    public void Configure(EntityTypeBuilder<ChecklistItem> builder)
    {
        builder.ToTable("checklist_items");
        builder.Property(i => i.Kind).HasMaxLength(40);
        builder.Property(i => i.Title).HasMaxLength(160);
        builder.Property(i => i.CompletedByName).HasMaxLength(160);
        builder.HasIndex(i => new { i.WorkerId, i.Phase });
        builder.HasOne<Worker>().WithMany().HasForeignKey(i => i.WorkerId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class DocumentRequirementConfiguration : IEntityTypeConfiguration<DocumentRequirement>
{
    public void Configure(EntityTypeBuilder<DocumentRequirement> builder)
    {
        builder.ToTable("document_requirements");
        builder.Property(r => r.DocumentType).HasMaxLength(60);
        builder.Property(r => r.WaivedReason).HasMaxLength(300);
        builder.Property(r => r.LastRejectionReason).HasMaxLength(500);
        builder.HasIndex(r => new { r.WorkerId, r.DocumentType }).IsUnique();
        builder.HasIndex(r => new { r.OrganizationId, r.ExpiresOn });
        builder.HasOne<Worker>().WithMany().HasForeignKey(r => r.WorkerId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class WorkerDocumentConfiguration : IEntityTypeConfiguration<WorkerDocument>
{
    public void Configure(EntityTypeBuilder<WorkerDocument> builder)
    {
        builder.ToTable("worker_documents");
        builder.Property(d => d.DocumentType).HasMaxLength(60);
        builder.Property(d => d.FileName).HasMaxLength(255);
        builder.Property(d => d.UploadedByName).HasMaxLength(160);
        builder.Property(d => d.ReviewedByName).HasMaxLength(160);
        builder.Property(d => d.RejectionReason).HasMaxLength(500);
        builder.HasIndex(d => d.RequirementId);
        builder.HasIndex(d => new { d.WorkerId, d.UploadedAt });
        builder.HasOne<DocumentRequirement>().WithMany().HasForeignKey(d => d.RequirementId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class BankDetailsConfiguration : IEntityTypeConfiguration<BankDetails>
{
    public void Configure(EntityTypeBuilder<BankDetails> builder)
    {
        builder.ToTable("bank_details");
        builder.Property(b => b.AccountHolderName).HasMaxLength(120);
        builder.Property(b => b.BankName).HasMaxLength(120);
        builder.Property(b => b.BankCountryCode).HasMaxLength(2);
        builder.Property(b => b.Currency).HasMaxLength(3);
        builder.Property(b => b.AccountNumberCipher).HasMaxLength(2000);
        builder.Property(b => b.RoutingCodeCipher).HasMaxLength(2000);
        builder.Property(b => b.AccountLast4).HasMaxLength(4);
        builder.HasIndex(b => b.WorkerId).IsUnique();
        builder.HasOne<Worker>().WithMany().HasForeignKey(b => b.WorkerId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class CompensationChangeConfiguration : IEntityTypeConfiguration<CompensationChange>
{
    public void Configure(EntityTypeBuilder<CompensationChange> builder)
    {
        builder.ToTable("compensation_changes");
        builder.Property(c => c.Reason).HasMaxLength(300);
        builder.Property(c => c.ChangedByName).HasMaxLength(160);
        builder.HasIndex(c => new { c.WorkerId, c.EffectiveFrom });
        // At most one pending change per worker, enforced by the database (a partial unique index).
        builder.HasIndex(c => c.WorkerId, "ux_compensation_changes_one_scheduled").IsUnique().HasFilter("status = 'Scheduled'");
        builder.HasOne<Worker>().WithMany().HasForeignKey(c => c.WorkerId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class OffboardingCaseConfiguration : IEntityTypeConfiguration<OffboardingCase>
{
    public void Configure(EntityTypeBuilder<OffboardingCase> builder)
    {
        builder.ToTable("offboarding_cases");
        builder.Property(c => c.Detail).HasMaxLength(400);
        builder.Property(c => c.StartedByName).HasMaxLength(160);
        builder.HasIndex(c => c.WorkerId);
        builder.HasIndex(c => c.WorkerId, "ux_offboarding_cases_one_open").IsUnique().HasFilter("status = 'InProgress'");
        builder.HasOne<Worker>().WithMany().HasForeignKey(c => c.WorkerId).OnDelete(DeleteBehavior.Restrict);
    }
}
