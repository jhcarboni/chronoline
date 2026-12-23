using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Dispatch;
using Chronoline.Modules.Ingestion;
using Chronoline.Modules.Timeline;
using Chronoline.SharedKernel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Chronoline.Tests;

public class ApiEndpointsTests
{
    private const string BootstrapAdminKey = "chr_test_bootstrap_admin_key_123456";

    private sealed class ChronolineApiFactory(bool checkRabbitMq = false, int rabbitPort = 5672) : WebApplicationFactory<Program>
    {
        private readonly string _dbPrefix = Guid.NewGuid().ToString("N");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:AutoMigrate"] = "false",
                    ["Security:RequireAuthentication"] = "true",
                    ["Security:BootstrapApiKey"] = BootstrapAdminKey,
                    ["Security:Oidc:Enabled"] = "false",
                    ["Dispatch:AllowPrivateCallbackAddresses"] = "false",
                    ["HealthChecks:CheckRabbitMq"] = checkRabbitMq ? "true" : "false",
                    ["HealthChecks:TimeoutSeconds"] = "1",
                    ["RabbitMq:HostName"] = "127.0.0.1",
                    ["RabbitMq:Port"] = rabbitPort.ToString()
                });
            });

            builder.ConfigureServices(services =>
            {
                ReplaceDbContext<ConfigurationDbContext>(services, $"{_dbPrefix}-config");
                ReplaceDbContext<IngestionDbContext>(services, $"{_dbPrefix}-ingestion");
                ReplaceDbContext<DispatchDbContext>(services, $"{_dbPrefix}-dispatch");

                // Stop background workers so HTTP tests stay deterministic.
                var workerDescriptors = services
                    .Where(d => d.ServiceType == typeof(IHostedService)
                                && (d.ImplementationType == typeof(OutboxWorker)
                                    || d.ImplementationType == typeof(RetentionCleanupWorker)))
                    .ToList();
                foreach (var d in workerDescriptors)
                    services.Remove(d);
            });
        }

        private static void ReplaceDbContext<TContext>(IServiceCollection services, string dbName)
            where TContext : DbContext
        {
            services.RemoveAll<DbContextOptions<TContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<TContext>>();
            services.AddDbContext<TContext>(options => options.UseInMemoryDatabase(dbName));
        }
    }

    private static HttpRequestMessage WithApiKey(HttpMethod method, string url, string apiKey, object? body = null, bool useBearer = false)
    {
        var req = new HttpRequestMessage(method, url);
        if (useBearer)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        else
            req.Headers.Add("X-Api-Key", apiKey);

        if (body is not null)
            req.Content = JsonContent.Create(body);
        return req;
    }

    [Fact]
    public async Task Health_is_anonymous_and_protected_endpoints_reject_missing_or_invalid_keys()
    {
        await using var factory = new ChronolineApiFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var login = await client.GetAsync("/auth/login");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, login.StatusCode);

        // Missing API key -> 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/configuration/event-types")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/ops/outbox/stats")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/timeline/orders/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/events", new { })).StatusCode);

        // Invalid API key -> 401
        using var badReq = WithApiKey(HttpMethod.Get, "/api/ops/outbox/stats", "chr_invalid_key");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(badReq)).StatusCode);
    }

    [Fact]
    public async Task Scoped_api_keys_enforce_authorization_across_all_modules_and_revocation()
    {
        await using var factory = new ChronolineApiFactory();
        using var client = factory.CreateClient();

        // 1. Use bootstrap admin key via Authorization: Bearer to create scoped keys.
        using var createWriterReq = WithApiKey(
            HttpMethod.Post, "/api/configuration/api-keys", BootstrapAdminKey,
            new CreateApiKeyRequest("writer-svc", [ApiScopes.EventsWrite]), useBearer: true);
        var createWriterRes = await client.SendAsync(createWriterReq);
        Assert.Equal(HttpStatusCode.Created, createWriterRes.StatusCode);
        var writerKey = (await createWriterRes.Content.ReadFromJsonAsync<CreateApiKeyResult>())!;

        using var createReaderReq = WithApiKey(
            HttpMethod.Post, "/api/configuration/api-keys", BootstrapAdminKey,
            new CreateApiKeyRequest("reader-svc", [ApiScopes.TimelineRead]));
        var createReaderRes = await client.SendAsync(createReaderReq);
        Assert.Equal(HttpStatusCode.Created, createReaderRes.StatusCode);
        var readerKey = (await createReaderRes.Content.ReadFromJsonAsync<CreateApiKeyResult>())!;

        // Invalid scope -> 400
        using var badScopeReq = WithApiKey(
            HttpMethod.Post, "/api/configuration/api-keys", BootstrapAdminKey,
            new CreateApiKeyRequest("bad", ["nope"]));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(badScopeReq)).StatusCode);

        // List API keys -> includes bootstrap + writer + reader
        using var listKeysReq = WithApiKey(HttpMethod.Get, "/api/configuration/api-keys", BootstrapAdminKey);
        var listKeysRes = await client.SendAsync(listKeysReq);
        Assert.Equal(HttpStatusCode.OK, listKeysRes.StatusCode);
        var allKeys = (await listKeysRes.Content.ReadFromJsonAsync<List<ApiKeyDto>>())!;
        Assert.Equal(3, allKeys.Count);

        // 2. Writer key can POST /api/events (including Idempotency-Key header), cannot read timeline or admin.
        var eventBody = new
        {
            domain = "orders",
            externalId = "ord-77",
            eventType = "order.paid",
            occurredAt = DateTimeOffset.UtcNow,
            payload = new { amount = 150.0 }
        };

        using var postEventReq = WithApiKey(HttpMethod.Post, "/api/events", writerKey.PlaintextKey, eventBody);
        postEventReq.Headers.Add("Idempotency-Key", "idem-77");
        var postEventRes = await client.SendAsync(postEventReq);
        Assert.Equal(HttpStatusCode.Created, postEventRes.StatusCode);
        var reg1 = (await postEventRes.Content.ReadFromJsonAsync<RegisterEventResult>())!;
        Assert.False(reg1.AlreadyExisted);

        // Replay returns 200 OK with same EventId.
        using var replayReq = WithApiKey(HttpMethod.Post, "/api/events", writerKey.PlaintextKey, eventBody);
        replayReq.Headers.Add("Idempotency-Key", "idem-77");
        var replayRes = await client.SendAsync(replayReq);
        Assert.Equal(HttpStatusCode.OK, replayRes.StatusCode);
        var reg2 = (await replayRes.Content.ReadFromJsonAsync<RegisterEventResult>())!;
        Assert.True(reg2.AlreadyExisted);
        Assert.Equal(reg1.EventId, reg2.EventId);

        // Invalid event payload -> 400
        using var badEventReq = WithApiKey(HttpMethod.Post, "/api/events", writerKey.PlaintextKey, new
        {
            domain = "",
            externalId = "1",
            eventType = "t",
            occurredAt = DateTimeOffset.UtcNow,
            payload = new { }
        });
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(badEventReq)).StatusCode);

        // Writer forbidden on timeline and admin
        using var writerTimelineReq = WithApiKey(HttpMethod.Get, "/api/timeline/orders/ord-77", writerKey.PlaintextKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(writerTimelineReq)).StatusCode);

        using var writerConfigReq = WithApiKey(HttpMethod.Get, "/api/configuration/event-types", writerKey.PlaintextKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(writerConfigReq)).StatusCode);

        using var writerOpsReq = WithApiKey(HttpMethod.Get, "/api/ops/outbox/stats", writerKey.PlaintextKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(writerOpsReq)).StatusCode);

        // 3. Reader key can read timeline and single event, cannot POST events.
        using var readTimelineReq = WithApiKey(HttpMethod.Get, "/api/timeline/orders/ord-77", readerKey.PlaintextKey);
        var readTimelineRes = await client.SendAsync(readTimelineReq);
        Assert.Equal(HttpStatusCode.OK, readTimelineRes.StatusCode);
        var timeline = (await readTimelineRes.Content.ReadFromJsonAsync<List<TimelineEntryDto>>())!;
        Assert.Single(timeline);
        Assert.Equal(reg1.EventId, timeline[0].Event.Id);

        using var readEventReq = WithApiKey(HttpMethod.Get, $"/api/events/{reg1.EventId}", readerKey.PlaintextKey);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(readEventReq)).StatusCode);

        using var missingEventReq = WithApiKey(HttpMethod.Get, $"/api/events/{Guid.NewGuid()}", readerKey.PlaintextKey);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(missingEventReq)).StatusCode);

        using var readerWriteReq = WithApiKey(HttpMethod.Post, "/api/events", readerKey.PlaintextKey, eventBody);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(readerWriteReq)).StatusCode);

        // 4. Revoke writer key -> immediately unauthorized.
        using var revokeReq = WithApiKey(HttpMethod.Post, $"/api/configuration/api-keys/{writerKey.Key.Id}/revoke", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(revokeReq)).StatusCode);

        using var revokeMissingReq = WithApiKey(HttpMethod.Post, $"/api/configuration/api-keys/{Guid.NewGuid()}/revoke", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(revokeMissingReq)).StatusCode);

        using var revokedUseReq = WithApiKey(HttpMethod.Post, "/api/events", writerKey.PlaintextKey, eventBody);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(revokedUseReq)).StatusCode);
    }

    [Fact]
    public async Task Configuration_and_ops_endpoints_full_lifecycle()
    {
        await using var factory = new ChronolineApiFactory();
        using var client = factory.CreateClient();

        // Create event type + validation 400 + GET 200/404
        using var createTypeReq = WithApiKey(
            HttpMethod.Post, "/api/configuration/event-types", BootstrapAdminKey,
            new CreateEventTypeRequest("orders", "order.shipped", "Shipped"));
        var createTypeRes = await client.SendAsync(createTypeReq);
        Assert.Equal(HttpStatusCode.Created, createTypeRes.StatusCode);
        var eventType = (await createTypeRes.Content.ReadFromJsonAsync<EventTypeDto>())!;

        using var badTypeReq = WithApiKey(
            HttpMethod.Post, "/api/configuration/event-types", BootstrapAdminKey,
            new CreateEventTypeRequest("", "x", null));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(badTypeReq)).StatusCode);

        using var getTypeReq = WithApiKey(HttpMethod.Get, $"/api/configuration/event-types/{eventType.Id}", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(getTypeReq)).StatusCode);

        using var getMissingTypeReq = WithApiKey(HttpMethod.Get, $"/api/configuration/event-types/{Guid.NewGuid()}", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(getMissingTypeReq)).StatusCode);

        // Add destination (SSRF blocked -> 400, unknown event type -> 404, valid -> 201)
        using var ssrfDestReq = WithApiKey(
            HttpMethod.Post, $"/api/configuration/event-types/{eventType.Id}/destinations", BootstrapAdminKey,
            new CreateDestinationRequest("ssrf", DestinationKind.Callback, null, null, null, "http://127.0.0.1/hook", "POST", null, null, null));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(ssrfDestReq)).StatusCode);

        using var missingTypeDestReq = WithApiKey(
            HttpMethod.Post, $"/api/configuration/event-types/{Guid.NewGuid()}/destinations", BootstrapAdminKey,
            new CreateDestinationRequest("q", DestinationKind.Broker, BrokerKind.RabbitMq, "ex", "rk", null, null, null, null, null));
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(missingTypeDestReq)).StatusCode);

        using var validDestReq = WithApiKey(
            HttpMethod.Post, $"/api/configuration/event-types/{eventType.Id}/destinations", BootstrapAdminKey,
            new CreateDestinationRequest("ship-hook", DestinationKind.Callback, null, null, null, "https://hooks.example.com/ship", "POST", null, null, null));
        var validDestRes = await client.SendAsync(validDestReq);
        Assert.Equal(HttpStatusCode.Created, validDestRes.StatusCode);
        var destination = (await validDestRes.Content.ReadFromJsonAsync<DestinationDto>())!;

        // Register an event so an outbox row is created, then mark it Failed to test Ops DLQ endpoints.
        using var postEventReq = WithApiKey(HttpMethod.Post, "/api/events", BootstrapAdminKey, new
        {
            domain = "orders",
            externalId = "ship-1",
            eventType = "order.shipped",
            occurredAt = DateTimeOffset.UtcNow,
            payload = new { tracking = "BR123" }
        });
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(postEventReq)).StatusCode);

        Guid outboxId;
        using (var scope = factory.Services.CreateScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
            var claimed = await outbox.ClaimDueAsync(10, "test-worker", TimeSpan.FromMinutes(10));
            outboxId = Assert.Single(claimed).Id;
            Assert.True(await outbox.MarkFailedAsync(outboxId, "test-worker", "HTTP 500"));
        }

        // Ops stats, errors, dead letters, detail (200 & 404), requeue (200 & 409)
        using var statsReq = WithApiKey(HttpMethod.Get, "/api/ops/outbox/stats", BootstrapAdminKey);
        var stats = await (await client.SendAsync(statsReq)).Content.ReadFromJsonAsync<OutboxStatsDto>();
        Assert.NotNull(stats);
        Assert.Equal(1, stats.Failed);

        using var errorsReq = WithApiKey(HttpMethod.Get, "/api/ops/errors", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(errorsReq)).StatusCode);

        using var dlqListReq = WithApiKey(HttpMethod.Get, "/api/ops/dead-letters", BootstrapAdminKey);
        var dlqList = await (await client.SendAsync(dlqListReq)).Content.ReadFromJsonAsync<List<DeadLetterDto>>();
        Assert.Single(dlqList!);

        using var dlqDetailReq = WithApiKey(HttpMethod.Get, $"/api/ops/dead-letters/{outboxId}", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(dlqDetailReq)).StatusCode);

        using var dlqMissingReq = WithApiKey(HttpMethod.Get, $"/api/ops/dead-letters/{Guid.NewGuid()}", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(dlqMissingReq)).StatusCode);

        using var requeueReq = WithApiKey(HttpMethod.Post, $"/api/ops/dead-letters/{outboxId}/requeue", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(requeueReq)).StatusCode);

        using var requeueConflictReq = WithApiKey(HttpMethod.Post, $"/api/ops/dead-letters/{outboxId}/requeue", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(requeueConflictReq)).StatusCode);

        // Fail again and discard (200 & 409)
        using (var scope = factory.Services.CreateScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
            var claimed = await outbox.ClaimDueAsync(10, "test-worker", TimeSpan.FromMinutes(10));
            Assert.Single(claimed);
            Assert.True(await outbox.MarkFailedAsync(outboxId, "test-worker", "HTTP 500"));
        }

        using var discardReq = WithApiKey(HttpMethod.Post, $"/api/ops/dead-letters/{outboxId}/discard", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(discardReq)).StatusCode);

        using var discardConflictReq = WithApiKey(HttpMethod.Post, $"/api/ops/dead-letters/{outboxId}/discard", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(discardConflictReq)).StatusCode);

        // Delete destination & event type (204 & 404)
        using var delDestReq = WithApiKey(HttpMethod.Delete, $"/api/configuration/destinations/{destination.Id}", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(delDestReq)).StatusCode);
        using var delDestAgainReq = WithApiKey(HttpMethod.Delete, $"/api/configuration/destinations/{destination.Id}", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(delDestAgainReq)).StatusCode);

        using var delTypeReq = WithApiKey(HttpMethod.Delete, $"/api/configuration/event-types/{eventType.Id}", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(delTypeReq)).StatusCode);
        using var delTypeAgainReq = WithApiKey(HttpMethod.Delete, $"/api/configuration/event-types/{eventType.Id}", BootstrapAdminKey);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(delTypeAgainReq)).StatusCode);
    }

    [Fact]
    public async Task Health_live_and_ready_endpoints_and_patch_configuration_work()
    {
        await using var factory = new ChronolineApiFactory(checkRabbitMq: false);
        using var client = factory.CreateClient();

        // /health/live & /health/ready return structured JSON
        var liveRes = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, liveRes.StatusCode);
        var liveJson = await liveRes.Content.ReadAsStringAsync();
        Assert.Contains("\"Healthy\"", liveJson);

        var readyRes = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, readyRes.StatusCode);
        var readyJson = await readyRes.Content.ReadAsStringAsync();
        Assert.Contains("\"postgres\"", readyJson);

        // /health/ready returns 503 when RabbitMQ check is enabled and unreachable
        await using var badRabbitFactory = new ChronolineApiFactory(checkRabbitMq: true, rabbitPort: 1);
        using var badRabbitClient = badRabbitFactory.CreateClient();
        var unhealthyRes = await badRabbitClient.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unhealthyRes.StatusCode);
        var unhealthyJson = await unhealthyRes.Content.ReadAsStringAsync();
        Assert.Contains("\"rabbitmq\"", unhealthyJson);
        Assert.Contains("\"Unhealthy\"", unhealthyJson);

        // PATCH EventType & Destination endpoints
        using var createTypeReq = WithApiKey(
            HttpMethod.Post, "/api/configuration/event-types", BootstrapAdminKey,
            new CreateEventTypeRequest("billing", "invoice.created", "Initial"));
        var eventType = (await (await client.SendAsync(createTypeReq)).Content.ReadFromJsonAsync<EventTypeDto>())!;

        using var patchTypeReq = WithApiKey(
            HttpMethod.Patch, $"/api/configuration/event-types/{eventType.Id}", BootstrapAdminKey,
            new UpdateEventTypeRequest(Description: "Updated", IsActive: false));
        var patchTypeRes = await client.SendAsync(patchTypeReq);
        Assert.Equal(HttpStatusCode.OK, patchTypeRes.StatusCode);
        var patchedType = (await patchTypeRes.Content.ReadFromJsonAsync<EventTypeDto>())!;
        Assert.False(patchedType.IsActive);
        Assert.Equal("Updated", patchedType.Description);

        using var patchMissingTypeReq = WithApiKey(
            HttpMethod.Patch, $"/api/configuration/event-types/{Guid.NewGuid()}", BootstrapAdminKey,
            new UpdateEventTypeRequest(IsActive: false));
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(patchMissingTypeReq)).StatusCode);

        using var createDestReq = WithApiKey(
            HttpMethod.Post, $"/api/configuration/event-types/{eventType.Id}/destinations", BootstrapAdminKey,
            new CreateDestinationRequest("inv-hook", DestinationKind.Callback, null, null, null, "https://hooks.example.com/inv", "POST", null, null, null));
        var dest = (await (await client.SendAsync(createDestReq)).Content.ReadFromJsonAsync<DestinationDto>())!;

        using var patchDestReq = WithApiKey(
            HttpMethod.Patch, $"/api/configuration/destinations/{dest.Id}", BootstrapAdminKey,
            new UpdateDestinationRequest(Name: "inv-hook-v2", IsActive: false, HttpMethod: "PUT"));
        var patchDestRes = await client.SendAsync(patchDestReq);
        Assert.Equal(HttpStatusCode.OK, patchDestRes.StatusCode);
        var patchedDest = (await patchDestRes.Content.ReadFromJsonAsync<DestinationDto>())!;
        Assert.Equal("inv-hook-v2", patchedDest.Name);
        Assert.False(patchedDest.IsActive);
        Assert.Equal("PUT", patchedDest.HttpMethod);

        // SSRF blocked on PATCH -> 400
        using var ssrfPatchReq = WithApiKey(
            HttpMethod.Patch, $"/api/configuration/destinations/{dest.Id}", BootstrapAdminKey,
            new UpdateDestinationRequest(Url: "http://127.0.0.1/internal"));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(ssrfPatchReq)).StatusCode);

        // Missing destination -> 404
        using var missingPatchReq = WithApiKey(
            HttpMethod.Patch, $"/api/configuration/destinations/{Guid.NewGuid()}", BootstrapAdminKey,
            new UpdateDestinationRequest(IsActive: false));
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(missingPatchReq)).StatusCode);
    }
}
