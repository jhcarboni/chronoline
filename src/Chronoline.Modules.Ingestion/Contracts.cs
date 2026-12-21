using System.Text.Json;
using Chronoline.Modules.Configuration;

namespace Chronoline.Modules.Ingestion;

/// <summary>Request to register an event. Payload is arbitrary JSON.</summary>
public sealed record RegisterEventRequest(
    string Domain,
    string ExternalId,
    string EventType,
    DateTimeOffset OccurredAt,
    JsonElement Payload,
    string? IdempotencyKey = null);

public sealed record RegisterEventResult(
    Guid EventId,
    bool AlreadyExisted,
    int DestinationsQueued);

public sealed record EventDto(
    Guid Id,
    string Domain,
    string ExternalId,
    string EventType,
    DateTimeOffset OccurredAt,
    DateTimeOffset ReceivedAt,
    JsonElement Payload);

public enum OutboxStatus
{
    Pending = 0,
    Processing = 1,
    Completed = 2,
    Failed = 3
}

/// <summary>One queued dispatch, as consumed by the Dispatch module.</summary>
public sealed record OutboxItem(
    Guid Id,
    Guid EventId,
    string Domain,
    string ExternalId,
    string EventType,
    DateTimeOffset OccurredAt,
    string PayloadJson,
    DestinationSnapshot Destination,
    int Attempts);

/// <summary>Public contract of the Ingestion module.</summary>
public interface IEventIngestionService
{
    Task<RegisterEventResult> RegisterAsync(RegisterEventRequest request, CancellationToken ct = default);
}

/// <summary>Read contract used by the Timeline module.</summary>
public interface IEventQuery
{
    Task<IReadOnlyList<EventDto>> GetTimelineAsync(string domain, string externalId, int take = 100, CancellationToken ct = default);
    Task<EventDto?> GetByIdAsync(Guid eventId, CancellationToken ct = default);
}

/// <summary>
/// Outbox contract used by the Dispatch module. The outbox rows are written
/// by Ingestion in the same transaction as the event (transactional outbox),
/// which is what makes immediate dispatch reliable.
/// </summary>
public interface IOutboxStore
{
    /// <summary>Claims up to <paramref name="batchSize"/> due items, marking them Processing.</summary>
    Task<IReadOnlyList<OutboxItem>> ClaimDueAsync(int batchSize, CancellationToken ct = default);
    Task MarkCompletedAsync(Guid outboxId, CancellationToken ct = default);
    Task MarkRetryAsync(Guid outboxId, DateTimeOffset nextAttemptAt, string error, CancellationToken ct = default);
    Task MarkFailedAsync(Guid outboxId, string error, CancellationToken ct = default);
}
