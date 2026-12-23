using System.Text.Json;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Ingestion;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chronoline.Tests;

public class IngestionServiceTests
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

    private static IngestionService CreateService(IReadOnlyList<DestinationSnapshot> destinations)
    {
        var options = new DbContextOptionsBuilder<IngestionDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new IngestionService(
            new IngestionDbContext(options),
            new FakeConfigurationService(destinations),
            new SystemClock(),
            NullLogger<IngestionService>.Instance);
    }

    private static RegisterEventRequest Request(string? idempotencyKey = null) => new(
        Domain: "orders",
        ExternalId: "123",
        EventType: "order.paid",
        OccurredAt: DateTimeOffset.UtcNow,
        Payload: JsonDocument.Parse("""{"amount":199.90}""").RootElement.Clone(),
        IdempotencyKey: idempotencyKey);

    private static DestinationSnapshot BrokerDestination() => new(
        Guid.NewGuid(), "billing-queue", DestinationKind.Broker, BrokerKind.RabbitMq,
        "chronoline.events", "orders.order.paid", null, null, null, null,
        MaxAttempts: 5, InitialRetryDelaySeconds: 5);

    private static DestinationSnapshot CallbackDestination() => new(
        Guid.NewGuid(), "erp-webhook", DestinationKind.Callback, null,
        null, null, "https://example.com/hook", "POST", null, null,
        MaxAttempts: 3, InitialRetryDelaySeconds: 5);

    [Fact]
    public async Task Register_queues_one_outbox_item_per_destination()
    {
        var service = CreateService([BrokerDestination(), CallbackDestination()]);

        var result = await service.RegisterAsync(Request());

        Assert.False(result.AlreadyExisted);
        Assert.Equal(2, result.DestinationsQueued);

        var claimed = await service.ClaimDueAsync(10, "test-instance", TimeSpan.FromMinutes(10));
        Assert.Equal(2, claimed.Count);
        Assert.Contains(claimed, x => x.Destination.Kind == DestinationKind.Broker);
        Assert.Contains(claimed, x => x.Destination.Kind == DestinationKind.Callback);
        Assert.All(claimed, x => Assert.Equal(result.EventId, x.EventId));
    }

    [Fact]
    public async Task Register_without_destinations_only_records_the_event()
    {
        var service = CreateService([]);

        var result = await service.RegisterAsync(Request());

        Assert.Equal(0, result.DestinationsQueued);
        var timeline = await service.GetTimelineAsync("orders", "123");
        Assert.Single(timeline);
        Assert.Equal("order.paid", timeline[0].EventType);
    }

    [Fact]
    public async Task Idempotency_key_replay_returns_existing_event_without_duplicating()
    {
        var service = CreateService([BrokerDestination()]);

        var first = await service.RegisterAsync(Request("order-123-paid"));
        var second = await service.RegisterAsync(Request("order-123-paid"));

        Assert.False(first.AlreadyExisted);
        Assert.True(second.AlreadyExisted);
        Assert.Equal(first.EventId, second.EventId);

        var timeline = await service.GetTimelineAsync("orders", "123");
        Assert.Single(timeline);
        Assert.Single(await service.ClaimDueAsync(10, "test-instance", TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task Claimed_items_are_not_claimed_again_until_claim_goes_stale()
    {
        var service = CreateService([BrokerDestination()]);
        await service.RegisterAsync(Request());

        var first = await service.ClaimDueAsync(10, "instance-a", TimeSpan.FromMinutes(10));
        Assert.Single(first);

        // Another instance sees nothing while the claim is fresh.
        Assert.Empty(await service.ClaimDueAsync(10, "instance-b", TimeSpan.FromMinutes(10)));

        // With a zero visibility timeout the claim is stale and reclaimable.
        var reclaimed = await service.ClaimDueAsync(10, "instance-b", TimeSpan.Zero);
        Assert.Single(reclaimed);
        Assert.Equal(first[0].Id, reclaimed[0].Id);
    }

    [Fact]
    public async Task Only_the_claiming_instance_can_finalize()
    {
        var service = CreateService([BrokerDestination()]);
        await service.RegisterAsync(Request());
        var claimed = await service.ClaimDueAsync(10, "instance-a", TimeSpan.FromMinutes(10));

        Assert.False(await service.MarkCompletedAsync(claimed[0].Id, "instance-b"));
        Assert.True(await service.MarkCompletedAsync(claimed[0].Id, "instance-a"));

        var stats = await service.GetStatsAsync();
        Assert.Equal(1, stats.Completed);
        Assert.Equal(0, stats.Pending);
    }

    [Fact]
    public async Task Dead_letter_requeue_resets_attempts_and_bumps_generation()
    {
        var service = CreateService([BrokerDestination()]);
        await service.RegisterAsync(Request());
        var claimed = await service.ClaimDueAsync(10, "instance-a", TimeSpan.FromMinutes(10));
        Assert.True(await service.MarkFailedAsync(claimed[0].Id, "instance-a", "boom"));

        var deadLetters = await service.ListDeadLettersAsync();
        Assert.Single(deadLetters);
        Assert.Equal("boom", deadLetters[0].LastError);
        Assert.Equal(0, deadLetters[0].Generation);

        Assert.True(await service.RequeueDeadLetterAsync(claimed[0].Id));
        // Second requeue loses the race: no longer Failed.
        Assert.False(await service.RequeueDeadLetterAsync(claimed[0].Id));

        var reclaimed = await service.ClaimDueAsync(10, "instance-a", TimeSpan.FromMinutes(10));
        Assert.Single(reclaimed);
        Assert.Equal(0, reclaimed[0].Attempts);
        Assert.Equal(1, reclaimed[0].Generation);
    }

    [Fact]
    public async Task Dead_letter_discard_is_conditional_on_failed_state()
    {
        var service = CreateService([BrokerDestination()]);
        await service.RegisterAsync(Request());
        var claimed = await service.ClaimDueAsync(10, "instance-a", TimeSpan.FromMinutes(10));

        // Still Processing: discard must not apply.
        Assert.False(await service.DiscardDeadLetterAsync(claimed[0].Id));

        Assert.True(await service.MarkFailedAsync(claimed[0].Id, "instance-a", "boom"));
        Assert.True(await service.DiscardDeadLetterAsync(claimed[0].Id));
        Assert.False(await service.DiscardDeadLetterAsync(claimed[0].Id));

        var stats = await service.GetStatsAsync();
        Assert.Equal(1, stats.Discarded);
        Assert.Equal(0, stats.Failed);
    }

    [Fact]
    public async Task Idempotency_key_is_trimmed_on_register_and_replay()
    {
        var service = CreateService([BrokerDestination()]);

        var first = await service.RegisterAsync(Request("  order-123-paid  "));
        var second = await service.RegisterAsync(Request("order-123-paid"));

        Assert.False(first.AlreadyExisted);
        Assert.True(second.AlreadyExisted);
        Assert.Equal(first.EventId, second.EventId);
    }

    [Fact]
    public async Task Idempotency_key_concurrent_unique_violation_returns_winning_event()
    {
        var dbName = Guid.NewGuid().ToString();
        var winnerId = Guid.NewGuid();
        var interceptor = new InjectingDbUpdateExceptionInterceptor(() =>
        {
            var seedOptions = new DbContextOptionsBuilder<IngestionDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options;
            using var seedDb = new IngestionDbContext(seedOptions);
            seedDb.Events.Add(new EventRecord
            {
                Id = winnerId,
                Domain = "orders",
                ExternalId = "123",
                EventType = "order.paid",
                OccurredAt = DateTimeOffset.UtcNow,
                ReceivedAt = DateTimeOffset.UtcNow,
                PayloadJson = """{"amount":199.90}""",
                IdempotencyKey = "race-key"
            });
            seedDb.SaveChanges();

            return new DbUpdateException(
                "duplicate key",
                new Npgsql.PostgresException(
                    "duplicate key value violates unique constraint",
                    "ERROR",
                    "ERROR",
                    Npgsql.PostgresErrorCodes.UniqueViolation));
        });

        var options = new DbContextOptionsBuilder<IngestionDbContext>()
            .UseInMemoryDatabase(dbName)
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new IngestionDbContext(options);
        var service = new IngestionService(
            db,
            new FakeConfigurationService([BrokerDestination()]),
            new SystemClock(),
            NullLogger<IngestionService>.Instance);

        var result = await service.RegisterAsync(Request("race-key"));

        Assert.True(result.AlreadyExisted);
        Assert.Equal(winnerId, result.EventId);
        Assert.Equal(0, result.DestinationsQueued);
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Empty(await service.ClaimDueAsync(10, "test-instance", TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public async Task Non_unique_db_update_exception_is_not_swallowed()
    {
        var dbName = Guid.NewGuid().ToString();
        var interceptor = new InjectingDbUpdateExceptionInterceptor(() =>
            new DbUpdateException("transient db failure", new InvalidOperationException("boom")));

        var options = new DbContextOptionsBuilder<IngestionDbContext>()
            .UseInMemoryDatabase(dbName)
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new IngestionDbContext(options);
        var service = new IngestionService(
            db,
            new FakeConfigurationService([BrokerDestination()]),
            new SystemClock(),
            NullLogger<IngestionService>.Instance);

        await Assert.ThrowsAsync<DbUpdateException>(() => service.RegisterAsync(Request("some-key")));
    }

    private sealed class InjectingDbUpdateExceptionInterceptor(Func<DbUpdateException> exceptionFactory)
        : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private bool _triggered;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_triggered)
            {
                _triggered = true;
                throw exceptionFactory();
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
