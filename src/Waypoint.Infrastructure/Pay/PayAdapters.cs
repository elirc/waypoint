using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Pay;
using Waypoint.Infrastructure.Persistence;

namespace Waypoint.Infrastructure.Pay;

public sealed class SimulatedPaymentOptions
{
    /// <summary>Payments whose beneficiary name contains this text are declined (handy for demos). Empty = never.</summary>
    public string DeclineBeneficiaryContaining { get; set; } = "";
}

public enum SimulatedOutcome
{
    Succeed,
    /// <summary>A definite "no" from the provider (closed account, compliance hold). Nothing moves; the payment is marked failed.</summary>
    Decline,
    /// <summary>No answer (timeout / 5xx). The caller cannot know whether money moved and must retry with the same key.</summary>
    Timeout,
    /// <summary>The nasty one: the money DID move, but the response was lost. Only the idempotency key saves us on the retry.</summary>
    SucceedThenLoseResponse,
}

/// <summary>
/// The simulated provider's memory, shared by every request (singleton), like the real provider's servers would be.
/// It is what makes the simulation honest about idempotency: a key that was already executed returns the stored
/// result and is never executed again. Tests script outcomes per idempotency key.
/// </summary>
public sealed class SimulatedPaymentLedger
{
    private readonly ConcurrentDictionary<string, PaymentResult> _executed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<SimulatedOutcome>> _scripts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);

    /// <summary>Queues outcomes for the next calls with this key; afterwards the default (succeed) applies.</summary>
    public void Script(string idempotencyKey, params SimulatedOutcome[] outcomes)
    {
        var queue = _scripts.GetOrAdd(idempotencyKey, _ => new ConcurrentQueue<SimulatedOutcome>());
        foreach (var outcome in outcomes)
        {
            queue.Enqueue(outcome);
        }
    }

    /// <summary>How many times the provider was called with this key (including retries).</summary>
    public int CallCount(string idempotencyKey) => _calls.GetValueOrDefault(idempotencyKey);

    /// <summary>True if money moved for this key. It can be true at most once per key — that is the whole point.</summary>
    public bool WasExecuted(string idempotencyKey) => _executed.ContainsKey(idempotencyKey);

    public int ExecutedCount => _executed.Count;

    internal PaymentResult Send(PaymentInstruction instruction, SimulatedPaymentOptions options)
    {
        _calls.AddOrUpdate(instruction.IdempotencyKey, 1, (_, count) => count + 1);

        // Idempotent replay: the provider recognises the key and repeats its earlier answer.
        if (_executed.TryGetValue(instruction.IdempotencyKey, out var earlier))
        {
            return earlier;
        }

        var outcome = _scripts.TryGetValue(instruction.IdempotencyKey, out var script) && script.TryDequeue(out var scripted)
            ? scripted
            : options.DeclineBeneficiaryContaining is { Length: > 0 } marker && instruction.BeneficiaryName.Contains(marker, StringComparison.OrdinalIgnoreCase)
                ? SimulatedOutcome.Decline
                : SimulatedOutcome.Succeed;

        switch (outcome)
        {
            case SimulatedOutcome.Decline:
                // A decline is NOT remembered: nothing happened, and a retry is a fresh attempt.
                return PaymentResult.Declined("beneficiary_account_rejected", "The beneficiary bank rejected the transfer. Check the bank details and retry.");
            case SimulatedOutcome.Timeout:
                throw new TimeoutException("The payment provider did not answer in time.");
            default:
                var result = _executed.GetOrAdd(instruction.IdempotencyKey, key => PaymentResult.Success(Reference(key)));
                if (outcome == SimulatedOutcome.SucceedThenLoseResponse)
                {
                    throw new TimeoutException("The payment provider accepted the payment but the response was lost.");
                }

                return result;
        }
    }

    /// <summary>Deterministic: the same key always yields the same reference, so tests can assert on it.</summary>
    private static string Reference(string idempotencyKey) =>
        "SIM-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey)))[..16];
}

/// <summary>
/// Stand-in for a payout provider. Deterministic and instant. What a real integration changes is described in
/// docs/journal/23-contractor-invoices-and-payments.md (asynchronous settlement, webhooks, reconciliation).
/// </summary>
public sealed class SimulatedPaymentGateway(SimulatedPaymentLedger ledger, IOptions<SimulatedPaymentOptions> options, ILogger<SimulatedPaymentGateway> logger) : IPaymentGateway, IScoped
{
    public Task<PaymentResult> SendAsync(PaymentInstruction instruction, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = ledger.Send(instruction, options.Value);
        logger.LogInformation("Simulated payment {Key}: {Amount} to {Beneficiary} → {Outcome}", instruction.IdempotencyKey, instruction.Amount, instruction.BeneficiaryName, result.Succeeded ? result.ProviderReference : result.FailureCode);
        return Task.FromResult(result);
    }
}

/// <summary>
/// Gap-free document numbers. One atomic statement creates the counter row or increments it and returns the new
/// value. The row lock it takes is held until the surrounding transaction ends, so:
///  - a concurrent issuer WAITS, then gets the next number (no duplicates);
///  - if this transaction rolls back, the increment rolls back with it (no gaps).
/// A database SEQUENCE would be simpler but is deliberately non-transactional: every rollback burns a number.
/// </summary>
public sealed class InvoiceNumberAllocator(AppDbContext db, ITenantContext tenant, TimeProvider clock) : IInvoiceNumberAllocator, IScoped
{
    public async Task<long> NextAsync(string series, CancellationToken ct)
    {
        var organizationId = tenant.OrganizationId ?? throw new InvalidOperationException("Invoice numbers need a tenant.");
        var transaction = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Invoice numbers must be allocated inside the transaction that saves the invoice (IAppDb.InTransactionAsync).");

        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText =
            """
            INSERT INTO invoice_counters (id, organization_id, series, last_number, created_at, updated_at)
            VALUES (@id, @organization, @series, 1, @now, @now)
            ON CONFLICT (organization_id, series)
            DO UPDATE SET last_number = invoice_counters.last_number + 1, updated_at = EXCLUDED.updated_at
            RETURNING last_number
            """;
        Add("id", Guid.CreateVersion7());
        Add("organization", organizationId);
        Add("series", series);
        Add("now", clock.GetUtcNow());
        return (long)(await command.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("The counter statement returned nothing."));

        void Add(string name, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }
}

public sealed class PayModuleInstaller : IModuleInstaller
{
    public void Install(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<SimulatedPaymentOptions>(configuration.GetSection("Payments:Simulated"));
        services.AddSingleton<SimulatedPaymentLedger>();
    }
}
