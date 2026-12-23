using System.Diagnostics;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Ingestion;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Chronoline.Modules.Dispatch;

/// <summary>
/// Polls the transactional outbox and dispatches each item to its destination
/// (broker publish or HTTP callback), recording every attempt.
/// </summary>
public sealed class OutboxWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<DispatchOptions> options,
    IClock clock,
    ILogger<OutboxWorker> logger) : BackgroundService
{
    private readonly string _instanceId = string.IsNullOrWhiteSpace(options.Value.InstanceId)
        ? Truncate($"{Environment.MachineName}/{Environment.ProcessId}/{Guid.NewGuid():N}")
        : options.Value.InstanceId;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Chronoline dispatch worker started (instance {InstanceId})", _instanceId);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessBatchAsync(stoppingToken);
                if (processed == 0)
                    await Task.Delay(TimeSpan.FromSeconds(options.Value.PollIntervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Dispatch batch failed; backing off before next poll");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    public async Task<int> ProcessBatchAsync(CancellationToken ct)
    {
        IReadOnlyList<OutboxItem> items;
        await using (var claimScope = scopeFactory.CreateAsyncScope())
        {
            var outbox = claimScope.ServiceProvider.GetRequiredService<IOutboxStore>();
            items = await outbox.ClaimDueAsync(
                options.Value.BatchSize, _instanceId,
                TimeSpan.FromSeconds(options.Value.ClaimVisibilityTimeoutSeconds), ct);
        }

        if (items.Count == 0) return 0;

        var maxParallelism = Math.Max(1, options.Value.MaxDegreeOfParallelism);
        if (maxParallelism == 1 || items.Count == 1)
        {
            foreach (var item in items)
            {
                await using var itemScope = scopeFactory.CreateAsyncScope();
                var outbox = itemScope.ServiceProvider.GetRequiredService<IOutboxStore>();
                await DispatchAsync(itemScope.ServiceProvider, outbox, item, ct);
            }
        }
        else
        {
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = maxParallelism,
                CancellationToken = ct
            };
            await Parallel.ForEachAsync(items, parallelOptions, async (item, token) =>
            {
                await using var itemScope = scopeFactory.CreateAsyncScope();
                var outbox = itemScope.ServiceProvider.GetRequiredService<IOutboxStore>();
                await DispatchAsync(itemScope.ServiceProvider, outbox, item, token);
            });
        }

        return items.Count;
    }

    private async Task DispatchAsync(
        IServiceProvider services, IOutboxStore outbox, OutboxItem item, CancellationToken ct)
    {
        var destination = item.Destination;
        var attemptNumber = item.Attempts + 1;
        var startedAt = clock.UtcNow;
        var stopwatch = Stopwatch.StartNew();

        bool success;
        bool retryable;
        int? statusCode = null;
        string? responseBody = null;
        string? error = null;

        try
        {
            switch (destination.Kind)
            {
                case DestinationKind.Broker:
                {
                    var brokerKind = destination.Broker ?? BrokerKind.RabbitMq;
                    var broker = services.GetServices<IMessageBroker>()
                        .FirstOrDefault(b => b.Kind == brokerKind)
                        ?? throw new InvalidOperationException($"No broker implementation registered for {brokerKind}.");
                    await broker.PublishAsync(destination, item.PayloadJson, ct);
                    success = true;
                    retryable = false;
                    break;
                }
                case DestinationKind.Callback:
                {
                    var executor = services.GetRequiredService<CallbackExecutor>();
                    var result = await executor.ExecuteAsync(destination, item.PayloadJson, ct);
                    success = result.Success;
                    retryable = result.Retryable;
                    statusCode = result.StatusCode;
                    responseBody = result.ResponseBody;
                    error = result.Error;
                    break;
                }
                default:
                    throw new InvalidOperationException($"Unknown destination kind {destination.Kind}.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            success = false;
            retryable = true;
            error = ex.Message;
            logger.LogWarning(ex,
                "Dispatch of event {EventId} to {Destination} failed (attempt {Attempt})",
                item.EventId, destination.Name, attemptNumber);
        }

        stopwatch.Stop();

        var db = services.GetRequiredService<DispatchDbContext>();
        db.Attempts.Add(new DispatchAttempt
        {
            Id = Guid.NewGuid(),
            OutboxMessageId = item.Id,
            EventId = item.EventId,
            DestinationName = destination.Name,
            Kind = destination.Kind,
            AttemptNumber = attemptNumber,
            StartedAt = startedAt,
            DurationMs = stopwatch.ElapsedMilliseconds,
            Success = success,
            StatusCode = statusCode,
            ResponseBody = responseBody,
            Error = error
        });
        await db.SaveChangesAsync(ct);

        if (success)
        {
            ChronolineMetrics.RecordDispatchAttempt(destination.Name, destination.Kind.ToString(), "success", stopwatch.Elapsed.TotalMilliseconds);
            LogIfClaimLost(await outbox.MarkCompletedAsync(item.Id, _instanceId, ct), item);
            logger.LogInformation(
                "Dispatched event {EventId} to {Destination} on attempt {Attempt}",
                item.EventId, destination.Name, attemptNumber);
        }
        else if (retryable && RetryPolicy.CanRetry(attemptNumber, destination.MaxAttempts))
        {
            ChronolineMetrics.RecordDispatchAttempt(destination.Name, destination.Kind.ToString(), "retry", stopwatch.Elapsed.TotalMilliseconds);
            var delay = RetryPolicy.ComputeDelay(attemptNumber, destination.InitialRetryDelaySeconds);
            LogIfClaimLost(await outbox.MarkRetryAsync(item.Id, _instanceId, clock.UtcNow + delay, error ?? "Dispatch failed.", ct), item);
            logger.LogWarning(
                "Dispatch of event {EventId} to {Destination} will retry in {Delay} (attempt {Attempt}/{MaxAttempts})",
                item.EventId, destination.Name, delay, attemptNumber, destination.MaxAttempts);
        }
        else
        {
            ChronolineMetrics.RecordDispatchAttempt(destination.Name, destination.Kind.ToString(), "failed", stopwatch.Elapsed.TotalMilliseconds);
            LogIfClaimLost(await outbox.MarkFailedAsync(item.Id, _instanceId, error ?? "Dispatch failed.", ct), item);
            logger.LogError(
                "Dispatch of event {EventId} to {Destination} failed permanently after {Attempt} attempt(s): {Error}",
                item.EventId, destination.Name, attemptNumber, error);
        }
    }

    private static string Truncate(string value) =>
        value.Length <= 120 ? value : value[..120];

    private void LogIfClaimLost(bool finalized, OutboxItem item)
    {
        if (!finalized)
            logger.LogWarning(
                "Claim lost for outbox {OutboxId} (event {EventId}); another instance owns it now",
                item.Id, item.EventId);
    }
}

public sealed class AttemptQuery(DispatchDbContext db) : IAttemptQuery
{
    public async Task<IReadOnlyList<DispatchAttemptDto>> GetAttemptsAsync(
        IReadOnlyCollection<Guid> eventIds, CancellationToken ct = default)
    {
        if (eventIds.Count == 0) return [];

        var attempts = await db.Attempts
            .Where(x => eventIds.Contains(x.EventId))
            .OrderBy(x => x.StartedAt)
            .AsNoTracking()
            .ToListAsync(ct);

        return attempts.Select(a => new DispatchAttemptDto(
            a.Id, a.EventId, a.DestinationName, a.Kind, a.AttemptNumber,
            a.StartedAt, a.DurationMs, a.Success, a.StatusCode, a.ResponseBody, a.Error)).ToList();
    }
}
