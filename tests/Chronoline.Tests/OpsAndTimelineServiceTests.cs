using System.Text.Json;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Dispatch;
using Chronoline.Modules.Ingestion;
using Chronoline.Modules.Timeline;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chronoline.Tests;

public class OpsAndTimelineServiceTests
{
    private sealed class FakeConfigurationService(IReadOnlyList<DestinationSnapshot> destinations)
        : IConfigurationService
    {
        public Task<IReadOnlyList<DestinationSnapshot>> GetDestinationsAsync(
            string domain, string eventTypeName, CancellationToken ct = default) =>
            Task.FromResult(destinations);

        public Task<IReadOnlyList<EventTypeDto>> ListEventTypesAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<EventTypeDto?> GetEventTypeAsync(Guid id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<EventTypeDto> CreateEventTypeAsync(CreateEventTypeRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<EventTypeDto?> UpdateEventTypeAsync(Guid id, UpdateEventTypeRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteEventTypeAsync(Guid id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DestinationDto?> AddDestinationAsync(Guid eventTypeId, CreateDestinationRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DestinationDto?> UpdateDestinationAsync(Guid destinationId, UpdateDestinationRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteDestinationAsync(Guid destinationId, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private static (IngestionDbContext IngestionDb, DispatchDbContext DispatchDb, IngestionService Ingestion, OpsService Ops, TimelineService Timeline) CreateStack(
        IReadOnlyList<DestinationSnapshot> destinations)
    {
        var suffix = Guid.NewGuid().ToString();
        var ingestionDb = new IngestionDbContext(new DbContextOptionsBuilder<IngestionDbContext>()
            .UseInMemoryDatabase($"ingestion-{suffix}").Options);
        var dispatchDb = new DispatchDbContext(new DbContextOptionsBuilder<DispatchDbContext>()
            .UseInMemoryDatabase($"dispatch-{suffix}").Options);

        var ingestion = new IngestionService(
            ingestionDb,
            new FakeConfigurationService(destinations),
            new SystemClock(),
            NullLogger<IngestionService>.Instance);

        var ops = new OpsService(
            dispatchDb,
            ingestion,
            ingestion,
            NullLogger<OpsService>.Instance);

        var timeline = new TimelineService(ingestion, new AttemptQuery(dispatchDb));
        return (ingestionDb, dispatchDb, ingestion, ops, timeline);
    }

    [Fact]
    public async Task TimelineService_composes_events_with_attempts_and_handles_missing_event()
    {
        var broker = new DestinationSnapshot(
            Guid.NewGuid(), "billing-queue", DestinationKind.Broker, BrokerKind.RabbitMq,
            "chronoline.events", "orders.paid", null, null, null, null, 3, 5);
        var (ingDb, dispDb, ingestion, _, timeline) = CreateStack([broker]);
        await using var _1 = ingDb;
        await using var _2 = dispDb;

        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
        var e1 = await ingestion.RegisterAsync(new RegisterEventRequest(
            "orders", "ord-1", "order.created", t0,
            JsonDocument.Parse("""{"step":1}""").RootElement.Clone()));
        var e2 = await ingestion.RegisterAsync(new RegisterEventRequest(
            "orders", "ord-1", "order.paid", t0.AddMinutes(1),
            JsonDocument.Parse("""{"step":2}""").RootElement.Clone()));

        dispDb.Attempts.Add(new DispatchAttempt
        {
            Id = Guid.NewGuid(),
            OutboxMessageId = Guid.NewGuid(),
            EventId = e2.EventId,
            DestinationName = "billing-queue",
            Kind = DestinationKind.Broker,
            AttemptNumber = 1,
            StartedAt = t0.AddMinutes(1).AddSeconds(2),
            DurationMs = 15,
            Success = true
        });
        await dispDb.SaveChangesAsync();

        var entries = await timeline.GetTimelineAsync("orders", "ord-1");
        Assert.Equal(2, entries.Count);
        Assert.Equal("order.created", entries[0].Event.EventType);
        Assert.Empty(entries[0].Attempts);
        Assert.Equal("order.paid", entries[1].Event.EventType);
        Assert.Single(entries[1].Attempts);

        var single = await timeline.GetEventAsync(e2.EventId);
        Assert.NotNull(single);
        Assert.Single(single.Attempts);

        Assert.Null(await timeline.GetEventAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task OpsService_filters_recent_errors_and_manages_dead_letter_lifecycle()
    {
        var hook = new DestinationSnapshot(
            Guid.NewGuid(), "erp-webhook", DestinationKind.Callback, null,
            null, null, "https://hooks.example.com/erp", "POST", null, null, 2, 5);
        var (ingDb, dispDb, ingestion, ops, _) = CreateStack([hook]);
        await using var _1 = ingDb;
        await using var _2 = dispDb;

        var reg = await ingestion.RegisterAsync(new RegisterEventRequest(
            "orders", "ord-99", "order.paid", DateTimeOffset.UtcNow,
            JsonDocument.Parse("""{"total":42.5}""").RootElement.Clone()));

        var claimed = await ingestion.ClaimDueAsync(10, "worker-1", TimeSpan.FromMinutes(10));
        var outboxId = Assert.Single(claimed).Id;

        var now = DateTimeOffset.UtcNow;
        dispDb.Attempts.AddRange(
            new DispatchAttempt
            {
                Id = Guid.NewGuid(),
                OutboxMessageId = outboxId,
                EventId = reg.EventId,
                DestinationName = "erp-webhook",
                Kind = DestinationKind.Callback,
                AttemptNumber = 1,
                StartedAt = now.AddSeconds(-30),
                DurationMs = 120,
                Success = false,
                StatusCode = 500,
                ResponseBody = "upstream error",
                Error = "HTTP 500"
            },
            new DispatchAttempt
            {
                Id = Guid.NewGuid(),
                OutboxMessageId = Guid.NewGuid(),
                EventId = reg.EventId,
                DestinationName = "billing-queue",
                Kind = DestinationKind.Broker,
                AttemptNumber = 1,
                StartedAt = now.AddSeconds(-10),
                DurationMs = 15,
                Success = false,
                Error = "broker closed"
            },
            new DispatchAttempt
            {
                Id = Guid.NewGuid(),
                OutboxMessageId = Guid.NewGuid(),
                EventId = reg.EventId,
                DestinationName = "healthy-hook",
                Kind = DestinationKind.Callback,
                AttemptNumber = 1,
                StartedAt = now.AddSeconds(-5),
                DurationMs = 10,
                Success = true,
                StatusCode = 200
            });
        await dispDb.SaveChangesAsync();

        // Filter recent errors
        var allErrors = await ops.ListRecentErrorsAsync();
        Assert.Equal(2, allErrors.Count);
        Assert.Equal("billing-queue", allErrors[0].DestinationName); // newest first

        var onlyCallbacks = await ops.ListRecentErrorsAsync(kind: DestinationKind.Callback);
        Assert.Single(onlyCallbacks);
        Assert.Equal("erp-webhook", onlyCallbacks[0].DestinationName);

        var byDest = await ops.ListRecentErrorsAsync(destination: "billing");
        Assert.Single(byDest);
        Assert.Equal("billing-queue", byDest[0].DestinationName);

        // Move outbox row to Failed (dead letter)
        Assert.True(await ingestion.MarkFailedAsync(outboxId, "worker-1", "HTTP 500"));

        var stats = await ops.GetOutboxStatsAsync();
        Assert.Equal(1, stats.Failed);

        var list = await ops.ListDeadLettersAsync();
        Assert.Single(list);

        var detail = await ops.GetDeadLetterAsync(outboxId);
        Assert.NotNull(detail);
        Assert.Equal(42.5, detail.Payload.GetProperty("total").GetDouble());
        Assert.Single(detail.Attempts);
        Assert.Equal("upstream error", detail.Attempts[0].ResponseBody);
        Assert.Null(await ops.GetDeadLetterAsync(Guid.NewGuid()));

        // Requeue dead letter -> back to Pending; second requeue returns false
        Assert.True(await ops.RequeueDeadLetterAsync(outboxId));
        Assert.False(await ops.RequeueDeadLetterAsync(outboxId));

        // Fail again and discard
        var reclaimed = await ingestion.ClaimDueAsync(10, "worker-1", TimeSpan.FromMinutes(10));
        Assert.Single(reclaimed);
        Assert.True(await ingestion.MarkFailedAsync(outboxId, "worker-1", "HTTP 500"));
        Assert.True(await ops.DiscardDeadLetterAsync(outboxId));
        Assert.False(await ops.DiscardDeadLetterAsync(outboxId));

        var finalStats = await ops.GetOutboxStatsAsync();
        Assert.Equal(1, finalStats.Discarded);
        Assert.Equal(0, finalStats.Failed);
    }
}
