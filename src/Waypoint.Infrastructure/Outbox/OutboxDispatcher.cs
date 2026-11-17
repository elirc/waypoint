using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Platform;
using Waypoint.Infrastructure.Persistence;

namespace Waypoint.Infrastructure.Outbox;

public sealed class OutboxOptions
{
    /// <summary>Turn the background poller off in tests and drive <see cref="OutboxDispatcher.DispatchPendingAsync"/> by hand.</summary>
    public bool Enabled { get; set; } = true;

    public int PollSeconds { get; set; } = 2;

    public int BatchSize { get; set; } = 50;
}

/// <summary>
/// Delivers committed domain events to <see cref="IOutboxSubscriber"/>s, at least once.
/// Each message is processed in its own scope and transaction: the subscribers' database effects and the
/// "processed" flag commit together, and <c>FOR UPDATE SKIP LOCKED</c> lets several app instances share the queue.
/// </summary>
public sealed class OutboxDispatcher(IServiceScopeFactory scopeFactory, TimeProvider clock, ILogger<OutboxDispatcher> logger)
{
    public async Task<int> DispatchPendingAsync(int batchSize = 50, CancellationToken ct = default)
    {
        List<Guid> due;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = clock.GetUtcNow();
            due = await db.Set<OutboxMessage>()
                .Where(m => m.ProcessedAt == null && m.Attempts < OutboxMessage.MaxAttempts && m.NextAttemptAt <= now)
                .OrderBy(m => m.OccurredAt).ThenBy(m => m.Position).ThenBy(m => m.Id)
                .Take(batchSize)
                .Select(m => m.Id)
                .ToListAsync(ct);
        }

        var processed = 0;
        foreach (var id in due)
        {
            if (await ProcessAsync(id, ct))
            {
                processed++;
            }
        }

        return processed;
    }

    private async Task<bool> ProcessAsync(Guid messageId, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var message = (await db.Set<OutboxMessage>()
                .FromSql($"SELECT * FROM outbox_messages WHERE id = {messageId} AND processed_at IS NULL FOR UPDATE SKIP LOCKED")
                .ToListAsync(ct)).FirstOrDefault();
            if (message is null)
            {
                return false; // Another instance has it, or it is already done.
            }

            var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
            using var pin = message.OrganizationId is { } organizationId ? tenant.Use(organizationId) : null;
            var envelope = new OutboxEnvelope(message.Id, message.OrganizationId, message.EventType, message.PayloadJson, message.OccurredAt);
            foreach (var subscriber in scope.ServiceProvider.GetServices<IOutboxSubscriber>())
            {
                if (subscriber.Handles(message.EventType))
                {
                    await subscriber.HandleAsync(envelope, ct);
                }
            }

            message.MarkProcessed(clock.GetUtcNow());
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Outbox message {MessageId} failed", messageId);
            await RecordFailureAsync(messageId, ex, ct);
            return false;
        }
    }

    private async Task RecordFailureAsync(Guid messageId, Exception error, CancellationToken ct)
    {
        // Fresh scope: the failed one may hold half-applied tracked changes that must not be saved.
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var message = await db.Set<OutboxMessage>().FirstOrDefaultAsync(m => m.Id == messageId && m.ProcessedAt == null, ct);
        if (message is null)
        {
            return;
        }

        message.MarkFailed(error.Message, clock.GetUtcNow());
        if (message.IsDead)
        {
            logger.LogCritical("Outbox message {MessageId} ({EventType}) is dead after {Attempts} attempts", message.Id, message.EventType, message.Attempts);
        }

        await db.SaveChangesAsync(ct);
    }
}

public sealed class OutboxWorker(OutboxDispatcher dispatcher, IOptions<OutboxOptions> options, ILogger<OutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollSeconds)));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    // Drain: keep going while full batches come back.
                    while (await dispatcher.DispatchPendingAsync(options.Value.BatchSize, stoppingToken) >= options.Value.BatchSize)
                    {
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Outbox poll failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
