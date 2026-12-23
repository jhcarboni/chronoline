using Chronoline.Modules.Ingestion;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Chronoline.Modules.Dispatch;

/// <summary>
/// Opt-in background cleanup worker that purges aged Completed/Discarded outbox
/// rows and old dispatch attempt records in bounded batches. Timeline events
/// and active/failed (DLQ) outbox rows are never purged.
/// </summary>
public sealed class RetentionCleanupWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<RetentionOptions> options,
    IClock clock,
    ILogger<RetentionCleanupWorker> logger) : BackgroundService
{
    private const int MaxBatchesPerRun = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Retention cleanup worker is disabled (Retention:Enabled = false)");
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Max(1, options.Value.IntervalMinutes));
        logger.LogInformation(
            "Retention cleanup worker started (interval: {Interval}, completed outbox: {CompletedDays}d, discarded outbox: {DiscardedDays}d, attempts: {AttemptsDays}d)",
            interval,
            options.Value.CompletedOutboxRetentionDays,
            options.Value.DiscardedOutboxRetentionDays,
            options.Value.DispatchAttemptsRetentionDays);

        using var timer = new PeriodicTimer(interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Retention cleanup run failed");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<RetentionCleanupResult> RunOnceAsync(CancellationToken ct = default)
    {
        var cfg = options.Value;
        var now = clock.UtcNow;
        var batchSize = Math.Clamp(cfg.BatchSize, 1, 10_000);

        DateTimeOffset? completedCutoff = cfg.CompletedOutboxRetentionDays > 0
            ? now.AddDays(-cfg.CompletedOutboxRetentionDays)
            : null;
        DateTimeOffset? discardedCutoff = cfg.DiscardedOutboxRetentionDays > 0
            ? now.AddDays(-cfg.DiscardedOutboxRetentionDays)
            : null;
        DateTimeOffset? attemptsCutoff = cfg.DispatchAttemptsRetentionDays > 0
            ? now.AddDays(-cfg.DispatchAttemptsRetentionDays)
            : null;

        var totalOutbox = 0;
        var totalAttempts = 0;

        await using var scope = scopeFactory.CreateAsyncScope();

        if (completedCutoff is not null || discardedCutoff is not null)
        {
            var outboxRetention = scope.ServiceProvider.GetRequiredService<IOutboxRetentionStore>();
            for (var i = 0; i < MaxBatchesPerRun; i++)
            {
                var deleted = await outboxRetention.PurgeAsync(completedCutoff, discardedCutoff, batchSize, ct);
                totalOutbox += deleted;
                if (deleted < batchSize) break;
            }
        }

        if (attemptsCutoff is { } cutoff)
        {
            var dispatchDb = scope.ServiceProvider.GetRequiredService<DispatchDbContext>();
            for (var i = 0; i < MaxBatchesPerRun; i++)
            {
                var deleted = await PurgeAttemptsBatchAsync(dispatchDb, cutoff, batchSize, ct);
                totalAttempts += deleted;
                if (deleted < batchSize) break;
            }
        }

        ChronolineMetrics.RecordRetentionPurged("outbox", totalOutbox);
        ChronolineMetrics.RecordRetentionPurged("attempts", totalAttempts);

        if (totalOutbox > 0 || totalAttempts > 0)
        {
            logger.LogInformation(
                "Retention cleanup purged {OutboxRows} outbox row(s) and {AttemptRows} dispatch attempt(s)",
                totalOutbox, totalAttempts);
        }

        return new RetentionCleanupResult(totalOutbox, totalAttempts);
    }

    private static async Task<int> PurgeAttemptsBatchAsync(
        DispatchDbContext db, DateTimeOffset olderThan, int batchSize, CancellationToken ct)
    {
        var ids = await db.Attempts
            .AsNoTracking()
            .Where(x => x.StartedAt < olderThan)
            .OrderBy(x => x.StartedAt)
            .Select(x => x.Id)
            .Take(batchSize)
            .ToListAsync(ct);

        if (ids.Count == 0)
            return 0;

        var isNpgsql = db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;
        if (isNpgsql)
            return await db.Attempts.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync(ct);

        var entities = await db.Attempts.Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        db.Attempts.RemoveRange(entities);
        await db.SaveChangesAsync(ct);
        return entities.Count;
    }
}
