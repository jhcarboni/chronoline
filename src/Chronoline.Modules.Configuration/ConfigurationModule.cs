using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Chronoline.Modules.Configuration;

public static class ConfigurationModule
{
    public static IServiceCollection AddConfigurationModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<ConfigurationDbContext>(options =>
            options.UseNpgsql(
                configuration.GetConnectionString("Chronoline"),
                npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "configuration")));
        services.AddScoped<IConfigurationService, ConfigurationService>();
        return services;
    }

    public static IEndpointRouteBuilder MapConfigurationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/configuration").WithTags("Configuration");

        group.MapGet("/event-types", async (IConfigurationService service, CancellationToken ct) =>
            Results.Ok(await service.ListEventTypesAsync(ct)));

        group.MapGet("/event-types/{id:guid}", async (Guid id, IConfigurationService service, CancellationToken ct) =>
            await service.GetEventTypeAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());

        group.MapPost("/event-types", async (CreateEventTypeRequest request, IConfigurationService service, CancellationToken ct) =>
        {
            try
            {
                var dto = await service.CreateEventTypeAsync(request, ct);
                return Results.Created($"/api/configuration/event-types/{dto.Id}", dto);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (DbUpdateException)
            {
                return Results.Conflict(new { error = "An event type with this domain and name already exists." });
            }
        });

        group.MapDelete("/event-types/{id:guid}", async (Guid id, IConfigurationService service, CancellationToken ct) =>
            await service.DeleteEventTypeAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        group.MapPost("/event-types/{id:guid}/destinations",
            async (Guid id, CreateDestinationRequest request, IConfigurationService service, CancellationToken ct) =>
            {
                try
                {
                    var dto = await service.AddDestinationAsync(id, request, ct);
                    return dto is null ? Results.NotFound() : Results.Created($"/api/configuration/destinations/{dto.Id}", dto);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

        group.MapDelete("/destinations/{id:guid}", async (Guid id, IConfigurationService service, CancellationToken ct) =>
            await service.DeleteDestinationAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        return app;
    }
}
