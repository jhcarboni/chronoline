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
        public Task<bool> DeleteEventTypeAsync(Guid id, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<DestinationDto?> AddDestinationAsync(Guid eventTypeId, CreateDestinationRequest request, CancellationToken ct = default) =>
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
        "chronoline.events", "orders.order.paid", null, null, null, null, null,
        MaxAttempts: 5, InitialRetryDelaySeconds: 5);

    private static DestinationSnapshot CallbackDestination() => new(
        Guid.NewGuid(), "erp-webhook", DestinationKind.Callback, null,
        null, null, "https://example.com/hook", "POST", null, null, null,
        MaxAttempts: 3, InitialRetryDelaySeconds: 5);

    [Fact]
    public async Task Register_queues_one_outbox_item_per_destination()
    {
        var service = CreateService([BrokerDestination(), CallbackDestination()]);

        var result = await service.RegisterAsync(Request());

        Assert.False(result.AlreadyExisted);
        Assert.Equal(2, result.DestinationsQueued);

        var claimed = await service.ClaimDueAsync(10);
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
        Assert.Single(await service.ClaimDueAsync(10));
    }
}
