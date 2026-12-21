namespace Chronoline.Modules.Configuration;

/// <summary>Where an event can be dispatched to.</summary>
public enum DestinationKind
{
    Broker = 0,
    Callback = 1
}

/// <summary>
/// Supported message brokers. RabbitMQ is the only implementation today;
/// new brokers (Kafka, SQS, ...) are added here plus an IMessageBroker
/// implementation in the Dispatch module.
/// </summary>
public enum BrokerKind
{
    RabbitMq = 0
}

/// <summary>
/// Immutable snapshot of a destination, captured when an event is registered.
/// Dispatch works from the snapshot, so later configuration changes never
/// affect events that are already in flight.
/// </summary>
public sealed record DestinationSnapshot(
    Guid DestinationId,
    string Name,
    DestinationKind Kind,
    BrokerKind? Broker,
    string? Exchange,
    string? RoutingKey,
    string? Url,
    string? HttpMethod,
    IReadOnlyDictionary<string, string>? Headers,
    string? AuthHeaderName,
    string? AuthHeaderValue,
    int MaxAttempts,
    int InitialRetryDelaySeconds);

public sealed record EventTypeDto(
    Guid Id,
    string Domain,
    string Name,
    string? Description,
    bool IsActive,
    IReadOnlyList<DestinationDto> Destinations);

public sealed record DestinationDto(
    Guid Id,
    string Name,
    DestinationKind Kind,
    bool IsActive,
    BrokerKind? Broker,
    string? Exchange,
    string? RoutingKey,
    string? Url,
    string? HttpMethod,
    IReadOnlyDictionary<string, string>? Headers,
    string? AuthHeaderName,
    bool HasAuthHeaderValue,
    int MaxAttempts,
    int InitialRetryDelaySeconds);

public sealed record CreateEventTypeRequest(string Domain, string Name, string? Description);

public sealed record CreateDestinationRequest(
    string Name,
    DestinationKind Kind,
    BrokerKind? Broker,
    string? Exchange,
    string? RoutingKey,
    string? Url,
    string? HttpMethod,
    IReadOnlyDictionary<string, string>? Headers,
    string? AuthHeaderName,
    string? AuthHeaderValue,
    int MaxAttempts = 5,
    int InitialRetryDelaySeconds = 5);

/// <summary>Public contract of the Configuration module.</summary>
public interface IConfigurationService
{
    Task<IReadOnlyList<EventTypeDto>> ListEventTypesAsync(CancellationToken ct = default);
    Task<EventTypeDto?> GetEventTypeAsync(Guid id, CancellationToken ct = default);
    Task<EventTypeDto> CreateEventTypeAsync(CreateEventTypeRequest request, CancellationToken ct = default);
    Task<bool> DeleteEventTypeAsync(Guid id, CancellationToken ct = default);
    Task<DestinationDto?> AddDestinationAsync(Guid eventTypeId, CreateDestinationRequest request, CancellationToken ct = default);
    Task<bool> DeleteDestinationAsync(Guid destinationId, CancellationToken ct = default);

    /// <summary>Active destinations configured for a domain + event type name.</summary>
    Task<IReadOnlyList<DestinationSnapshot>> GetDestinationsAsync(string domain, string eventTypeName, CancellationToken ct = default);
}
