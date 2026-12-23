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
        public Task<bool> DeleteEventTypeAsync(Guid id, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<DestinationDto?> AddDestinationAsync(Guid eventTypeId, CreateDestinationRequest request, CancellationToken ct = default) =>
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
        "chronoline.events", "orders.order.paid", null, null, null, null, null,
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
}
