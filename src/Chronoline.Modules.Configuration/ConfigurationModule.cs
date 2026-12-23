using Chronoline.SharedKernel;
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
        services.Configure<CallbackSecurityOptions>(configuration.GetSection(CallbackSecurityOptions.SectionName));
        services.AddScoped<ConfigurationService>();
        services.AddScoped<IConfigurationService>(sp => sp.GetRequiredService<ConfigurationService>());
        services.AddScoped<IDestinationSecretProvider>(sp => sp.GetRequiredService<ConfigurationService>());
        services.AddScoped<IApiKeyService, ApiKeyService>();
        return services;
    }

    public static IEndpointRouteBuilder MapConfigurationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/configuration")
            .WithTags("Configuration")
            .RequireAuthorization(SecurityPolicies.Admin);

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

        group.MapPatch("/event-types/{id:guid}",
            async (Guid id, UpdateEventTypeRequest request, IConfigurationService service, CancellationToken ct) =>
                await service.UpdateEventTypeAsync(id, request, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());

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

        group.MapPatch("/destinations/{id:guid}",
            async (Guid id, UpdateDestinationRequest request, IConfigurationService service, CancellationToken ct) =>
            {
                try
                {
                    var dto = await service.UpdateDestinationAsync(id, request, ct);
                    return dto is null ? Results.NotFound() : Results.Ok(dto);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

        group.MapDelete("/destinations/{id:guid}", async (Guid id, IConfigurationService service, CancellationToken ct) =>
            await service.DeleteDestinationAsync(id, ct) ? Results.NoContent() : Results.NotFound());

        group.MapGet("/api-keys", async (IApiKeyService service, CancellationToken ct) =>
            Results.Ok(await service.ListAsync(ct)));

        group.MapPost("/api-keys", async (CreateApiKeyRequest request, IApiKeyService service, CancellationToken ct) =>
        {
            try
            {
                var created = await service.CreateAsync(request, ct);
                return Results.Created($"/api/configuration/api-keys/{created.Key.Id}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        group.MapPost("/api-keys/{id:guid}/revoke", async (Guid id, IApiKeyService service, CancellationToken ct) =>
            await service.RevokeAsync(id, ct) ? Results.Ok(new { status = "revoked" }) : Results.NotFound());

        return app;
    }
}
