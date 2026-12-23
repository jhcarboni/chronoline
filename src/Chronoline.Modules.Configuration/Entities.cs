namespace Chronoline.Modules.Configuration;

public sealed class EventType
{
    public Guid Id { get; set; }
    public string Domain { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public List<Destination> Destinations { get; set; } = [];
}

public sealed class Destination
{
    public Guid Id { get; set; }
    public Guid EventTypeId { get; set; }
    public EventType? EventType { get; set; }
    public string Name { get; set; } = string.Empty;
    public DestinationKind Kind { get; set; }
    public bool IsActive { get; set; } = true;

    // Broker destination
    public BrokerKind? Broker { get; set; }
    public string? Exchange { get; set; }
    public string? RoutingKey { get; set; }

    // Callback destination
    public string? Url { get; set; }
    public string? HttpMethod { get; set; }
    public string? HeadersJson { get; set; }
    public string? AuthHeaderName { get; set; }
    public string? AuthHeaderValue { get; set; }

    // Retry policy (both kinds)
    public int MaxAttempts { get; set; } = 5;
    public int InitialRetryDelaySeconds { get; set; } = 5;

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ApiKey
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string KeyPrefix { get; set; } = string.Empty;
    public string KeyHash { get; set; } = string.Empty;
    public string Scopes { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}
