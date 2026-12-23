using System.Text.Json;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Dispatch;
using Chronoline.Modules.Ingestion;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Chronoline.Tests;

public class OutboxWorkerTests
{
    private sealed class FakeConfigurationService(IReadOnlyList<DestinationSnapshot> destinations)
        : IConfigurationService
    {
        public Task<IReadOnlyList<DestinationSnapshot>> GetDestinationsAsync(
            string domain, string eventTypeName, CancellationToken ct = default) =>
            Task.FromResult(destinations);

        public Task<IReadOnlyList<EventTypeDto>> ListEventTypesAsync(CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<EventTypeDto?> GetEventTypeAsync(Guid id, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<EventTypeDto> CreateEventTypeAsync(CreateEventTypeRequest request, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<EventTypeDto?> UpdateEventTypeAsync(Guid id, UpdateEventTypeRequest request, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<bool> DeleteEventTypeAsync(Guid id, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<DestinationDto?> AddDestinationAsync(Guid eventTypeId, CreateDestinationRequest request, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<DestinationDto?> UpdateDestinationAsync(Guid destinationId, UpdateDestinationRequest request, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<bool> DeleteDestinationAsync(Guid destinationId, CancellationToken ct = default) =>
            throw new NotImplementedException();
    }

    private sealed class FakeBroker(Func<DestinationSnapshot, string, CancellationToken, Task> onPublish)
        : IMessageBroker
    {
        public BrokerKind Kind => BrokerKind.RabbitMq;
        public Task PublishAsync(DestinationSnapshot destination, string payloadJson, CancellationToken ct = default) =>
            onPublish(destination, payloadJson, ct);
    }

    private static DestinationSnapshot BrokerDestination(string name = "billing-queue", int maxAttempts = 2) => new(
        Guid.NewGuid(), name, DestinationKind.Broker, BrokerKind.RabbitMq,
        "chronoline.events", "orders.order.paid", null, null, null, null,
        MaxAttempts: maxAttempts, InitialRetryDelaySeconds: 1);

    private static ServiceProvider BuildProvider(
        string dbPrefix,
        IReadOnlyList<DestinationSnapshot> destinations,
        IMessageBroker broker)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IConfigurationService>(new FakeConfigurationService(destinations));
        services.AddSingleton(broker);
        services.AddDbContext<IngestionDbContext>(o => o.UseInMemoryDatabase($"{dbPrefix}-ingestion"));
        services.AddDbContext<DispatchDbContext>(o => o.UseInMemoryDatabase($"{dbPrefix}-dispatch"));
        services.AddScoped<IngestionService>();
        services.AddScoped<IEventIngestionService>(sp => sp.GetRequiredService<IngestionService>());
        services.AddScoped<IOutboxStore>(sp => sp.GetRequiredService<IngestionService>());
        services.AddScoped<IOutboxOpsStore>(sp => sp.GetRequiredService<IngestionService>());
        services.AddScoped<IAttemptQuery, AttemptQuery>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task ProcessBatchAsync_dispatches_multiple_items_concurrently_with_isolated_scopes()
    {
        var dbPrefix = Guid.NewGuid().ToString();
        var active = 0;
        var maxObservedConcurrency = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var broker = new FakeBroker(async (_, _, ct) =>
        {
            var current = Interlocked.Increment(ref active);
            int snapshot;
            do
            {
                snapshot = maxObservedConcurrency;
                if (current <= snapshot) break;
            } while (Interlocked.CompareExchange(ref maxObservedConcurrency, current, snapshot) != snapshot);

            if (current >= 2)
                gate.TrySetResult();

            await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Interlocked.Decrement(ref active);
        });

        await using var provider = BuildProvider(
            dbPrefix,
            [BrokerDestination("dest-a"), BrokerDestination("dest-b"), BrokerDestination("dest-c")],
            broker);

        using (var seedScope = provider.CreateScope())
        {
            var ingestion = seedScope.ServiceProvider.GetRequiredService<IEventIngestionService>();
            await ingestion.RegisterAsync(new RegisterEventRequest(
                "orders", "123", "order.paid", DateTimeOffset.UtcNow,
                JsonDocument.Parse("""{"amount":100}""").RootElement.Clone()));
        }

        var worker = new OutboxWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DispatchOptions
            {
                BatchSize = 10,
                MaxDegreeOfParallelism = 3,
                InstanceId = "worker-test"
            }),
            new SystemClock(),
            NullLogger<OutboxWorker>.Instance);

        var processed = await worker.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(3, processed);
        Assert.True(maxObservedConcurrency >= 2, $"Expected parallel dispatch, max concurrency was {maxObservedConcurrency}");

        using var verifyScope = provider.CreateScope();
        var ops = verifyScope.ServiceProvider.GetRequiredService<IOutboxOpsStore>();
        var stats = await ops.GetStatsAsync();
        Assert.Equal(3, stats.Completed);
        Assert.Equal(0, stats.Pending);

        var dispatchDb = verifyScope.ServiceProvider.GetRequiredService<DispatchDbContext>();
        var attempts = await dispatchDb.Attempts.ToListAsync();
        Assert.Equal(3, attempts.Count);
        Assert.All(attempts, a => Assert.True(a.Success));
    }

    [Fact]
    public async Task ProcessBatchAsync_moves_item_to_failed_when_max_attempts_exhausted()
    {
        var dbPrefix = Guid.NewGuid().ToString();
        var broker = new FakeBroker((_, _, _) => throw new InvalidOperationException("broker unavailable"));

        await using var provider = BuildProvider(
            dbPrefix,
            [BrokerDestination("dest-fail", maxAttempts: 1)],
            broker);

        using (var seedScope = provider.CreateScope())
        {
            var ingestion = seedScope.ServiceProvider.GetRequiredService<IEventIngestionService>();
            await ingestion.RegisterAsync(new RegisterEventRequest(
                "orders", "999", "order.paid", DateTimeOffset.UtcNow,
                JsonDocument.Parse("""{"amount":50}""").RootElement.Clone()));
        }

        var worker = new OutboxWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DispatchOptions
            {
                BatchSize = 10,
                MaxDegreeOfParallelism = 1,
                InstanceId = "worker-test"
            }),
            new SystemClock(),
            NullLogger<OutboxWorker>.Instance);

        var processed = await worker.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, processed);

        using var verifyScope = provider.CreateScope();
        var ops = verifyScope.ServiceProvider.GetRequiredService<IOutboxOpsStore>();
        var stats = await ops.GetStatsAsync();
        Assert.Equal(1, stats.Failed);

        var deadLetters = await ops.ListDeadLettersAsync();
        Assert.Single(deadLetters);
        Assert.Equal("broker unavailable", deadLetters[0].LastError);
    }

    [Fact]
    public async Task ProcessBatchAsync_dispatches_callback_and_schedules_retry_on_5xx_or_fails_on_400()
    {
        var dbPrefix = Guid.NewGuid().ToString();
        var statusToReturn = System.Net.HttpStatusCode.ServiceUnavailable;
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusToReturn) { Content = new StringContent("err") }));
        using var client = new HttpClient(handler);

        var callback5xx = new DestinationSnapshot(
            Guid.NewGuid(), "hook-5xx", DestinationKind.Callback, null, null, null,
            "https://hooks.example.com/retry", "POST", null, null,
            MaxAttempts: 3, InitialRetryDelaySeconds: 10);
        var callback400 = new DestinationSnapshot(
            Guid.NewGuid(), "hook-400", DestinationKind.Callback, null, null, null,
            "https://hooks.example.com/bad", "POST", null, null,
            MaxAttempts: 3, InitialRetryDelaySeconds: 10);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IConfigurationService>(new FakeConfigurationService([callback5xx, callback400]));
        services.AddSingleton<IDestinationSecretProvider>(new NullSecretProvider());
        services.AddSingleton<IHttpClientFactory>(new SingleClientFactory(client));
        services.AddSingleton(Options.Create(new DispatchOptions()));
        services.AddDbContext<IngestionDbContext>(o => o.UseInMemoryDatabase($"{dbPrefix}-ingestion"));
        services.AddDbContext<DispatchDbContext>(o => o.UseInMemoryDatabase($"{dbPrefix}-dispatch"));
        services.AddScoped<IngestionService>();
        services.AddScoped<IEventIngestionService>(sp => sp.GetRequiredService<IngestionService>());
        services.AddScoped<IOutboxStore>(sp => sp.GetRequiredService<IngestionService>());
        services.AddScoped<IOutboxOpsStore>(sp => sp.GetRequiredService<IngestionService>());
        services.AddScoped<CallbackExecutor>();
        services.AddScoped<IAttemptQuery, AttemptQuery>();

        await using var provider = services.BuildServiceProvider();

        Guid eventId;
        using (var seedScope = provider.CreateScope())
        {
            var ingestion = seedScope.ServiceProvider.GetRequiredService<IEventIngestionService>();
            var res = await ingestion.RegisterAsync(new RegisterEventRequest(
                "orders", "555", "order.paid", DateTimeOffset.UtcNow,
                JsonDocument.Parse("""{"ok":true}""").RootElement.Clone()));
            eventId = res.EventId;
        }

        // First destination returns 503 (retryable -> back to Pending); swap handler to 400 for second.
        var callCount = 0;
        var perUrlHandler = new StubHttpMessageHandler((req, _) =>
        {
            Interlocked.Increment(ref callCount);
            var code = req.RequestUri!.AbsolutePath.EndsWith("/retry")
                ? System.Net.HttpStatusCode.ServiceUnavailable
                : System.Net.HttpStatusCode.BadRequest;
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent("detail") });
        });
        using var perUrlClient = new HttpClient(perUrlHandler);

        var services2 = new ServiceCollection();
        services2.AddLogging();
        services2.AddSingleton<IClock, SystemClock>();
        services2.AddSingleton<IConfigurationService>(new FakeConfigurationService([callback5xx, callback400]));
        services2.AddSingleton<IDestinationSecretProvider>(new NullSecretProvider());
        services2.AddSingleton<IHttpClientFactory>(new SingleClientFactory(perUrlClient));
        services2.AddSingleton(Options.Create(new DispatchOptions()));
        services2.AddDbContext<IngestionDbContext>(o => o.UseInMemoryDatabase($"{dbPrefix}-ingestion"));
        services2.AddDbContext<DispatchDbContext>(o => o.UseInMemoryDatabase($"{dbPrefix}-dispatch"));
        services2.AddScoped<IngestionService>();
        services2.AddScoped<IOutboxStore>(sp => sp.GetRequiredService<IngestionService>());
        services2.AddScoped<IOutboxOpsStore>(sp => sp.GetRequiredService<IngestionService>());
        services2.AddScoped<CallbackExecutor>();
        services2.AddScoped<IAttemptQuery, AttemptQuery>();
        await using var provider2 = services2.BuildServiceProvider();

        var worker = new OutboxWorker(
            provider2.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DispatchOptions { BatchSize = 10, MaxDegreeOfParallelism = 1, InstanceId = "w1" }),
            new SystemClock(),
            NullLogger<OutboxWorker>.Instance);

        Assert.Equal(2, await worker.ProcessBatchAsync(CancellationToken.None));
        Assert.Equal(2, callCount);

        using var verifyScope = provider2.CreateScope();
        var ops = verifyScope.ServiceProvider.GetRequiredService<IOutboxOpsStore>();
        var stats = await ops.GetStatsAsync();
        Assert.Equal(1, stats.Pending); // 503 scheduled for retry
        Assert.Equal(1, stats.Failed);  // 400 non-retryable dead-lettered

        // Exercise AttemptQuery (including empty-ids fast path)
        var attemptQuery = verifyScope.ServiceProvider.GetRequiredService<IAttemptQuery>();
        Assert.Empty(await attemptQuery.GetAttemptsAsync([]));
        var attempts = await attemptQuery.GetAttemptsAsync([eventId]);
        Assert.Equal(2, attempts.Count);
        Assert.Contains(attempts, a => a.DestinationName == "hook-5xx" && a.StatusCode == 503 && !a.Success);
        Assert.Contains(attempts, a => a.DestinationName == "hook-400" && a.StatusCode == 400 && !a.Success);
    }

    [Fact]
    public async Task ProcessBatchAsync_handles_lost_claim_without_throwing()
    {
        var dbPrefix = Guid.NewGuid().ToString();
        var item = new OutboxItem(
            Guid.NewGuid(), Guid.NewGuid(), "orders", "1", "order.paid",
            DateTimeOffset.UtcNow, "{}", BrokerDestination("lost-dest"), Attempts: 0);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IMessageBroker>(new FakeBroker((_, _, _) => Task.CompletedTask));
        services.AddSingleton<IOutboxStore>(new ClaimLosingOutboxStore(item));
        services.AddDbContext<DispatchDbContext>(o => o.UseInMemoryDatabase($"{dbPrefix}-dispatch"));
        await using var provider = services.BuildServiceProvider();

        var worker = new OutboxWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DispatchOptions { BatchSize = 10, MaxDegreeOfParallelism = 1, InstanceId = "w1" }),
            new SystemClock(),
            NullLogger<OutboxWorker>.Instance);

        var processed = await worker.ProcessBatchAsync(CancellationToken.None);
        Assert.Equal(1, processed);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class NullSecretProvider : IDestinationSecretProvider
    {
        public Task<DestinationAuthHeader?> GetAuthHeaderAsync(Guid destinationId, CancellationToken ct = default) =>
            Task.FromResult<DestinationAuthHeader?>(null);
    }

    private sealed class ClaimLosingOutboxStore(OutboxItem item) : IOutboxStore
    {
        private bool _claimed;
        public Task<IReadOnlyList<OutboxItem>> ClaimDueAsync(int batchSize, string instanceId, TimeSpan claimVisibilityTimeout, CancellationToken ct = default)
        {
            if (_claimed) return Task.FromResult<IReadOnlyList<OutboxItem>>([]);
            _claimed = true;
            return Task.FromResult<IReadOnlyList<OutboxItem>>([item]);
        }

        public Task<bool> MarkCompletedAsync(Guid outboxId, string instanceId, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> MarkRetryAsync(Guid outboxId, string instanceId, DateTimeOffset nextAttemptAt, string error, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> MarkFailedAsync(Guid outboxId, string instanceId, string error, CancellationToken ct = default) => Task.FromResult(false);
    }
}
