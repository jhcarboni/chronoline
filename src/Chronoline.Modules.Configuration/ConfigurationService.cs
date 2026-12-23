using System.Text.Json;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Chronoline.Modules.Configuration;

public sealed class ConfigurationService(
    ConfigurationDbContext db,
    IClock clock,
    ISecretProtector secretProtector,
    IOptions<CallbackSecurityOptions> callbackSecurity) : IConfigurationService, IDestinationSecretProvider
{
    public async Task<IReadOnlyList<EventTypeDto>> ListEventTypesAsync(CancellationToken ct = default)
    {
        var types = await db.EventTypes
            .Include(x => x.Destinations)
            .OrderBy(x => x.Domain).ThenBy(x => x.Name)
            .AsNoTracking()
            .ToListAsync(ct);
        return types.Select(ToDto).ToList();
    }

    public async Task<EventTypeDto?> GetEventTypeAsync(Guid id, CancellationToken ct = default)
    {
        var type = await db.EventTypes
            .Include(x => x.Destinations)
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, ct);
        return type is null ? null : ToDto(type);
    }

    public async Task<EventTypeDto> CreateEventTypeAsync(CreateEventTypeRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Name);

        var type = new EventType
        {
            Id = Guid.NewGuid(),
            Domain = request.Domain.Trim(),
            Name = request.Name.Trim(),
            Description = request.Description,
            IsActive = true,
            CreatedAt = clock.UtcNow
        };
        db.EventTypes.Add(type);
        await db.SaveChangesAsync(ct);
        return ToDto(type);
    }

    public async Task<EventTypeDto?> UpdateEventTypeAsync(Guid id, UpdateEventTypeRequest request, CancellationToken ct = default)
    {
        var type = await db.EventTypes
            .Include(x => x.Destinations)
            .FirstOrDefaultAsync(x => x.Id == id, ct);
        if (type is null) return null;

        if (request.Description is not null)
            type.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        if (request.IsActive is { } isActive)
            type.IsActive = isActive;

        await db.SaveChangesAsync(ct);
        return ToDto(type);
    }

    public async Task<bool> DeleteEventTypeAsync(Guid id, CancellationToken ct = default)
    {
        var type = await db.EventTypes.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (type is null) return false;
        db.EventTypes.Remove(type);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<DestinationDto?> AddDestinationAsync(Guid eventTypeId, CreateDestinationRequest request, CancellationToken ct = default)
    {
        var type = await db.EventTypes.FirstOrDefaultAsync(x => x.Id == eventTypeId, ct);
        if (type is null) return null;

        Validate(request, callbackSecurity.Value.AllowPrivateCallbackAddresses);

        var authHeaderName = string.IsNullOrWhiteSpace(request.AuthHeaderName)
            ? null
            : request.AuthHeaderName.Trim();
        var protectedAuthValue = string.IsNullOrWhiteSpace(request.AuthHeaderValue)
            ? null
            : secretProtector.Protect(request.AuthHeaderValue);

        var destination = new Destination
        {
            Id = Guid.NewGuid(),
            EventTypeId = eventTypeId,
            Name = request.Name.Trim(),
            Kind = request.Kind,
            IsActive = true,
            Broker = request.Kind == DestinationKind.Broker ? request.Broker ?? BrokerKind.RabbitMq : null,
            Exchange = request.Exchange,
            RoutingKey = request.RoutingKey,
            Url = request.Url,
            HttpMethod = request.Kind == DestinationKind.Callback
                ? (string.IsNullOrWhiteSpace(request.HttpMethod) ? "POST" : request.HttpMethod.ToUpperInvariant())
                : null,
            HeadersJson = request.Headers is { Count: > 0 } ? JsonSerializer.Serialize(request.Headers) : null,
            AuthHeaderName = authHeaderName,
            AuthHeaderValue = protectedAuthValue,
            MaxAttempts = Math.Clamp(request.MaxAttempts, 1, 20),
            InitialRetryDelaySeconds = Math.Clamp(request.InitialRetryDelaySeconds, 1, 3600),
            CreatedAt = clock.UtcNow
        };
        db.Destinations.Add(destination);
        await db.SaveChangesAsync(ct);
        return ToDto(destination);
    }

    public async Task<DestinationDto?> UpdateDestinationAsync(Guid destinationId, UpdateDestinationRequest request, CancellationToken ct = default)
    {
        var destination = await db.Destinations.FirstOrDefaultAsync(x => x.Id == destinationId, ct);
        if (destination is null) return null;

        if (request.Name is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.Name);
            destination.Name = request.Name.Trim();
        }

        if (request.IsActive is { } isActive)
            destination.IsActive = isActive;

        if (destination.Kind == DestinationKind.Broker)
        {
            if (request.Broker is { } broker)
                destination.Broker = broker;
            if (request.Exchange is not null)
                destination.Exchange = string.IsNullOrWhiteSpace(request.Exchange) ? null : request.Exchange.Trim();
            if (request.RoutingKey is not null)
            {
                if (string.IsNullOrWhiteSpace(request.RoutingKey))
                    throw new ArgumentException("Broker destinations require a routing key.", nameof(request));
                destination.RoutingKey = request.RoutingKey.Trim();
            }
        }
        else if (destination.Kind == DestinationKind.Callback)
        {
            if (request.Url is not null)
            {
                CallbackUrlGuard.ValidateUrl(request.Url, callbackSecurity.Value.AllowPrivateCallbackAddresses);
                destination.Url = request.Url.Trim();
            }

            if (request.HttpMethod is not null)
            {
                destination.HttpMethod = string.IsNullOrWhiteSpace(request.HttpMethod)
                    ? "POST"
                    : request.HttpMethod.Trim().ToUpperInvariant();
            }

            if (request.ClearHeaders)
                destination.HeadersJson = null;
            else if (request.Headers is not null)
                destination.HeadersJson = request.Headers.Count > 0 ? JsonSerializer.Serialize(request.Headers) : null;

            if (request.ClearAuthHeader)
            {
                destination.AuthHeaderName = null;
                destination.AuthHeaderValue = null;
            }
            else
            {
                if (request.AuthHeaderName is not null)
                    destination.AuthHeaderName = string.IsNullOrWhiteSpace(request.AuthHeaderName) ? null : request.AuthHeaderName.Trim();
                if (!string.IsNullOrWhiteSpace(request.AuthHeaderValue))
                    destination.AuthHeaderValue = secretProtector.Protect(request.AuthHeaderValue);
            }
        }

        if (request.MaxAttempts is { } maxAttempts)
            destination.MaxAttempts = Math.Clamp(maxAttempts, 1, 20);
        if (request.InitialRetryDelaySeconds is { } initialDelay)
            destination.InitialRetryDelaySeconds = Math.Clamp(initialDelay, 1, 3600);

        await db.SaveChangesAsync(ct);
        return ToDto(destination);
    }

    public async Task<bool> DeleteDestinationAsync(Guid destinationId, CancellationToken ct = default)
    {
        var destination = await db.Destinations.FirstOrDefaultAsync(x => x.Id == destinationId, ct);
        if (destination is null) return false;
        db.Destinations.Remove(destination);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<DestinationSnapshot>> GetDestinationsAsync(
        string domain, string eventTypeName, CancellationToken ct = default)
    {
        var destinations = await db.Destinations
            .Include(x => x.EventType)
            .Where(x => x.IsActive
                        && x.EventType!.IsActive
                        && x.EventType.Domain == domain
                        && x.EventType.Name == eventTypeName)
            .AsNoTracking()
            .ToListAsync(ct);
        return destinations.Select(ToSnapshot).ToList();
    }

    public async Task<DestinationAuthHeader?> GetAuthHeaderAsync(Guid destinationId, CancellationToken ct = default)
    {
        var row = await db.Destinations
            .AsNoTracking()
            .Where(x => x.Id == destinationId)
            .Select(x => new { x.AuthHeaderName, x.AuthHeaderValue })
            .FirstOrDefaultAsync(ct);

        if (row is null
            || string.IsNullOrWhiteSpace(row.AuthHeaderName)
            || string.IsNullOrWhiteSpace(row.AuthHeaderValue))
        {
            return null;
        }

        return new DestinationAuthHeader(row.AuthHeaderName, secretProtector.Unprotect(row.AuthHeaderValue));
    }

    private static void Validate(CreateDestinationRequest request, bool allowPrivateCallbackAddresses)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Name);
        switch (request.Kind)
        {
            case DestinationKind.Broker:
                if (string.IsNullOrWhiteSpace(request.RoutingKey))
                    throw new ArgumentException("Broker destinations require a routing key.", nameof(request));
                break;
            case DestinationKind.Callback:
                CallbackUrlGuard.ValidateUrl(request.Url, allowPrivateCallbackAddresses);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(request), request.Kind, "Unknown destination kind.");
        }
    }

    private static EventTypeDto ToDto(EventType type) => new(
        type.Id, type.Domain, type.Name, type.Description, type.IsActive,
        type.Destinations.OrderBy(d => d.CreatedAt).Select(ToDto).ToList());

    private static DestinationDto ToDto(Destination d) => new(
        d.Id, d.Name, d.Kind, d.IsActive, d.Broker, d.Exchange, d.RoutingKey,
        d.Url, d.HttpMethod, ParseHeaders(d.HeadersJson), d.AuthHeaderName,
        !string.IsNullOrEmpty(d.AuthHeaderValue), d.MaxAttempts, d.InitialRetryDelaySeconds);

    private static DestinationSnapshot ToSnapshot(Destination d) => new(
        d.Id, d.Name, d.Kind, d.Broker, d.Exchange, d.RoutingKey, d.Url, d.HttpMethod,
        ParseHeaders(d.HeadersJson), d.AuthHeaderName,
        d.MaxAttempts, d.InitialRetryDelaySeconds,
        HasAuthHeader: !string.IsNullOrWhiteSpace(d.AuthHeaderName) && !string.IsNullOrEmpty(d.AuthHeaderValue));

    private static IReadOnlyDictionary<string, string>? ParseHeaders(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, string>>(json);
}
