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

public class RetentionCleanupWorkerTests
{
    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class EmptyConfigService : IConfigurationService
    {
        public Task<IReadOnlyList<DestinationSnapshot>> GetDestinationsAsync(string domain, string eventTypeName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DestinationSnapshot>>([]);
        public Task<IReadOnlyList<EventTypeDto>> ListEventTypesAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<EventTypeDto?> GetEventTypeAsync(Guid id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<EventTypeDto> CreateEventTypeAsync(CreateEventTypeRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<EventTypeDto?> UpdateEventTypeAsync(Guid id, UpdateEventTypeRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteEventTypeAsync(Guid id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DestinationDto?> AddDestinationAsync(Guid eventTypeId, CreateDestinationRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DestinationDto?> UpdateDestinationAsync(Guid destinationId, UpdateDestinationRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteDestinationAsync(Guid destinationId, CancellationToken ct = default) => throw new NotImplementedException();
    }

    [Fact]
    public async Task RunOnceAsync_purges_only_aged_completed_discarded_outbox_and_old_attempts_while_preserving_dlq_and_events()
    {
        var now = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var prefix = Guid.NewGuid().ToString("N");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IClock>(new FixedClock(now));
        services.AddSingleton<IConfigurationService>(new EmptyConfigService());
        services.AddDbContext<IngestionDbContext>(o => o.UseInMemoryDatabase($"{prefix}-ing"));
        services.AddDbContext<DispatchDbContext>(o => o.UseInMemoryDatabase($"{prefix}-disp"));
        services.AddScoped<IngestionService>();
        services.AddScoped<IOutboxRetentionStore>(sp => sp.GetRequiredService<IngestionService>());

        await using var provider = services.BuildServiceProvider();

        using (var seedScope = provider.CreateScope())
        {
            var ingDb = seedScope.ServiceProvider.GetRequiredService<IngestionDbContext>();
            var dispDb = seedScope.ServiceProvider.GetRequiredService<DispatchDbContext>();

            var evtId = Guid.NewGuid();
            ingDb.Events.Add(new EventRecord
            {
                Id = evtId,
                Domain = "orders",
                ExternalId = "1",
                EventType = "order.paid",
                OccurredAt = now.AddDays(-120),
                ReceivedAt = now.AddDays(-120),
                PayloadJson = "{}"
            });

            // 3 old completed (should be purged across multiple batches with BatchSize=2)
            for (var i = 0; i < 3; i++)
            {
                ingDb.Outbox.Add(new OutboxMessage
                {
                    Id = Guid.NewGuid(),
                    EventId = evtId,
                    Status = OutboxStatus.Completed,
                    CreatedAt = now.AddDays(-45),
                    CompletedAt = now.AddDays(-40)
                });
            }

            // 1 old discarded (should be purged)
            ingDb.Outbox.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                EventId = evtId,
                Status = OutboxStatus.Discarded,
                CreatedAt = now.AddDays(-45),
                CompletedAt = now.AddDays(-35)
            });

            // 1 recent completed (MUST remain)
            ingDb.Outbox.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                EventId = evtId,
                Status = OutboxStatus.Completed,
                CreatedAt = now.AddDays(-5),
                CompletedAt = now.AddDays(-5)
            });

            // 1 very old Failed DLQ row + 1 very old Pending row (MUST NEVER be purged)
            ingDb.Outbox.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                EventId = evtId,
                Status = OutboxStatus.Failed,
                CreatedAt = now.AddDays(-200),
                CompletedAt = now.AddDays(-200)
            });
            ingDb.Outbox.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                EventId = evtId,
                Status = OutboxStatus.Pending,
                CreatedAt = now.AddDays(-200),
                NextAttemptAt = now.AddDays(-200)
            });

            // 2 old attempts (should be purged) + 1 recent attempt (MUST remain)
            dispDb.Attempts.AddRange(
                new DispatchAttempt { Id = Guid.NewGuid(), EventId = evtId, OutboxMessageId = Guid.NewGuid(), DestinationName = "d", StartedAt = now.AddDays(-100), Success = true },
                new DispatchAttempt { Id = Guid.NewGuid(), EventId = evtId, OutboxMessageId = Guid.NewGuid(), DestinationName = "d", StartedAt = now.AddDays(-95), Success = false },
                new DispatchAttempt { Id = Guid.NewGuid(), EventId = evtId, OutboxMessageId = Guid.NewGuid(), DestinationName = "d", StartedAt = now.AddDays(-10), Success = true });

            await ingDb.SaveChangesAsync();
            await dispDb.SaveChangesAsync();
        }

        var worker = new RetentionCleanupWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new RetentionOptions
            {
                Enabled = true,
                CompletedOutboxRetentionDays = 30,
                DiscardedOutboxRetentionDays = 30,
                DispatchAttemptsRetentionDays = 90,
                BatchSize = 2
            }),
            new FixedClock(now),
            NullLogger<RetentionCleanupWorker>.Instance);

        var result = await worker.RunOnceAsync();

        Assert.Equal(4, result.OutboxRowsDeleted);
        Assert.Equal(2, result.AttemptRowsDeleted);

        using var verifyScope = provider.CreateScope();
        var verifyIng = verifyScope.ServiceProvider.GetRequiredService<IngestionDbContext>();
        var verifyDisp = verifyScope.ServiceProvider.GetRequiredService<DispatchDbContext>();

        // Timeline EventRecord is untouched.
        Assert.Equal(1, await verifyIng.Events.CountAsync());

        // Remaining outbox: 1 recent Completed + 1 Failed (DLQ) + 1 Pending.
        var remaining = await verifyIng.Outbox.ToListAsync();
        Assert.Equal(3, remaining.Count);
        Assert.Contains(remaining, x => x.Status == OutboxStatus.Completed);
        Assert.Contains(remaining, x => x.Status == OutboxStatus.Failed);
        Assert.Contains(remaining, x => x.Status == OutboxStatus.Pending);

        // Remaining attempts: 1 recent attempt.
        Assert.Equal(1, await verifyDisp.Attempts.CountAsync());
    }
}
