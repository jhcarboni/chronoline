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
}
