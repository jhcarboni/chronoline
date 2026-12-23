using Chronoline.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Chronoline.Modules.Ingestion;

public static class IngestionModule
{
    public static IServiceCollection AddIngestionModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<IngestionDbContext>(options =>
            options.UseNpgsql(
                configuration.GetConnectionString("Chronoline"),
                npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "ingestion")));
        services.AddScoped<IngestionService>();
        services.AddScoped<IEventIngestionService>(sp => sp.GetRequiredService<IngestionService>());
        services.AddScoped<IEventQuery>(sp => sp.GetRequiredService<IngestionService>());
        services.AddScoped<IOutboxStore>(sp => sp.GetRequiredService<IngestionService>());
        services.AddScoped<IOutboxOpsStore>(sp => sp.GetRequiredService<IngestionService>());
        services.AddScoped<IOutboxRetentionStore>(sp => sp.GetRequiredService<IngestionService>());
        return services;
    }

    public static IEndpointRouteBuilder MapIngestionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/events", async (
            RegisterEventRequest request,
            HttpRequest httpRequest,
            IEventIngestionService service,
            CancellationToken ct) =>
        {
            // Idempotency-Key header wins over the body field when both are present.
            var headerKey = httpRequest.Headers["Idempotency-Key"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(headerKey))
                request = request with { IdempotencyKey = headerKey };

            try
            {
                var result = await service.RegisterAsync(request, ct);
                return result.AlreadyExisted
                    ? Results.Ok(result)
                    : Results.Created($"/api/events/{result.EventId}", result);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithTags("Ingestion")
        .RequireAuthorization(SecurityPolicies.EventsWrite);

        return app;
    }
}
