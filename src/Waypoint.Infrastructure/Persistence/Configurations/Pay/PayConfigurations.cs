using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.Infrastructure.Persistence.Configurations.Pay;

// The unique indexes in this file are not decoration: each one is the last line of defence for a money rule.
//   payroll_runs (organization, country, year, month)      → one run per country and month
//   payslips (run, worker)                                  → one payslip per person per run
//   contractor_invoices (organization, worker, number)      → duplicate invoice guard
//   payments (organization, idempotency_key)                → nothing is paid twice
//   client_invoices (organization, number) / (payroll_run)  → numbers never collide; a run is invoiced once
//   client_invoice_payments (invoice, reference)            → a bank transfer is recorded once

internal sealed class PayrollRunConfiguration : IEntityTypeConfiguration<PayrollRun>
{
    public void Configure(EntityTypeBuilder<PayrollRun> builder)
    {
        builder.ToTable("payroll_runs");
        builder.Ignore(r => r.Period);
        builder.Ignore(r => r.IsFinal);
        builder.Property(r => r.CountryCode).HasMaxLength(2);
        builder.Property(r => r.Currency).HasMaxLength(3);
        builder.Property(r => r.ReturnedReason).HasMaxLength(500);
        builder.Property(r => r.BillingCurrency).HasMaxLength(3);
        builder.Property(r => r.BillingFxRate).HasPrecision(18, FxRate.Scale);
        builder.HasIndex(r => new { r.OrganizationId, r.CountryCode, r.Year, r.Month }).IsUnique();
        builder.HasIndex(r => new { r.OrganizationId, r.Status });
        builder.HasOne<Organization>().WithMany().HasForeignKey(r => r.OrganizationId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PayrollAdjustmentConfiguration : IEntityTypeConfiguration<PayrollAdjustment>
{
    public void Configure(EntityTypeBuilder<PayrollAdjustment> builder)
    {
        builder.ToTable("payroll_adjustments");
        builder.Property(a => a.Description).HasMaxLength(200);
        builder.HasIndex(a => a.PayrollRunId);
        builder.HasOne<PayrollRun>().WithMany().HasForeignKey(a => a.PayrollRunId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Worker>().WithMany().HasForeignKey(a => a.WorkerId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PayrollRunInputConfiguration : IEntityTypeConfiguration<PayrollRunInput>
{
    public void Configure(EntityTypeBuilder<PayrollRunInput> builder)
    {
        builder.ToTable("payroll_run_inputs");
        builder.Property(i => i.Code).HasMaxLength(60);
        builder.Property(i => i.Description).HasMaxLength(200);
        builder.Property(i => i.SourceType).HasMaxLength(60);
        builder.Property(i => i.ProviderKey).HasMaxLength(200);
        builder.Property(i => i.FxRate).HasPrecision(18, FxRate.Scale);
        builder.HasIndex(i => i.PayrollRunId);
        builder.HasOne<PayrollRun>().WithMany().HasForeignKey(i => i.PayrollRunId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PayslipConfiguration : IEntityTypeConfiguration<Payslip>
{
    public void Configure(EntityTypeBuilder<Payslip> builder)
    {
        builder.ToTable("payslips");
        builder.Ignore(p => p.IsProrated);
        builder.Property(p => p.WorkerName).HasMaxLength(170);
        builder.Property(p => p.JobTitle).HasMaxLength(120);
        builder.Property(p => p.Department).HasMaxLength(120);
        builder.Property(p => p.CountryCode).HasMaxLength(2);
        builder.HasIndex(p => new { p.PayrollRunId, p.WorkerId }).IsUnique();
        builder.HasIndex(p => new { p.WorkerId, p.Year, p.Month });
        // Restrict, not cascade: a payslip is a legal record and must never disappear because its parent was deleted.
        builder.HasOne<PayrollRun>().WithMany().HasForeignKey(p => p.PayrollRunId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Worker>().WithMany().HasForeignKey(p => p.WorkerId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PayslipLineConfiguration : IEntityTypeConfiguration<PayslipLine>
{
    public void Configure(EntityTypeBuilder<PayslipLine> builder)
    {
        builder.ToTable("payslip_lines");
        builder.Property(l => l.Code).HasMaxLength(60);
        builder.Property(l => l.Description).HasMaxLength(300);
        builder.Property(l => l.SourceType).HasMaxLength(60);
        builder.HasIndex(l => new { l.PayslipId, l.Sequence });
        builder.HasOne<Payslip>().WithMany().HasForeignKey(l => l.PayslipId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ContractorInvoiceConfiguration : IEntityTypeConfiguration<ContractorInvoice>
{
    public void Configure(EntityTypeBuilder<ContractorInvoice> builder)
    {
        builder.ToTable("contractor_invoices");
        builder.Property(i => i.ContractorName).HasMaxLength(170);
        builder.Property(i => i.InvoiceNumber).HasMaxLength(40);
        builder.Property(i => i.Notes).HasMaxLength(1000);
        builder.Property(i => i.ReviewedByName).HasMaxLength(160);
        builder.Property(i => i.RejectionReason).HasMaxLength(500);
        // Partial: a rejected invoice frees its number, so the contractor can correct and resubmit it under the same reference.
        builder.HasIndex(i => new { i.OrganizationId, i.WorkerId, i.InvoiceNumber }).IsUnique().HasFilter("status <> 'Rejected'");
        builder.HasIndex(i => new { i.OrganizationId, i.Status });
        builder.HasOne<Worker>().WithMany().HasForeignKey(i => i.WorkerId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ContractorInvoiceLineConfiguration : IEntityTypeConfiguration<ContractorInvoiceLine>
{
    public void Configure(EntityTypeBuilder<ContractorInvoiceLine> builder)
    {
        builder.ToTable("contractor_invoice_lines");
        builder.Property(l => l.Description).HasMaxLength(200);
        builder.HasIndex(l => new { l.ContractorInvoiceId, l.Sequence });
        builder.HasOne<ContractorInvoice>().WithMany().HasForeignKey(l => l.ContractorInvoiceId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.ToTable("payments");
        builder.Property(p => p.BeneficiaryName).HasMaxLength(170);
        builder.Property(p => p.BeneficiaryCountry).HasMaxLength(2);
        builder.Property(p => p.Description).HasMaxLength(200);
        builder.Property(p => p.IdempotencyKey).HasMaxLength(80);
        builder.Property(p => p.ProviderReference).HasMaxLength(100);
        builder.Property(p => p.FailureCode).HasMaxLength(60);
        builder.Property(p => p.FailureMessage).HasMaxLength(300);
        builder.HasIndex(p => new { p.OrganizationId, p.IdempotencyKey }).IsUnique();
        builder.HasIndex(p => p.PayrollRunId);
        builder.HasIndex(p => new { p.OrganizationId, p.Status });
    }
}

internal sealed class PayEventReceiptConfiguration : IEntityTypeConfiguration<PayEventReceipt>
{
    public void Configure(EntityTypeBuilder<PayEventReceipt> builder)
    {
        builder.ToTable("pay_event_receipts");
        builder.Property(r => r.Handler).HasMaxLength(80);
        builder.HasIndex(r => new { r.MessageId, r.Handler }).IsUnique();
    }
}

internal sealed class FxRateConfiguration : IEntityTypeConfiguration<FxRate>
{
    public void Configure(EntityTypeBuilder<FxRate> builder)
    {
        builder.ToTable("fx_rates");
        builder.Property(r => r.BaseCurrency).HasMaxLength(3);
        builder.Property(r => r.QuoteCurrency).HasMaxLength(3);
        builder.Property(r => r.Rate).HasPrecision(18, FxRate.Scale);
        builder.Property(r => r.Note).HasMaxLength(200);
        builder.HasIndex(r => new { r.OrganizationId, r.BaseCurrency, r.QuoteCurrency, r.EffectiveFrom }).IsUnique();
    }
}

internal sealed class ClientInvoiceConfiguration : IEntityTypeConfiguration<ClientInvoice>
{
    public void Configure(EntityTypeBuilder<ClientInvoice> builder)
    {
        builder.ToTable("client_invoices");
        builder.Ignore(i => i.Outstanding);
        builder.Property(i => i.Number).HasMaxLength(30);
        builder.Property(i => i.Currency).HasMaxLength(3);
        builder.Property(i => i.Title).HasMaxLength(200);
        builder.Property(i => i.Notes).HasMaxLength(500);
        builder.Property(i => i.BillToName).HasMaxLength(200);
        builder.Property(i => i.BillToAddress).HasMaxLength(500);
        builder.Property(i => i.BillToTaxId).HasMaxLength(60);
        builder.HasIndex(i => new { i.OrganizationId, i.Number }).IsUnique();
        builder.HasIndex(i => i.PayrollRunId).IsUnique();
        builder.HasIndex(i => new { i.OrganizationId, i.Status });
        builder.HasOne<Organization>().WithMany().HasForeignKey(i => i.OrganizationId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ClientInvoiceLineConfiguration : IEntityTypeConfiguration<ClientInvoiceLine>
{
    public void Configure(EntityTypeBuilder<ClientInvoiceLine> builder)
    {
        builder.ToTable("client_invoice_lines");
        builder.Property(l => l.Description).HasMaxLength(300);
        builder.Property(l => l.FxRate).HasPrecision(18, FxRate.Scale);
        builder.Property(l => l.FxSource).HasMaxLength(40);
        builder.HasIndex(l => new { l.ClientInvoiceId, l.Sequence });
        builder.HasIndex(l => l.ContractorInvoiceId);
        builder.HasOne<ClientInvoice>().WithMany().HasForeignKey(l => l.ClientInvoiceId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ClientInvoicePaymentConfiguration : IEntityTypeConfiguration<ClientInvoicePayment>
{
    public void Configure(EntityTypeBuilder<ClientInvoicePayment> builder)
    {
        builder.ToTable("client_invoice_payments");
        builder.Property(p => p.Reference).HasMaxLength(80);
        builder.HasIndex(p => new { p.ClientInvoiceId, p.Reference }).IsUnique();
        builder.HasOne<ClientInvoice>().WithMany().HasForeignKey(p => p.ClientInvoiceId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class InvoiceCounterConfiguration : IEntityTypeConfiguration<InvoiceCounter>
{
    public void Configure(EntityTypeBuilder<InvoiceCounter> builder)
    {
        builder.ToTable("invoice_counters");
        builder.Property(c => c.Series).HasMaxLength(10);
        builder.HasIndex(c => new { c.OrganizationId, c.Series }).IsUnique();
    }
}
