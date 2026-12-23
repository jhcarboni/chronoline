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

    /// <summary>Retries exhausted (or non-retryable): the dead-letter state.</summary>
    Failed = 3,

    /// <summary>Dead letter discarded by an operator from the ops dashboard.</summary>
    Discarded = 4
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
    int Attempts,
    int Generation = 0);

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
///
/// Claiming is multi-instance safe: rows are claimed with
/// SELECT ... FOR UPDATE SKIP LOCKED, stamped with the claiming instance id,
/// and only that instance may finalize them. A Processing row whose claim is
/// older than the visibility timeout (crashed instance) becomes claimable again.
/// </summary>
public interface IOutboxStore
{
    /// <summary>
    /// Atomically claims up to <paramref name="batchSize"/> due items for
    /// <paramref name="instanceId"/>, including stale Processing rows whose
    /// claim is older than <paramref name="claimVisibilityTimeout"/>.
    /// </summary>
    Task<IReadOnlyList<OutboxItem>> ClaimDueAsync(
        int batchSize, string instanceId, TimeSpan claimVisibilityTimeout,
        CancellationToken ct = default);

    /// <summary>Finalizes a claimed item. Returns false if the claim was lost.</summary>
    Task<bool> MarkCompletedAsync(Guid outboxId, string instanceId, CancellationToken ct = default);
    Task<bool> MarkRetryAsync(Guid outboxId, string instanceId, DateTimeOffset nextAttemptAt, string error, CancellationToken ct = default);
    Task<bool> MarkFailedAsync(Guid outboxId, string instanceId, string error, CancellationToken ct = default);
}

/// <summary>Outbox health snapshot for the ops dashboard.</summary>
public sealed record OutboxStatsDto(
    int Pending,
    int Processing,
    int Completed,
    int Failed,
    int Discarded,
    DateTimeOffset? OldestPendingCreatedAt,
    int CompletedLastHour,
    int CompletedLast24Hours,
    double AverageAttempts);

/// <summary>One dead letter (Failed outbox row) with its event context.</summary>
public sealed record DeadLetterDto(
    Guid OutboxId,
    Guid EventId,
    string Domain,
    string ExternalId,
    string EventType,
    DateTimeOffset OccurredAt,
    string DestinationName,
    DestinationKind DestinationKind,
    int Attempts,
    int Generation,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FailedAt);

/// <summary>
/// Ops read/action contract over the outbox, used by the Dispatch module's
/// ops service. Requeue/discard are conditional updates on Status=Failed,
/// so concurrent operators cannot double-apply them.
/// </summary>
public interface IOutboxOpsStore
{
    Task<OutboxStatsDto> GetStatsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DeadLetterDto>> ListDeadLettersAsync(int take = 100, CancellationToken ct = default);
    Task<DeadLetterDto?> GetDeadLetterAsync(Guid outboxId, CancellationToken ct = default);

    /// <summary>
    /// Failed -&gt; Pending, due immediately, Attempts reset to 0 and
    /// Generation incremented (attempt history keeps the old rows).
    /// Returns false if the row is not currently Failed.
    /// </summary>
    Task<bool> RequeueDeadLetterAsync(Guid outboxId, CancellationToken ct = default);

    /// <summary>Failed -&gt; Discarded. Returns false if not currently Failed.</summary>
    Task<bool> DiscardDeadLetterAsync(Guid outboxId, CancellationToken ct = default);
}

/// <summary>Bounded-batch cleanup contract for Completed and Discarded outbox rows.</summary>
public interface IOutboxRetentionStore
{
    /// <summary>
    /// Deletes up to <paramref name="batchSize"/> Completed or Discarded outbox rows
    /// older than their respective cutoffs. Pending, Processing, and Failed (DLQ)
    /// rows are never deleted.
    /// </summary>
    Task<int> PurgeAsync(
        DateTimeOffset? completedBefore,
        DateTimeOffset? discardedBefore,
        int batchSize,
        CancellationToken ct = default);
}
