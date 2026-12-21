using System.Text.Json;
using Chronoline.Modules.Configuration;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Chronoline.Modules.Ingestion;

public sealed class IngestionService(
    IngestionDbContext db,
    IConfigurationService configuration,
    IClock clock,
    ILogger<IngestionService> logger) : IEventIngestionService, IEventQuery, IOutboxStore
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<RegisterEventResult> RegisterAsync(RegisterEventRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExternalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.EventType);

        var domain = request.Domain.Trim();
        var eventType = request.EventType.Trim();
        var now = clock.UtcNow;

        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            var existing = await db.Events
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.IdempotencyKey == request.IdempotencyKey, ct);
            if (existing is not null)
            {
                logger.LogInformation(
                    "Idempotent replay for key {IdempotencyKey}; returning event {EventId}",
                    request.IdempotencyKey, existing.Id);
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
            IdempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey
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

        await db.SaveChangesAsync(ct);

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

    public async Task<IReadOnlyList<OutboxItem>> ClaimDueAsync(int batchSize, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var due = await db.Outbox
            .Where(x => x.Status == OutboxStatus.Pending && x.NextAttemptAt <= now)
            .OrderBy(x => x.NextAttemptAt)
            .Take(batchSize)
            .ToListAsync(ct);

        if (due.Count == 0) return [];

        foreach (var message in due)
            message.Status = OutboxStatus.Processing;
        await db.SaveChangesAsync(ct);

        var eventIds = due.Select(x => x.EventId).Distinct().ToList();
        var events = await db.Events
            .Where(x => eventIds.Contains(x.Id))
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Id, ct);

        return due
            .Where(x => events.ContainsKey(x.EventId))
            .Select(x =>
            {
                var e = events[x.EventId];
                var snapshot = JsonSerializer.Deserialize<DestinationSnapshot>(
                    x.DestinationSnapshotJson, SnapshotJsonOptions)!;
                return new OutboxItem(
                    x.Id, e.Id, e.Domain, e.ExternalId, e.EventType, e.OccurredAt,
                    e.PayloadJson, snapshot, x.Attempts);
            })
            .ToList();
    }

    public async Task MarkCompletedAsync(Guid outboxId, CancellationToken ct = default)
    {
        var message = await db.Outbox.FirstOrDefaultAsync(x => x.Id == outboxId, ct);
        if (message is null) return;
        message.Status = OutboxStatus.Completed;
        message.Attempts++;
        message.CompletedAt = clock.UtcNow;
        message.LastError = null;
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkRetryAsync(Guid outboxId, DateTimeOffset nextAttemptAt, string error, CancellationToken ct = default)
    {
        var message = await db.Outbox.FirstOrDefaultAsync(x => x.Id == outboxId, ct);
        if (message is null) return;
        message.Status = OutboxStatus.Pending;
        message.Attempts++;
        message.NextAttemptAt = nextAttemptAt;
        message.LastError = Truncate(error);
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkFailedAsync(Guid outboxId, string error, CancellationToken ct = default)
    {
        var message = await db.Outbox.FirstOrDefaultAsync(x => x.Id == outboxId, ct);
        if (message is null) return;
        message.Status = OutboxStatus.Failed;
        message.Attempts++;
        message.CompletedAt = clock.UtcNow;
        message.LastError = Truncate(error);
        await db.SaveChangesAsync(ct);
    }

    private static EventDto ToDto(EventRecord e) => new(
        e.Id, e.Domain, e.ExternalId, e.EventType, e.OccurredAt, e.ReceivedAt,
        JsonDocument.Parse(e.PayloadJson).RootElement.Clone());

    private static string Truncate(string value) =>
        value.Length <= 4000 ? value : value[..4000];
}
