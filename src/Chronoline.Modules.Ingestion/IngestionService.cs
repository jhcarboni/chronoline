using System.Text.Json;
using Chronoline.Modules.Configuration;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Chronoline.Modules.Ingestion;

public sealed class IngestionService(
    IngestionDbContext db,
    IConfigurationService configuration,
    IClock clock,
    ILogger<IngestionService> logger) : IEventIngestionService, IEventQuery, IOutboxStore, IOutboxOpsStore, IOutboxRetentionStore
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<RegisterEventResult> RegisterAsync(RegisterEventRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExternalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.EventType);

        var domain = request.Domain.Trim();
        var eventType = request.EventType.Trim();
        var idempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? null
            : request.IdempotencyKey.Trim();
        var now = clock.UtcNow;

        if (idempotencyKey is not null)
        {
            var existing = await db.Events
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.IdempotencyKey == idempotencyKey, ct);
            if (existing is not null)
            {
                ChronolineMetrics.RecordEventIngested(domain, eventType, replayed: true);
                logger.LogInformation(
                    "Idempotent replay for key {IdempotencyKey}; returning event {EventId}",
                    idempotencyKey, existing.Id);
                return new RegisterEventResult(existing.Id, AlreadyExisted: true, DestinationsQueued: 0);
            }
        }

        var destinations = await configuration.GetDestinationsAsync(domain, eventType, ct);

        var record = new EventRecord
        {
            Id = Guid.NewGuid(),
            Domain = domain,
            ExternalId = request.ExternalId.Trim(),
            EventType = eventType,
            OccurredAt = request.OccurredAt,
            ReceivedAt = now,
            PayloadJson = request.Payload.ValueKind == JsonValueKind.Undefined
                ? "{}"
                : request.Payload.GetRawText(),
            IdempotencyKey = idempotencyKey
        };
        db.Events.Add(record);

        // Transactional outbox: event + dispatch intents in one SaveChanges.
        foreach (var destination in destinations)
        {
            db.Outbox.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                EventId = record.Id,
                DestinationSnapshotJson = JsonSerializer.Serialize(destination, SnapshotJsonOptions),
                Status = OutboxStatus.Pending,
                Attempts = 0,
                NextAttemptAt = now,
                CreatedAt = now
            });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (idempotencyKey is not null && IsUniqueViolation(ex))
        {
            // Another concurrent request with the same Idempotency-Key won the
            // unique index race. Detach our failed entities and return the winner.
            db.ChangeTracker.Clear();

            var existing = await db.Events
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.IdempotencyKey == idempotencyKey, ct);
            if (existing is not null)
            {
                ChronolineMetrics.RecordEventIngested(domain, eventType, replayed: true);
                logger.LogInformation(
                    "Concurrent idempotent replay for key {IdempotencyKey}; returning event {EventId}",
                    idempotencyKey, existing.Id);
                return new RegisterEventResult(existing.Id, AlreadyExisted: true, DestinationsQueued: 0);
            }

            throw;
        }

        ChronolineMetrics.RecordEventIngested(domain, eventType, replayed: false);
        logger.LogInformation(
            "Registered event {EventId} {Domain}/{EventType} for external id {ExternalId}; {DestinationCount} destination(s) queued",
            record.Id, domain, eventType, record.ExternalId, destinations.Count);

        return new RegisterEventResult(record.Id, AlreadyExisted: false, destinations.Count);
    }

    public async Task<IReadOnlyList<EventDto>> GetTimelineAsync(
        string domain, string externalId, int take = 100, CancellationToken ct = default)
    {
        var events = await db.Events
            .Where(x => x.Domain == domain && x.ExternalId == externalId)
            .OrderBy(x => x.OccurredAt).ThenBy(x => x.ReceivedAt)
            .Take(Math.Clamp(take, 1, 1000))
            .AsNoTracking()
            .ToListAsync(ct);
        return events.Select(ToDto).ToList();
    }

    public async Task<EventDto?> GetByIdAsync(Guid eventId, CancellationToken ct = default)
    {
        var record = await db.Events.AsNoTracking().FirstOrDefaultAsync(x => x.Id == eventId, ct);
        return record is null ? null : ToDto(record);
    }

    public async Task<IReadOnlyList<OutboxItem>> ClaimDueAsync(
        int batchSize, string instanceId, TimeSpan claimVisibilityTimeout,
        CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var staleBefore = now - claimVisibilityTimeout;
        List<OutboxMessage> claimed;

        if (IsNpgsql)
        {
            // Multi-instance claim: lock due rows (and stale claims left by
            // crashed instances), skipping rows other instances hold, and
            // stamp them with this instance id in the same statement.
            // Table/column names match the EF model (schema "ingestion",
            // table "Outbox", quoted PascalCase columns, Status as int:
            // 0=Pending, 1=Processing).
            claimed = await db.Outbox.FromSqlRaw(
                    """
                    WITH due AS (
                        SELECT "Id" FROM ingestion."Outbox"
                        WHERE ("Status" = 0 AND "NextAttemptAt" <= {0})
                           OR ("Status" = 1 AND "ClaimedAt" IS NOT NULL AND "ClaimedAt" < {1})
                        ORDER BY "NextAttemptAt"
                        LIMIT {2}
                        FOR UPDATE SKIP LOCKED
                    )
                    UPDATE ingestion."Outbox" AS o
                    SET "Status" = 1, "ClaimedAt" = {0}, "ClaimedBy" = {3}
                    FROM due
                    WHERE o."Id" = due."Id"
                    RETURNING o.*
                    """,
                    now, staleBefore, batchSize, instanceId)
                .AsNoTracking()
                .ToListAsync(ct);
        }
        else
        {
            // Non-PostgreSQL fallback (unit tests on the in-memory provider):
            // same semantics, no row locking.
            claimed = await db.Outbox
                .Where(x => (x.Status == OutboxStatus.Pending && x.NextAttemptAt <= now)
                            || (x.Status == OutboxStatus.Processing
                                && x.ClaimedAt != null && x.ClaimedAt < staleBefore))
                .OrderBy(x => x.NextAttemptAt)
                .Take(batchSize)
                .ToListAsync(ct);

            foreach (var message in claimed)
            {
                message.Status = OutboxStatus.Processing;
                message.ClaimedAt = now;
                message.ClaimedBy = instanceId;
            }
            if (claimed.Count > 0)
                await db.SaveChangesAsync(ct);
        }

        if (claimed.Count == 0) return [];

        var eventIds = claimed.Select(x => x.EventId).Distinct().ToList();
        var events = await db.Events
            .Where(x => eventIds.Contains(x.Id))
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, ct);

        return claimed
            .Where(x => events.ContainsKey(x.EventId))
            .OrderBy(x => x.NextAttemptAt)
            .Select(x =>
            {
                var e = events[x.EventId];
                var snapshot = JsonSerializer.Deserialize<DestinationSnapshot>(
                    x.DestinationSnapshotJson, SnapshotJsonOptions)!;
                return new OutboxItem(
                    x.Id, e.Id, e.Domain, e.ExternalId, e.EventType, e.OccurredAt,
                    e.PayloadJson, snapshot, x.Attempts, x.Generation);
            })
            .ToList();
    }

    public Task<bool> MarkCompletedAsync(Guid outboxId, string instanceId, CancellationToken ct = default) =>
        FinalizeClaimAsync(outboxId, instanceId, OutboxStatus.Completed,
            nextAttemptAt: null, completedAt: clock.UtcNow, lastError: null, ct);

    public Task<bool> MarkRetryAsync(
        Guid outboxId, string instanceId, DateTimeOffset nextAttemptAt, string error,
        CancellationToken ct = default) =>
        FinalizeClaimAsync(outboxId, instanceId, OutboxStatus.Pending,
            nextAttemptAt, completedAt: null, Truncate(error), ct);

    public Task<bool> MarkFailedAsync(Guid outboxId, string instanceId, string error, CancellationToken ct = default) =>
        FinalizeClaimAsync(outboxId, instanceId, OutboxStatus.Failed,
            nextAttemptAt: null, completedAt: clock.UtcNow, Truncate(error), ct);

    /// <summary>
    /// Conditional finalize: only the instance holding the claim (row still
    /// Processing and ClaimedBy == instanceId) may move the row out of
    /// Processing. Returns false when the claim was lost (e.g. the row was
    /// reclaimed after the visibility timeout).
    /// </summary>
    private async Task<bool> FinalizeClaimAsync(
        Guid outboxId, string instanceId, OutboxStatus status,
        DateTimeOffset? nextAttemptAt, DateTimeOffset? completedAt, string? lastError,
        CancellationToken ct)
    {
        if (IsNpgsql)
        {
            var query = db.Outbox.Where(x => x.Id == outboxId
                                             && x.Status == OutboxStatus.Processing
                                             && x.ClaimedBy == instanceId);
            var rows = nextAttemptAt is { } retryAt
                ? await query.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, status)
                    .SetProperty(x => x.Attempts, x => x.Attempts + 1)
                    .SetProperty(x => x.NextAttemptAt, retryAt)
                    .SetProperty(x => x.CompletedAt, completedAt)
                    .SetProperty(x => x.LastError, lastError)
                    .SetProperty(x => x.ClaimedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.ClaimedBy, (string?)null), ct)
                : await query.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, status)
                    .SetProperty(x => x.Attempts, x => x.Attempts + 1)
                    .SetProperty(x => x.CompletedAt, completedAt)
                    .SetProperty(x => x.LastError, lastError)
                    .SetProperty(x => x.ClaimedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.ClaimedBy, (string?)null), ct);
            return rows == 1;
        }

        var message = await db.Outbox.FirstOrDefaultAsync(x => x.Id == outboxId, ct);
        if (message is null
            || message.Status != OutboxStatus.Processing
            || message.ClaimedBy != instanceId)
            return false;

        message.Status = status;
        message.Attempts++;
        if (nextAttemptAt is { } at) message.NextAttemptAt = at;
        message.CompletedAt = completedAt;
        message.LastError = lastError;
        message.ClaimedAt = null;
        message.ClaimedBy = null;
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ---- Ops (dashboard) ----

    public async Task<OutboxStatsDto> GetStatsAsync(CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var byStatus = await db.Outbox
            .GroupBy(x => x.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .AsNoTracking()
            .ToListAsync(ct);
        int Count(OutboxStatus status) =>
            byStatus.FirstOrDefault(x => x.Status == status)?.Count ?? 0;

        var oldestPending = await db.Outbox
            .Where(x => x.Status == OutboxStatus.Pending)
            .OrderBy(x => x.CreatedAt)
            .Select(x => (DateTimeOffset?)x.CreatedAt)
            .FirstOrDefaultAsync(ct);

        var completedLastHour = await db.Outbox.CountAsync(
            x => x.Status == OutboxStatus.Completed && x.CompletedAt >= now.AddHours(-1), ct);
        var completedLast24Hours = await db.Outbox.CountAsync(
            x => x.Status == OutboxStatus.Completed && x.CompletedAt >= now.AddHours(-24), ct);

        var attempted = db.Outbox.Where(x => x.Attempts > 0);
        var averageAttempts = await attempted.AnyAsync(ct)
            ? await attempted.AverageAsync(x => (double)x.Attempts, ct)
            : 0d;

        return new OutboxStatsDto(
            Count(OutboxStatus.Pending),
            Count(OutboxStatus.Processing),
            Count(OutboxStatus.Completed),
            Count(OutboxStatus.Failed),
            Count(OutboxStatus.Discarded),
            oldestPending,
            completedLastHour,
            completedLast24Hours,
            averageAttempts);
    }

    public async Task<IReadOnlyList<DeadLetterDto>> ListDeadLettersAsync(
        int take = 100, CancellationToken ct = default)
    {
        var rows = await db.Outbox
            .Where(x => x.Status == OutboxStatus.Failed)
            .OrderByDescending(x => x.CompletedAt)
            .Take(Math.Clamp(take, 1, 500))
            .AsNoTracking()
            .ToListAsync(ct);
        return await ToDeadLettersAsync(rows, ct);
    }

    public async Task<DeadLetterDto?> GetDeadLetterAsync(Guid outboxId, CancellationToken ct = default)
    {
        var row = await db.Outbox.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == outboxId && x.Status == OutboxStatus.Failed, ct);
        if (row is null) return null;
        var list = await ToDeadLettersAsync([row], ct);
        return list.FirstOrDefault();
    }

    public async Task<bool> RequeueDeadLetterAsync(Guid outboxId, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        if (IsNpgsql)
        {
            var rows = await db.Outbox
                .Where(x => x.Id == outboxId && x.Status == OutboxStatus.Failed)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, OutboxStatus.Pending)
                    .SetProperty(x => x.Attempts, 0)
                    .SetProperty(x => x.Generation, x => x.Generation + 1)
                    .SetProperty(x => x.NextAttemptAt, now)
                    .SetProperty(x => x.CompletedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.LastError, (string?)null)
                    .SetProperty(x => x.ClaimedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.ClaimedBy, (string?)null), ct);
            return rows == 1;
        }

        var message = await db.Outbox.FirstOrDefaultAsync(x => x.Id == outboxId, ct);
        if (message is null || message.Status != OutboxStatus.Failed) return false;
        message.Status = OutboxStatus.Pending;
        message.Attempts = 0;
        message.Generation++;
        message.NextAttemptAt = now;
        message.CompletedAt = null;
        message.LastError = null;
        message.ClaimedAt = null;
        message.ClaimedBy = null;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> DiscardDeadLetterAsync(Guid outboxId, CancellationToken ct = default)
    {
        if (IsNpgsql)
        {
            var rows = await db.Outbox
                .Where(x => x.Id == outboxId && x.Status == OutboxStatus.Failed)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, OutboxStatus.Discarded), ct);
            return rows == 1;
        }

        var message = await db.Outbox.FirstOrDefaultAsync(x => x.Id == outboxId, ct);
        if (message is null || message.Status != OutboxStatus.Failed) return false;
        message.Status = OutboxStatus.Discarded;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<IReadOnlyList<DeadLetterDto>> ToDeadLettersAsync(
        IReadOnlyList<OutboxMessage> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return [];
        var eventIds = rows.Select(x => x.EventId).Distinct().ToList();
        var events = await db.Events
            .Where(x => eventIds.Contains(x.Id))
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, ct);

        return rows
            .Where(x => events.ContainsKey(x.EventId))
            .Select(x =>
            {
                var e = events[x.EventId];
                var snapshot = JsonSerializer.Deserialize<DestinationSnapshot>(
                    x.DestinationSnapshotJson, SnapshotJsonOptions)!;
                return new DeadLetterDto(
                    x.Id, e.Id, e.Domain, e.ExternalId, e.EventType, e.OccurredAt,
                    snapshot.Name, snapshot.Kind, x.Attempts, x.Generation,
                    x.LastError, x.CreatedAt, x.CompletedAt);
            })
            .ToList();
    }

    public async Task<int> PurgeAsync(
        DateTimeOffset? completedBefore,
        DateTimeOffset? discardedBefore,
        int batchSize,
        CancellationToken ct = default)
    {
        if (completedBefore is null && discardedBefore is null)
            return 0;

        var limit = Math.Clamp(batchSize, 1, 10_000);
        var query = db.Outbox.AsNoTracking().Where(x =>
            (completedBefore != null
             && x.Status == OutboxStatus.Completed
             && x.CompletedAt != null
             && x.CompletedAt < completedBefore)
            || (discardedBefore != null
                && x.Status == OutboxStatus.Discarded
                && ((x.CompletedAt != null && x.CompletedAt < discardedBefore)
                    || (x.CompletedAt == null && x.CreatedAt < discardedBefore))));

        var ids = await query
            .OrderBy(x => x.CompletedAt)
            .Select(x => x.Id)
            .Take(limit)
            .ToListAsync(ct);

        if (ids.Count == 0)
            return 0;

        if (IsNpgsql)
            return await db.Outbox.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync(ct);

        var entities = await db.Outbox.Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        db.Outbox.RemoveRange(entities);
        await db.SaveChangesAsync(ct);
        return entities.Count;
    }

    private bool IsNpgsql =>
        db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private static EventDto ToDto(EventRecord e) => new(
        e.Id, e.Domain, e.ExternalId, e.EventType, e.OccurredAt, e.ReceivedAt,
        JsonDocument.Parse(e.PayloadJson).RootElement.Clone());

    private static string Truncate(string value) =>
        value.Length <= 4000 ? value : value[..4000];
}
