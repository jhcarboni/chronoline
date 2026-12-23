using System.Net.Sockets;
using System.Text.Json;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Dispatch;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Chronoline.Host.Health;

public sealed class HealthCheckSettings
{
    public const string SectionName = "HealthChecks";
    public bool CheckRabbitMq { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 3;
}

public sealed class PostgreSqlHealthCheck(
    ConfigurationDbContext db,
    IOptions<HealthCheckSettings> settings) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.Value.TimeoutSeconds, 1, 30)));

        try
        {
            var canConnect = await db.Database.CanConnectAsync(cts.Token);
            return canConnect
                ? HealthCheckResult.Healthy("Database reachable.")
                : HealthCheckResult.Unhealthy("Database is not reachable.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Database health check failed.", ex);
        }
    }
}

public sealed class RabbitMqHealthCheck(
    IOptions<RabbitMqOptions> rabbitOptions,
    IOptions<HealthCheckSettings> settings) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!settings.Value.CheckRabbitMq)
            return HealthCheckResult.Healthy("RabbitMQ check disabled.");

        var rabbit = rabbitOptions.Value;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.Value.TimeoutSeconds, 1, 30)));

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(rabbit.HostName, rabbit.Port, cts.Token);
            return HealthCheckResult.Healthy($"RabbitMQ reachable at {rabbit.HostName}:{rabbit.Port}.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy(
                $"RabbitMQ unreachable at {rabbit.HostName}:{rabbit.Port}.", ex);
        }
    }
}

public static class HealthCheckExtensions
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IServiceCollection AddChronolineHealthChecks(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<HealthCheckSettings>(configuration.GetSection(HealthCheckSettings.SectionName));

        services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy("Process is alive."), tags: ["live"])
            .AddCheck<PostgreSqlHealthCheck>("postgres", tags: ["ready"])
            .AddCheck<RabbitMqHealthCheck>("rabbitmq", tags: ["ready"]);

        return services;
    }

    public static IEndpointRouteBuilder MapChronolineHealthChecks(this IEndpointRouteBuilder app)
    {
        var liveOptions = new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("live"),
            ResponseWriter = WriteJsonResponse
        };

        var readyOptions = new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("ready"),
            ResponseWriter = WriteJsonResponse
        };

        app.MapHealthChecks("/health", liveOptions).AllowAnonymous();
        app.MapHealthChecks("/health/live", liveOptions).AllowAnonymous();
        app.MapHealthChecks("/health/ready", readyOptions).AllowAnonymous();

        return app;
    }

    private static Task WriteJsonResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = Math.Round(report.TotalDuration.TotalMilliseconds, 2),
            checks = report.Entries.Select(e => new
            {
                name = e.Key,
                status = e.Value.Status.ToString(),
                durationMs = Math.Round(e.Value.Duration.TotalMilliseconds, 2),
                description = e.Value.Description
            })
        };
        return context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }
}
