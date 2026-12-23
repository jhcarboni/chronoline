using System.Text.Json;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Dispatch;
using Chronoline.Modules.Ingestion;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Chronoline.IntegrationTests;

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("chronoline_test")
        .WithUsername("chronoline")
        .WithPassword("chronoline")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public ConfigurationDbContext CreateConfigDb() => new(
        new DbContextOptionsBuilder<ConfigurationDbContext>()
            .UseNpgsql(ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "configuration"))
            .Options);

    public IngestionDbContext CreateIngestionDb() => new(
        new DbContextOptionsBuilder<IngestionDbContext>()
            .UseNpgsql(ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "ingestion"))
            .Options);

    public DispatchDbContext CreateDispatchDb() => new(
        new DbContextOptionsBuilder<DispatchDbContext>()
            .UseNpgsql(ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dispatch"))
            .Options);

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        await using var configDb = CreateConfigDb();
        await configDb.Database.MigrateAsync();

        await using var ingestionDb = CreateIngestionDb();
        await ingestionDb.Database.MigrateAsync();

        await using var dispatchDb = CreateDispatchDb();
        await dispatchDb.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[Trait("Category", "Integration")]
public class PostgreSqlIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private IngestionService CreateIngestionService(IngestionDbContext ingDb, ConfigurationDbContext cfgDb)
    {
        var cfg = new ConfigurationService(
            cfgDb,
            new SystemClock(),
            new PassThroughSecretProtector(),
            Options.Create(new CallbackSecurityOptions { AllowPrivateCallbackAddresses = false }));
        return new IngestionService(ingDb, cfg, new SystemClock(), NullLogger<IngestionService>.Instance);
    }

    [Fact]
    public async Task Migrations_create_per_schema_history_and_ops_dlq_indexes()
    {
        await using var conn = new NpgsqlConnection(fixture.ConnectionString);
        await conn.OpenAsync();

        // Each module schema has its own __EFMigrationsHistory table.
        foreach (var schema in new[] { "configuration", "ingestion", "dispatch" })
        {
            await using var cmd = new NpgsqlCommand(
                $"SELECT COUNT(*) FROM {schema}.\"__EFMigrationsHistory\"", conn);
            var applied = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            Assert.True(applied >= 1, $"Expected migrations in schema '{schema}'.");
        }

        // Verify Ops/DLQ indexes exist in pg_indexes.
        await using var idxCmd = new NpgsqlCommand(
            """
            SELECT schemaname, indexname, indexdef
            FROM pg_indexes
            WHERE schemaname IN ('configuration', 'ingestion', 'dispatch')
            """, conn);
        var indexes = new List<(string Schema, string Name, string Def)>();
        await using var reader = await idxCmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            indexes.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));

        Assert.Contains(indexes, i => i.Schema == "ingestion" && i.Name == "IX_Outbox_Status_CompletedAt");
        Assert.Contains(indexes, i => i.Schema == "ingestion" && i.Name == "IX_Outbox_Status_CreatedAt");
        Assert.Contains(indexes, i => i.Schema == "configuration" && i.Name == "IX_ApiKeys_KeyHash");
        Assert.Contains(indexes, i => i.Schema == "dispatch" && i.Name == "IX_Attempts_StartedAt"
                                      && i.Def.Contains("DESC") && i.Def.Contains("false"));
    }

    [Fact]
    public async Task ClaimDueAsync_skip_locked_prevents_duplicate_claims_across_concurrent_instances()
    {
        var domain = $"skip-{Guid.NewGuid():N}";
        await using (var cfgDb = fixture.CreateConfigDb())
        {
            var cfg = new ConfigurationService(
                cfgDb, new SystemClock(), new PassThroughSecretProtector(),
                Options.Create(new CallbackSecurityOptions()));
            var et = await cfg.CreateEventTypeAsync(new CreateEventTypeRequest(domain, "order.paid", null));
            await cfg.AddDestinationAsync(et.Id, new CreateDestinationRequest(
                "q1", DestinationKind.Broker, BrokerKind.RabbitMq, "ex", "rk", null, null, null, null, null));
        }

        // Seed 10 due outbox rows for this isolated domain.
        var eventIds = new HashSet<Guid>();
        await using (var cfgDb = fixture.CreateConfigDb())
        await using (var ingDb = fixture.CreateIngestionDb())
        {
            var ingestion = CreateIngestionService(ingDb, cfgDb);
            for (var i = 0; i < 10; i++)
            {
                var r = await ingestion.RegisterAsync(new RegisterEventRequest(
                    domain, $"ext-{i}", "order.paid", DateTimeOffset.UtcNow,
                    JsonDocument.Parse("""{"i":1}""").RootElement.Clone()));
                eventIds.Add(r.EventId);
            }
        }

        // Two workers race concurrently with FOR UPDATE SKIP LOCKED.
        var taskA = Task.Run(async () =>
        {
            await using var cfgDb = fixture.CreateConfigDb();
            await using var ingDb = fixture.CreateIngestionDb();
            return await CreateIngestionService(ingDb, cfgDb)
                .ClaimDueAsync(6, "pg-instance-a", TimeSpan.FromMinutes(10));
        });
        var taskB = Task.Run(async () =>
        {
            await using var cfgDb = fixture.CreateConfigDb();
            await using var ingDb = fixture.CreateIngestionDb();
            return await CreateIngestionService(ingDb, cfgDb)
                .ClaimDueAsync(6, "pg-instance-b", TimeSpan.FromMinutes(10));
        });

        var results = await Task.WhenAll(taskA, taskB);
        var idsA = results[0].Where(x => eventIds.Contains(x.EventId)).Select(x => x.Id).ToHashSet();
        var idsB = results[1].Where(x => eventIds.Contains(x.EventId)).Select(x => x.Id).ToHashSet();

        // Zero overlap between workers.
        Assert.Empty(idsA.Intersect(idsB));

        // Claim any remaining rows in a third pass so all 10 are accounted for.
        await using var cfgDb3 = fixture.CreateConfigDb();
        await using var ingDb3 = fixture.CreateIngestionDb();
        var svc3 = CreateIngestionService(ingDb3, cfgDb3);
        var rest = await svc3.ClaimDueAsync(20, "pg-instance-c", TimeSpan.FromMinutes(10));
        var idsC = rest.Where(x => eventIds.Contains(x.EventId)).Select(x => x.Id).ToHashSet();

        var totalClaimed = idsA.Union(idsB).Union(idsC).ToHashSet();
        Assert.Equal(10, totalClaimed.Count);

        // Ownership enforcement via ExecuteUpdateAsync: wrong instance cannot finalize.
        var sampleId = idsA.FirstOrDefault();
        if (sampleId != Guid.Empty)
        {
            Assert.False(await svc3.MarkCompletedAsync(sampleId, "pg-instance-b"));
            Assert.True(await svc3.MarkCompletedAsync(sampleId, "pg-instance-a"));
        }

        // Clean up remaining claimed rows so other tests start clean.
        foreach (var id in idsA.Where(x => x != sampleId))
            await svc3.MarkCompletedAsync(id, "pg-instance-a");
        foreach (var id in idsB)
            await svc3.MarkCompletedAsync(id, "pg-instance-b");
        foreach (var id in idsC)
            await svc3.MarkCompletedAsync(id, "pg-instance-c");
    }

    [Fact]
    public async Task RegisterAsync_concurrent_idempotency_key_race_resolves_cleanly_on_postgres()
    {
        var domain = $"idem-{Guid.NewGuid():N}";
        var key = $"race-{Guid.NewGuid():N}";

        await using (var cfgDb = fixture.CreateConfigDb())
        {
            var cfg = new ConfigurationService(
                cfgDb, new SystemClock(), new PassThroughSecretProtector(),
                Options.Create(new CallbackSecurityOptions()));
            var et = await cfg.CreateEventTypeAsync(new CreateEventTypeRequest(domain, "order.paid", null));
            await cfg.AddDestinationAsync(et.Id, new CreateDestinationRequest(
                "q1", DestinationKind.Broker, BrokerKind.RabbitMq, "ex", "rk", null, null, null, null, null));
        }

        var tasks = Enumerable.Range(0, 5).Select(_ => Task.Run(async () =>
        {
            await using var cfgDb = fixture.CreateConfigDb();
            await using var ingDb = fixture.CreateIngestionDb();
            var ingestion = CreateIngestionService(ingDb, cfgDb);
            return await ingestion.RegisterAsync(new RegisterEventRequest(
                domain, "ext-race", "order.paid", DateTimeOffset.UtcNow,
                JsonDocument.Parse("""{"amount":99}""").RootElement.Clone(),
                IdempotencyKey: key));
        })).ToArray();

        var results = await Task.WhenAll(tasks);

        // Exactly one winner, four idempotent replays, all sharing the same EventId.
        var winner = Assert.Single(results, r => !r.AlreadyExisted);
        Assert.Equal(4, results.Count(r => r.AlreadyExisted));
        Assert.All(results, r => Assert.Equal(winner.EventId, r.EventId));

        await using var verifyDb = fixture.CreateIngestionDb();
        Assert.Equal(1, await verifyDb.Events.CountAsync(e => e.IdempotencyKey == key));
        Assert.Equal(1, await verifyDb.Outbox.CountAsync(o => o.EventId == winner.EventId));
    }

    [Fact]
    public async Task DeadLetter_requeue_discard_and_ApiKeyService_execute_update_paths_on_postgres()
    {
        var domain = $"dlq-{Guid.NewGuid():N}";
        await using (var cfgDb = fixture.CreateConfigDb())
        {
            var cfg = new ConfigurationService(
                cfgDb, new SystemClock(), new PassThroughSecretProtector(),
                Options.Create(new CallbackSecurityOptions()));
            var et = await cfg.CreateEventTypeAsync(new CreateEventTypeRequest(domain, "order.failed", null));
            await cfg.AddDestinationAsync(et.Id, new CreateDestinationRequest(
                "q1", DestinationKind.Broker, BrokerKind.RabbitMq, "ex", "rk", null, null, null, null, null));
        }

        Guid outboxId;
        await using (var cfgDb = fixture.CreateConfigDb())
        await using (var ingDb = fixture.CreateIngestionDb())
        {
            var svc = CreateIngestionService(ingDb, cfgDb);
            var reg = await svc.RegisterAsync(new RegisterEventRequest(
                domain, "ext-dlq", "order.failed", DateTimeOffset.UtcNow,
                JsonDocument.Parse("""{"x":1}""").RootElement.Clone()));
            var claimed = await svc.ClaimDueAsync(20, "dlq-worker", TimeSpan.FromMinutes(10));
            outboxId = claimed.Single(x => x.EventId == reg.EventId).Id;
            Assert.True(await svc.MarkRetryAsync(outboxId, "dlq-worker", DateTimeOffset.UtcNow.AddSeconds(-1), "temp err"));

            // Reclaim and mark failed
            var reclaimed = await svc.ClaimDueAsync(20, "dlq-worker", TimeSpan.FromMinutes(10));
            Assert.Contains(reclaimed, x => x.Id == outboxId);
            Assert.True(await svc.MarkFailedAsync(outboxId, "dlq-worker", "permanent err"));
        }

        // Concurrent requeue race -> only 1 wins.
        var requeues = await Task.WhenAll(
            Task.Run(async () =>
            {
                await using var cfgDb = fixture.CreateConfigDb();
                await using var ingDb = fixture.CreateIngestionDb();
                return await CreateIngestionService(ingDb, cfgDb).RequeueDeadLetterAsync(outboxId);
            }),
            Task.Run(async () =>
            {
                await using var cfgDb = fixture.CreateConfigDb();
                await using var ingDb = fixture.CreateIngestionDb();
                return await CreateIngestionService(ingDb, cfgDb).RequeueDeadLetterAsync(outboxId);
            }));
        Assert.Equal(1, requeues.Count(x => x));

        // Fail again and discard via ExecuteUpdateAsync.
        await using (var cfgDb = fixture.CreateConfigDb())
        await using (var ingDb = fixture.CreateIngestionDb())
        {
            var svc = CreateIngestionService(ingDb, cfgDb);
            var claimed = await svc.ClaimDueAsync(20, "dlq-worker", TimeSpan.FromMinutes(10));
            Assert.Contains(claimed, x => x.Id == outboxId && x.Generation == 1 && x.Attempts == 0);
            Assert.True(await svc.MarkFailedAsync(outboxId, "dlq-worker", "still failing"));
            Assert.True(await svc.DiscardDeadLetterAsync(outboxId));
            Assert.False(await svc.DiscardDeadLetterAsync(outboxId));
        }

        // ApiKeyService on real PostgreSQL (concurrent bootstrap seed + Validate LastUsedAt + Revoke ExecuteUpdateAsync).
        var bootstrapKey = $"chr_pg_boot_{Guid.NewGuid():N}";
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            await using var cfgDb = fixture.CreateConfigDb();
            var svc = new ApiKeyService(cfgDb, new SystemClock(), NullLogger<ApiKeyService>.Instance);
            await svc.EnsureBootstrapKeyAsync(bootstrapKey);
        })));

        await using (var cfgDb = fixture.CreateConfigDb())
        {
            var svc = new ApiKeyService(cfgDb, new SystemClock(), NullLogger<ApiKeyService>.Instance);
            var validated = await svc.ValidateAsync(bootstrapKey);
            Assert.NotNull(validated);
            Assert.True(await svc.RevokeAsync(validated.Id));
            Assert.False(await svc.RevokeAsync(validated.Id));
            Assert.Null(await svc.ValidateAsync(bootstrapKey));
        }

        // PurgeAsync ExecuteDeleteAsync on real PostgreSQL deletes old Discarded rows while preserving active/DLQ rows.
        await using (var cfgDb = fixture.CreateConfigDb())
        await using (var ingDb = fixture.CreateIngestionDb())
        {
            var svc = CreateIngestionService(ingDb, cfgDb);
            var purged = await svc.PurgeAsync(
                completedBefore: null,
                discardedBefore: DateTimeOffset.UtcNow.AddMinutes(1),
                batchSize: 100);
            Assert.True(purged >= 1);
            Assert.Null(await ingDb.Outbox.AsNoTracking().FirstOrDefaultAsync(x => x.Id == outboxId));
        }
    }
}
