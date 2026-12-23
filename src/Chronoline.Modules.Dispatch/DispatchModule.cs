using Chronoline.Modules.Configuration;
using Chronoline.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Chronoline.Modules.Dispatch;

public static class DispatchModule
{
    public static IServiceCollection AddDispatchModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<DispatchDbContext>(options =>
            options.UseNpgsql(
                configuration.GetConnectionString("Chronoline"),
                npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "dispatch")));

        services.Configure<RabbitMqOptions>(configuration.GetSection(RabbitMqOptions.SectionName));
        services.Configure<DispatchOptions>(configuration.GetSection(DispatchOptions.SectionName));
        services.Configure<RetentionOptions>(configuration.GetSection(RetentionOptions.SectionName));

        services.AddHttpClient(CallbackExecutor.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(sp =>
                CallbackExecutor.CreateHttpMessageHandler(sp.GetRequiredService<IOptions<DispatchOptions>>().Value));
        services.AddSingleton<IMessageBroker, RabbitMqMessageBroker>();
        services.AddScoped<CallbackExecutor>();
        services.AddScoped<IAttemptQuery, AttemptQuery>();
        services.AddScoped<IOpsService, OpsService>();
        services.AddHostedService<OutboxWorker>();
        services.AddHostedService<RetentionCleanupWorker>();
        return services;
    }

    public static IEndpointRouteBuilder MapDispatchOpsEndpoints(this IEndpointRouteBuilder app)
    {
        var ops = app.MapGroup("/api/ops")
            .WithTags("Ops")
            .RequireAuthorization(SecurityPolicies.Admin);

        ops.MapGet("/outbox/stats", (IOpsService service, CancellationToken ct) =>
            service.GetOutboxStatsAsync(ct));

        ops.MapGet("/errors", (
            IOpsService service, int? take, string? destination, DestinationKind? kind,
            CancellationToken ct) =>
            service.ListRecentErrorsAsync(take ?? 50, destination, kind, ct));

        ops.MapGet("/dead-letters", (IOpsService service, int? take, CancellationToken ct) =>
            service.ListDeadLettersAsync(take ?? 100, ct));

        ops.MapGet("/dead-letters/{outboxId:guid}", async (
            Guid outboxId, IOpsService service, CancellationToken ct) =>
        {
            var detail = await service.GetDeadLetterAsync(outboxId, ct);
            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        ops.MapPost("/dead-letters/{outboxId:guid}/requeue", async (
            Guid outboxId, IOpsService service, CancellationToken ct) =>
            await service.RequeueDeadLetterAsync(outboxId, ct)
                ? Results.Ok(new { status = "requeued" })
                : Results.Conflict(new { error = "Dead letter is no longer in Failed state." }));

        ops.MapPost("/dead-letters/{outboxId:guid}/discard", async (
            Guid outboxId, IOpsService service, CancellationToken ct) =>
            await service.DiscardDeadLetterAsync(outboxId, ct)
                ? Results.Ok(new { status = "discarded" })
                : Results.Conflict(new { error = "Dead letter is no longer in Failed state." }));

        return app;
    }
}
