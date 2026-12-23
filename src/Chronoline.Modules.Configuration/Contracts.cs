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
/// affect events that are already in flight. Authentication secret values are
/// intentionally omitted from the snapshot and resolved at dispatch time via
/// <see cref="IDestinationSecretProvider"/>.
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
    int MaxAttempts,
    int InitialRetryDelaySeconds,
    bool HasAuthHeader = false);

public sealed record DestinationAuthHeader(string Name, string Value);

/// <summary>
/// Resolves decrypted callback authentication headers by destination id at
/// dispatch time, keeping secrets out of the outbox table and allowing
/// credential rotation for events already in retry.
/// </summary>
public interface IDestinationSecretProvider
{
    Task<DestinationAuthHeader?> GetAuthHeaderAsync(Guid destinationId, CancellationToken ct = default);
}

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

public sealed record UpdateEventTypeRequest(
    string? Description = null,
    bool? IsActive = null);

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

public sealed record UpdateDestinationRequest(
    string? Name = null,
    bool? IsActive = null,
    BrokerKind? Broker = null,
    string? Exchange = null,
    string? RoutingKey = null,
    string? Url = null,
    string? HttpMethod = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    bool ClearHeaders = false,
    string? AuthHeaderName = null,
    string? AuthHeaderValue = null,
    bool ClearAuthHeader = false,
    int? MaxAttempts = null,
    int? InitialRetryDelaySeconds = null);

/// <summary>Public contract of the Configuration module.</summary>
public interface IConfigurationService
{
    Task<IReadOnlyList<EventTypeDto>> ListEventTypesAsync(CancellationToken ct = default);
    Task<EventTypeDto?> GetEventTypeAsync(Guid id, CancellationToken ct = default);
    Task<EventTypeDto> CreateEventTypeAsync(CreateEventTypeRequest request, CancellationToken ct = default);
    Task<EventTypeDto?> UpdateEventTypeAsync(Guid id, UpdateEventTypeRequest request, CancellationToken ct = default);
    Task<bool> DeleteEventTypeAsync(Guid id, CancellationToken ct = default);
    Task<DestinationDto?> AddDestinationAsync(Guid eventTypeId, CreateDestinationRequest request, CancellationToken ct = default);
    Task<DestinationDto?> UpdateDestinationAsync(Guid destinationId, UpdateDestinationRequest request, CancellationToken ct = default);
    Task<bool> DeleteDestinationAsync(Guid destinationId, CancellationToken ct = default);

    /// <summary>Active destinations configured for a domain + event type name.</summary>
    Task<IReadOnlyList<DestinationSnapshot>> GetDestinationsAsync(string domain, string eventTypeName, CancellationToken ct = default);
}

public sealed record ApiKeyDto(
    Guid Id,
    string Name,
    string KeyPrefix,
    IReadOnlyList<string> Scopes,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt);

public sealed record CreateApiKeyRequest(
    string Name,
    IReadOnlyList<string> Scopes,
    DateTimeOffset? ExpiresAt = null);

public sealed record CreateApiKeyResult(
    ApiKeyDto Key,
    string PlaintextKey);

public sealed record ValidatedApiKey(
    Guid Id,
    string Name,
    IReadOnlyList<string> Scopes);

/// <summary>Public contract for managing and validating hashed API keys.</summary>
public interface IApiKeyService
{
    Task<IReadOnlyList<ApiKeyDto>> ListAsync(CancellationToken ct = default);
    Task<CreateApiKeyResult> CreateAsync(CreateApiKeyRequest request, CancellationToken ct = default);
    Task<bool> RevokeAsync(Guid id, CancellationToken ct = default);
    Task<ValidatedApiKey?> ValidateAsync(string plaintextKey, CancellationToken ct = default);

    /// <summary>
    /// Idempotently ensures a bootstrap admin API key (from configuration/env var)
    /// exists in the database. Safe across concurrent multi-instance startups.
    /// </summary>
    Task EnsureBootstrapKeyAsync(string plaintextKey, CancellationToken ct = default);
}
