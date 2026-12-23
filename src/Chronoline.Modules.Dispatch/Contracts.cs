using Chronoline.Modules.Configuration;

namespace Chronoline.Modules.Dispatch;

/// <summary>
/// Message broker abstraction. One implementation per BrokerKind;
/// add Kafka/SQS later by implementing this interface and registering it.
/// </summary>
public interface IMessageBroker
{
    BrokerKind Kind { get; }

    Task PublishAsync(DestinationSnapshot destination, string payloadJson, CancellationToken ct = default);
}

public sealed record DispatchAttemptDto(
    Guid Id,
    Guid EventId,
    string DestinationName,
    DestinationKind Kind,
    int AttemptNumber,
    DateTimeOffset StartedAt,
    long DurationMs,
    bool Success,
    int? StatusCode,
    string? ResponseBody,
    string? Error);

/// <summary>Read contract used by the Timeline module.</summary>
public interface IAttemptQuery
{
    Task<IReadOnlyList<DispatchAttemptDto>> GetAttemptsAsync(
        IReadOnlyCollection<Guid> eventIds, CancellationToken ct = default);
}

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";
    public string HostName { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string UserName { get; set; } = "chronoline";
    public string Password { get; set; } = "chronoline";
    public string VirtualHost { get; set; } = "/";
}

public sealed class DispatchOptions
{
    public const string SectionName = "Dispatch";
    public int PollIntervalSeconds { get; set; } = 2;
    public int BatchSize { get; set; } = 20;
    public int CallbackTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// How long a claim may stay Processing before another instance may
    /// reclaim the row (crashed-instance recovery). Must exceed the worst
    /// time to process one claimed batch.
    /// </summary>
    public int ClaimVisibilityTimeoutSeconds { get; set; } = 600;

    /// <summary>Optional stable instance id; defaults to machine/process based.</summary>
    public string? InstanceId { get; set; }

    /// <summary>Maximum number of claimed outbox items dispatched concurrently within a batch.</summary>
    public int MaxDegreeOfParallelism { get; set; } = 4;

    /// <summary>
    /// When false (default), callback URLs and DNS resolutions pointing to
    /// private, loopback, or link-local IP ranges are blocked to prevent SSRF.
    /// </summary>
    public bool AllowPrivateCallbackAddresses { get; set; }
}

public sealed class RetentionOptions
{
    public const string SectionName = "Retention";

    /// <summary>Opt-in background cleanup of finished outbox rows and old dispatch attempts.</summary>
    public bool Enabled { get; set; }

    /// <summary>Delete Completed outbox rows older than this many days (0 disables).</summary>
    public int CompletedOutboxRetentionDays { get; set; } = 30;

    /// <summary>Delete Discarded outbox rows older than this many days (0 disables).</summary>
    public int DiscardedOutboxRetentionDays { get; set; } = 30;

    /// <summary>Delete dispatch attempt history rows older than this many days (0 disables).</summary>
    public int DispatchAttemptsRetentionDays { get; set; } = 90;

    /// <summary>Interval between cleanup runs in minutes.</summary>
    public int IntervalMinutes { get; set; } = 60;

    /// <summary>Maximum rows deleted per batch to avoid long table locks.</summary>
    public int BatchSize { get; set; } = 1000;
}

public sealed record RetentionCleanupResult(int OutboxRowsDeleted, int AttemptRowsDeleted);

/// <summary>One failed dispatch attempt, for the ops error list.</summary>
public sealed record OpsErrorDto(
    Guid AttemptId,
    Guid OutboxId,
    Guid EventId,
    string DestinationName,
    DestinationKind Kind,
    int AttemptNumber,
    DateTimeOffset StartedAt,
    long DurationMs,
    int? StatusCode,
    string? Error);

/// <summary>Dead letter detail: the letter, the event payload and attempt history.</summary>
public sealed record DeadLetterDetailDto(
    Ingestion.DeadLetterDto Letter,
    System.Text.Json.JsonElement Payload,
    IReadOnlyList<DispatchAttemptDto> Attempts);

/// <summary>
/// Ops read/action contract for the dashboard. Reads compose the Dispatch
/// attempt history with Ingestion outbox/event contracts.
/// </summary>
public interface IOpsService
{
    Task<Ingestion.OutboxStatsDto> GetOutboxStatsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<OpsErrorDto>> ListRecentErrorsAsync(
        int take = 50, string? destination = null, DestinationKind? kind = null,
        CancellationToken ct = default);
    Task<IReadOnlyList<Ingestion.DeadLetterDto>> ListDeadLettersAsync(int take = 100, CancellationToken ct = default);
    Task<DeadLetterDetailDto?> GetDeadLetterAsync(Guid outboxId, CancellationToken ct = default);
    Task<bool> RequeueDeadLetterAsync(Guid outboxId, CancellationToken ct = default);
    Task<bool> DiscardDeadLetterAsync(Guid outboxId, CancellationToken ct = default);
}
