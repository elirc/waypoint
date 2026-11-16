using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Waypoint.Domain.Benefits;
using Waypoint.Domain.Expenses;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Integrations;
using Waypoint.Domain.Platform;
using Waypoint.Domain.TimeOff;
using Waypoint.Domain.Workforce;

namespace Waypoint.Infrastructure.Persistence.Configurations.Manage;

// The unique indexes in this file are not decoration: each one is the database-level half of an idempotency rule
// (see docs/journal/30, 33 and 34). The application checks first to give a friendly message; the index makes the
// rule true even when two requests race past that check.

// ── Time off ────────────────────────────────────────────────────────────────

internal sealed class LeavePolicyConfiguration : IEntityTypeConfiguration<LeavePolicy>
{
    public void Configure(EntityTypeBuilder<LeavePolicy> builder)
    {
        builder.ToTable("leave_policies");
        builder.Property(p => p.CountryCode).HasMaxLength(2);
        builder.Property(p => p.AnnualDays).HasPrecision(6, 1);
        builder.Property(p => p.CarryOverCapDays).HasPrecision(6, 1);
        builder.HasIndex(p => new { p.OrganizationId, p.CountryCode, p.Type }).IsUnique();
        builder.HasOne<Organization>().WithMany().HasForeignKey(p => p.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class LeaveRequestConfiguration : IEntityTypeConfiguration<LeaveRequest>
{
    public void Configure(EntityTypeBuilder<LeaveRequest> builder)
    {
        builder.ToTable("leave_requests");
        builder.Ignore(r => r.LeaveYear);
        builder.Property(r => r.Days).HasPrecision(6, 1);
        builder.Property(r => r.Note).HasMaxLength(500);
        builder.Property(r => r.DecidedByName).HasMaxLength(160);
        builder.Property(r => r.DecisionNote).HasMaxLength(500);
        builder.HasIndex(r => new { r.OrganizationId, r.Status, r.StartDate });
        builder.HasIndex(r => new { r.WorkerId, r.StartDate });
        builder.HasOne<Worker>().WithMany().HasForeignKey(r => r.WorkerId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class LeaveDayConfiguration : IEntityTypeConfiguration<LeaveDay>
{
    public void Configure(EntityTypeBuilder<LeaveDay> builder)
    {
        builder.ToTable("leave_days");
        builder.Property(d => d.Fraction).HasPrecision(3, 1);
        // A worker cannot be on leave twice on the same day through the same request.
        builder.HasIndex(d => new { d.RequestId, d.Date }).IsUnique();
        builder.HasIndex(d => new { d.WorkerId, d.Date });
        builder.HasOne<LeaveRequest>().WithMany().HasForeignKey(d => d.RequestId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class LeaveLedgerEntryConfiguration : IEntityTypeConfiguration<LeaveLedgerEntry>
{
    public void Configure(EntityTypeBuilder<LeaveLedgerEntry> builder)
    {
        builder.ToTable("leave_ledger_entries");
        builder.Property(e => e.Days).HasPrecision(6, 1);
        builder.Property(e => e.Note).HasMaxLength(300);
        builder.Property(e => e.IdempotencyKey).HasMaxLength(120);
        // The same grant / deduction can never be written twice, however many times an event is redelivered.
        builder.HasIndex(e => new { e.OrganizationId, e.IdempotencyKey }).IsUnique();
        builder.HasIndex(e => new { e.WorkerId, e.LeaveYear, e.Type });
        builder.HasOne<Worker>().WithMany().HasForeignKey(e => e.WorkerId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class LeaveAccountConfiguration : IEntityTypeConfiguration<LeaveAccount>
{
    public void Configure(EntityTypeBuilder<LeaveAccount> builder)
    {
        builder.ToTable("leave_accounts");
        builder.HasIndex(a => a.WorkerId).IsUnique();
        builder.HasOne<Worker>().WithMany().HasForeignKey(a => a.WorkerId).OnDelete(DeleteBehavior.Cascade);
    }
}

// ── Expenses ────────────────────────────────────────────────────────────────

internal sealed class ExpenseLimitConfiguration : IEntityTypeConfiguration<ExpenseLimit>
{
    public void Configure(EntityTypeBuilder<ExpenseLimit> builder)
    {
        builder.ToTable("expense_limits");
        builder.HasIndex(l => new { l.OrganizationId, l.Category }).IsUnique();
        builder.HasOne<Organization>().WithMany().HasForeignKey(l => l.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ExpenseClaimConfiguration : IEntityTypeConfiguration<ExpenseClaim>
{
    public void Configure(EntityTypeBuilder<ExpenseClaim> builder)
    {
        builder.ToTable("expense_claims");
        builder.Property(c => c.Description).HasMaxLength(300);
        builder.Property(c => c.Justification).HasMaxLength(500);
        builder.Property(c => c.RejectionReason).HasMaxLength(500);
        builder.Property(c => c.DecidedByName).HasMaxLength(160);
        // The default decimal(19,4) would turn a small-currency rate such as 0.00060185 into 0.0006 (a 0.3% error).
        builder.Property(c => c.FxRate).HasPrecision(20, 8);
        builder.HasIndex(c => new { c.OrganizationId, c.Status, c.SubmittedAt });
        builder.HasIndex(c => new { c.WorkerId, c.ExpenseDate });
        builder.HasOne<Worker>().WithMany().HasForeignKey(c => c.WorkerId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<StoredFile>().WithMany().HasForeignKey(c => c.ReceiptFileId).OnDelete(DeleteBehavior.SetNull);
    }
}

// ── Benefits ────────────────────────────────────────────────────────────────

internal sealed class BenefitPlanConfiguration : IEntityTypeConfiguration<BenefitPlan>
{
    public void Configure(EntityTypeBuilder<BenefitPlan> builder)
    {
        builder.ToTable("benefit_plans");
        builder.Property(p => p.Name).HasMaxLength(120);
        builder.Property(p => p.CountryCode).HasMaxLength(2);
        builder.Property(p => p.Provider).HasMaxLength(120);
        builder.Property(p => p.Description).HasMaxLength(1000);
        builder.HasIndex(p => new { p.OrganizationId, p.CountryCode, p.Status });
        builder.HasOne<Organization>().WithMany().HasForeignKey(p => p.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class BenefitEnrollmentConfiguration : IEntityTypeConfiguration<BenefitEnrollment>
{
    public void Configure(EntityTypeBuilder<BenefitEnrollment> builder)
    {
        builder.ToTable("benefit_enrollments");
        // At most one live answer per worker and plan; ended enrollments stay as history.
        builder.HasIndex(e => new { e.PlanId, e.WorkerId }).IsUnique().HasFilter("status <> 'Ended'");
        builder.HasIndex(e => new { e.WorkerId, e.Status });
        builder.HasOne<BenefitPlan>().WithMany().HasForeignKey(e => e.PlanId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Worker>().WithMany().HasForeignKey(e => e.WorkerId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class BenefitContributionConfiguration : IEntityTypeConfiguration<BenefitContribution>
{
    public void Configure(EntityTypeBuilder<BenefitContribution> builder)
    {
        builder.ToTable("benefit_contributions");
        // Belt and braces: the primary key is already derived from (enrollment, month).
        builder.HasIndex(c => new { c.EnrollmentId, c.Month }).IsUnique();
        builder.HasIndex(c => c.WorkerId);
        builder.HasOne<BenefitEnrollment>().WithMany().HasForeignKey(c => c.EnrollmentId).OnDelete(DeleteBehavior.Restrict);
    }
}

// ── Webhooks ────────────────────────────────────────────────────────────────

internal sealed class WebhookSubscriptionConfiguration : IEntityTypeConfiguration<WebhookSubscription>
{
    public void Configure(EntityTypeBuilder<WebhookSubscription> builder)
    {
        builder.ToTable("webhook_subscriptions");
        builder.Ignore(s => s.EventTypeList);
        builder.Property(s => s.Url).HasMaxLength(500);
        builder.Property(s => s.Description).HasMaxLength(200);
        builder.Property(s => s.EventTypes).HasMaxLength(2500);
        builder.Property(s => s.SecretCiphertext).HasMaxLength(2000);
        builder.Property(s => s.SecretHint).HasMaxLength(4);
        builder.Property(s => s.DisabledReason).HasMaxLength(500);
        builder.HasOne<Organization>().WithMany().HasForeignKey(s => s.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class WebhookDeliveryConfiguration : IEntityTypeConfiguration<WebhookDelivery>
{
    public void Configure(EntityTypeBuilder<WebhookDelivery> builder)
    {
        builder.ToTable("webhook_deliveries");
        builder.Property(d => d.EventType).HasMaxLength(120);
        builder.Property(d => d.Body).HasColumnType("text");
        builder.Property(d => d.LastError).HasMaxLength(500);
        builder.Property(d => d.ResponseSnippet).HasMaxLength(500);
        // The outbox delivers at least once; this makes "queue one delivery per subscription per event" exactly-once.
        builder.HasIndex(d => new { d.SubscriptionId, d.EventId }).IsUnique().HasFilter("redelivery_of_id IS NULL");
        // The sender only ever scans the pending tail.
        builder.HasIndex(d => d.NextAttemptAt).HasFilter("status = 'Pending'");
        builder.HasIndex(d => new { d.OrganizationId, d.CreatedAt });
        builder.HasOne<WebhookSubscription>().WithMany().HasForeignKey(d => d.SubscriptionId).OnDelete(DeleteBehavior.Cascade);
    }
}
