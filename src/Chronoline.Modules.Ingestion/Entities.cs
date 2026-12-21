namespace Chronoline.Modules.Ingestion;

public sealed class EventRecord
{
    public Guid Id { get; set; }
    public string Domain { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }

    /// <summary>Arbitrary JSON payload, stored as jsonb.</summary>
    public string PayloadJson { get; set; } = "{}";

    public string? IdempotencyKey { get; set; }
}

public sealed class OutboxMessage
{
    public Guid Id { get; set; }
    public Guid EventId { get; set; }

    /// <summary>Serialized DestinationSnapshot captured at registration time.</summary>
    public string DestinationSnapshotJson { get; set; } = "{}";

    public OutboxStatus Status { get; set; } = OutboxStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? LastError { get; set; }
}
