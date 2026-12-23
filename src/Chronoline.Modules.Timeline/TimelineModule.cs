using Chronoline.Modules.Dispatch;
using Chronoline.Modules.Ingestion;
using Chronoline.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Chronoline.Modules.Timeline;

public sealed record TimelineEntryDto(EventDto Event, IReadOnlyList<DispatchAttemptDto> Attempts);

/// <summary>Composes Ingestion events with Dispatch attempts. Owns no tables.</summary>
public interface ITimelineService
{
    Task<IReadOnlyList<TimelineEntryDto>> GetTimelineAsync(string domain, string externalId, int take = 100, CancellationToken ct = default);
    Task<TimelineEntryDto?> GetEventAsync(Guid eventId, CancellationToken ct = default);
}

public sealed class TimelineService(IEventQuery events, IAttemptQuery attempts) : ITimelineService
{
    public async Task<IReadOnlyList<TimelineEntryDto>> GetTimelineAsync(
        string domain, string externalId, int take = 100, CancellationToken ct = default)
    {
        var timeline = await events.GetTimelineAsync(domain, externalId, take, ct);
        var allAttempts = await attempts.GetAttemptsAsync(timeline.Select(e => e.Id).ToList(), ct);
        var byEvent = allAttempts.GroupBy(a => a.EventId).ToDictionary(g => g.Key, g => (IReadOnlyList<DispatchAttemptDto>)g.ToList());
        return timeline
            .Select(e => new TimelineEntryDto(e, byEvent.GetValueOrDefault(e.Id, [])))
            .ToList();
    }

    public async Task<TimelineEntryDto?> GetEventAsync(Guid eventId, CancellationToken ct = default)
    {
        var e = await events.GetByIdAsync(eventId, ct);
        if (e is null) return null;
        var eventAttempts = await attempts.GetAttemptsAsync([eventId], ct);
        return new TimelineEntryDto(e, eventAttempts);
    }
}

public static class TimelineModule
{
    public static IServiceCollection AddTimelineModule(this IServiceCollection services)
    {
        services.AddScoped<ITimelineService, TimelineService>();
        return services;
    }

    public static IEndpointRouteBuilder MapTimelineEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/timeline/{domain}/{externalId}",
            async (string domain, string externalId, ITimelineService service, CancellationToken ct) =>
                Results.Ok(await service.GetTimelineAsync(domain, externalId, ct: ct)))
            .WithTags("Timeline")
            .RequireAuthorization(SecurityPolicies.TimelineRead);

        app.MapGet("/api/events/{id:guid}",
            async (Guid id, ITimelineService service, CancellationToken ct) =>
                await service.GetEventAsync(id, ct) is { } entry ? Results.Ok(entry) : Results.NotFound())
            .WithTags("Timeline")
            .RequireAuthorization(SecurityPolicies.TimelineRead);

        return app;
    }
}
