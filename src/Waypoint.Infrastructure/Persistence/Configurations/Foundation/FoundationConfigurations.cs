using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;

namespace Waypoint.Infrastructure.Persistence.Configurations.Foundation;

// Conventions (AppDbContext) already handle: snake_case names, tenant filter + OrganizationId index, xmin token,
// enums as strings, Money as two columns, decimal(19,4). A configuration only states what is specific to the entity:
// the table name, lengths, relationships and indexes. EVERY entity needs one — that is how it joins the model.

internal sealed class OrganizationConfiguration : IEntityTypeConfiguration<Organization>
{
    public void Configure(EntityTypeBuilder<Organization> builder)
    {
        builder.ToTable("organizations");
        builder.Property(o => o.Name).HasMaxLength(120);
        builder.Property(o => o.LegalName).HasMaxLength(200);
        builder.Property(o => o.CountryCode).HasMaxLength(2);
        builder.Property(o => o.BillingCurrency).HasMaxLength(3);
        builder.Property(o => o.BillingEmail).HasMaxLength(254);
        builder.Property(o => o.TaxId).HasMaxLength(60);
        builder.Property(o => o.Address).HasMaxLength(500);
    }
}

internal sealed class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> builder)
    {
        builder.ToTable("users");
        builder.Property(u => u.Email).HasMaxLength(254);
        builder.HasIndex(u => u.Email).IsUnique();
        builder.Property(u => u.FullName).HasMaxLength(120);
        builder.Property(u => u.PasswordHash).HasMaxLength(500);
    }
}

internal sealed class MembershipConfiguration : IEntityTypeConfiguration<Membership>
{
    public void Configure(EntityTypeBuilder<Membership> builder)
    {
        builder.ToTable("memberships");
        builder.Property(m => m.SecurityStamp).HasMaxLength(64);
        builder.HasIndex(m => new { m.UserId, m.OrganizationId }).IsUnique();
        // One login per worker record: the last line of defence for the account-takeover rule in InviteMember.
        builder.HasIndex(m => new { m.OrganizationId, m.WorkerId }).IsUnique().HasFilter("worker_id IS NOT NULL");
        builder.HasIndex(m => m.OrganizationId);
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Organization>().WithMany().HasForeignKey(m => m.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Worker>().WithMany().HasForeignKey(m => m.WorkerId).OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class InvitationConfiguration : IEntityTypeConfiguration<Invitation>
{
    public void Configure(EntityTypeBuilder<Invitation> builder)
    {
        builder.ToTable("invitations");
        builder.Property(i => i.Email).HasMaxLength(254);
        builder.Property(i => i.FullName).HasMaxLength(120);
        builder.Property(i => i.TokenHash).HasMaxLength(64);
        builder.HasIndex(i => i.TokenHash).IsUnique();
        builder.HasOne<Organization>().WithMany().HasForeignKey(i => i.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ApiKeyConfiguration : IEntityTypeConfiguration<ApiKey>
{
    public void Configure(EntityTypeBuilder<ApiKey> builder)
    {
        builder.ToTable("api_keys");
        builder.Property(k => k.Name).HasMaxLength(80);
        builder.Property(k => k.DisplayPrefix).HasMaxLength(20);
        builder.Property(k => k.TokenHash).HasMaxLength(64);
        builder.HasIndex(k => k.TokenHash).IsUnique();
        builder.HasOne<Organization>().WithMany().HasForeignKey(k => k.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class WorkerConfiguration : IEntityTypeConfiguration<Worker>
{
    public void Configure(EntityTypeBuilder<Worker> builder)
    {
        builder.ToTable("workers");
        builder.Ignore(w => w.FullName);
        builder.Property(w => w.FirstName).HasMaxLength(80);
        builder.Property(w => w.LastName).HasMaxLength(80);
        builder.Property(w => w.Email).HasMaxLength(254);
        builder.Property(w => w.CountryCode).HasMaxLength(2);
        builder.Property(w => w.JobTitle).HasMaxLength(120);
        builder.Property(w => w.Department).HasMaxLength(120);
        builder.Property(w => w.EndReason).HasMaxLength(500);
        // Personal details (added by the People module): the database enforces the same limits as the domain.
        builder.Property(w => w.Phone).HasMaxLength(40);
        builder.Property(w => w.Nationality).HasMaxLength(80);
        builder.Property(w => w.HomeAddress).HasMaxLength(500);
        builder.Property(w => w.EmergencyContactName).HasMaxLength(120);
        builder.Property(w => w.EmergencyContactPhone).HasMaxLength(40);
        builder.HasIndex(w => new { w.OrganizationId, w.Email }).IsUnique();
        builder.HasIndex(w => new { w.OrganizationId, w.Status });
        builder.HasOne<Organization>().WithMany().HasForeignKey(w => w.OrganizationId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Worker>().WithMany().HasForeignKey(w => w.ManagerWorkerId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne<User>().WithMany().HasForeignKey(w => w.UserId).OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("notifications");
        builder.Property(n => n.Title).HasMaxLength(160);
        builder.Property(n => n.Body).HasMaxLength(1000);
        builder.Property(n => n.Link).HasMaxLength(300);
        builder.HasIndex(n => new { n.UserId, n.ReadAt });
        builder.HasOne<Organization>().WithMany().HasForeignKey(n => n.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class AuditEntryConfiguration : IEntityTypeConfiguration<AuditEntry>
{
    public void Configure(EntityTypeBuilder<AuditEntry> builder)
    {
        builder.ToTable("audit_entries");
        builder.Property(a => a.ActorName).HasMaxLength(160);
        builder.Property(a => a.Action).HasMaxLength(80);
        builder.Property(a => a.EntityType).HasMaxLength(80);
        builder.Property(a => a.Summary).HasMaxLength(500);
        builder.Property(a => a.DataJson).HasColumnType("jsonb");
        builder.HasIndex(a => new { a.OrganizationId, a.OccurredAt });
        builder.HasIndex(a => new { a.EntityType, a.EntityId });
    }
}

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("outbox_messages");
        builder.Ignore(m => m.IsDead);
        builder.Property(m => m.Id).ValueGeneratedNever();

        builder.Property(m => m.EventType).HasMaxLength(120);
        builder.Property(m => m.PayloadJson).HasColumnType("jsonb");
        builder.Property(m => m.LastError).HasMaxLength(2000);
        // Partial index: the dispatcher only ever scans the (small) unprocessed tail.
        builder.HasIndex(m => m.NextAttemptAt).HasFilter("processed_at IS NULL");
    }
}

internal sealed class StoredFileConfiguration : IEntityTypeConfiguration<StoredFile>
{
    public void Configure(EntityTypeBuilder<StoredFile> builder)
    {
        builder.ToTable("stored_files");
        builder.Property(f => f.FileName).HasMaxLength(255);
        builder.Property(f => f.ContentType).HasMaxLength(100);
        builder.Property(f => f.StorageKey).HasMaxLength(200);
        builder.Property(f => f.Purpose).HasMaxLength(60);
        builder.Property(f => f.RequiredPermission).HasMaxLength(60);
        builder.HasOne<Organization>().WithMany().HasForeignKey(f => f.OrganizationId).OnDelete(DeleteBehavior.Restrict);
    }
}
