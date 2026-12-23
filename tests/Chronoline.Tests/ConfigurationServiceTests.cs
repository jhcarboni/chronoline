using Chronoline.Modules.Configuration;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace Chronoline.Tests;

public class ConfigurationServiceTests
{
    private static (ConfigurationDbContext Db, ConfigurationService Service) CreateService(
        bool allowPrivateCallbackAddresses = false)
    {
        var options = new DbContextOptionsBuilder<ConfigurationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new ConfigurationDbContext(options);
        var service = new ConfigurationService(
            db,
            new SystemClock(),
            new PassThroughSecretProtector(),
            Options.Create(new CallbackSecurityOptions { AllowPrivateCallbackAddresses = allowPrivateCallbackAddresses }));
        return (db, service);
    }

    [Fact]
    public async Task EventType_crud_trims_fields_orders_list_and_deletes()
    {
        var (db, service) = CreateService();
        await using var _ = db;

        var b = await service.CreateEventTypeAsync(new CreateEventTypeRequest("  payments ", " payment.settled ", "Settled"));
        var a = await service.CreateEventTypeAsync(new CreateEventTypeRequest("orders", "order.paid", null));

        Assert.Equal("payments", b.Domain);
        Assert.Equal("payment.settled", b.Name);
        Assert.True(b.IsActive);

        var fetched = await service.GetEventTypeAsync(a.Id);
        Assert.NotNull(fetched);
        Assert.Equal("order.paid", fetched.Name);
        Assert.Null(await service.GetEventTypeAsync(Guid.NewGuid()));

        var list = await service.ListEventTypesAsync();
        Assert.Equal(2, list.Count);
        Assert.Equal("orders", list[0].Domain);
        Assert.Equal("payments", list[1].Domain);

        Assert.True(await service.DeleteEventTypeAsync(b.Id));
        Assert.False(await service.DeleteEventTypeAsync(b.Id));
        Assert.Single(await service.ListEventTypesAsync());
    }

    [Theory]
    [InlineData("", "order.paid")]
    [InlineData("   ", "order.paid")]
    [InlineData("orders", "")]
    [InlineData("orders", "   ")]
    public async Task CreateEventType_rejects_blank_domain_or_name(string domain, string name)
    {
        var (db, service) = CreateService();
        await using var _ = db;

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            service.CreateEventTypeAsync(new CreateEventTypeRequest(domain, name, null)));
    }

    [Fact]
    public async Task AddDestination_handles_broker_callback_clamping_headers_and_deletion()
    {
        var (db, service) = CreateService();
        await using var _ = db;

        // Unknown event type returns null.
        var missing = await service.AddDestinationAsync(Guid.NewGuid(), new CreateDestinationRequest(
            "d", DestinationKind.Broker, BrokerKind.RabbitMq, "ex", "rk", null, null, null, null, null));
        Assert.Null(missing);

        var type = await service.CreateEventTypeAsync(new CreateEventTypeRequest("orders", "order.paid", null));

        var broker = await service.AddDestinationAsync(type.Id, new CreateDestinationRequest(
            Name: "  billing-queue ",
            Kind: DestinationKind.Broker,
            Broker: null, // defaults to RabbitMq
            Exchange: "chronoline.events",
            RoutingKey: "orders.order.paid",
            Url: null,
            HttpMethod: null,
            Headers: null,
            AuthHeaderName: null,
            AuthHeaderValue: null,
            MaxAttempts: 99,               // clamped to 20
            InitialRetryDelaySeconds: 0)); // clamped to 1

        Assert.NotNull(broker);
        Assert.Equal("billing-queue", broker.Name);
        Assert.Equal(BrokerKind.RabbitMq, broker.Broker);
        Assert.Equal(20, broker.MaxAttempts);
        Assert.Equal(1, broker.InitialRetryDelaySeconds);
        Assert.False(broker.HasAuthHeaderValue);

        var callback = await service.AddDestinationAsync(type.Id, new CreateDestinationRequest(
            Name: "erp-webhook",
            Kind: DestinationKind.Callback,
            Broker: null,
            Exchange: null,
            RoutingKey: null,
            Url: "https://hooks.example.com/order-paid",
            HttpMethod: "put",
            Headers: new Dictionary<string, string> { ["X-Source"] = "chronoline" },
            AuthHeaderName: "X-Token",
            AuthHeaderValue: "secret",
            MaxAttempts: 0,                   // clamped to 1
            InitialRetryDelaySeconds: 9999)); // clamped to 3600

        Assert.NotNull(callback);
        Assert.Equal("PUT", callback.HttpMethod);
        Assert.Equal("chronoline", callback.Headers?["X-Source"]);
        Assert.Equal(1, callback.MaxAttempts);
        Assert.Equal(3600, callback.InitialRetryDelaySeconds);
        Assert.True(callback.HasAuthHeaderValue);

        // Delete destination
        Assert.True(await service.DeleteDestinationAsync(broker.Id));
        Assert.False(await service.DeleteDestinationAsync(broker.Id));

        var updated = await service.GetEventTypeAsync(type.Id);
        Assert.NotNull(updated);
        Assert.Single(updated.Destinations);
        Assert.Equal("erp-webhook", updated.Destinations[0].Name);
    }

    [Fact]
    public async Task AddDestination_validates_kind_routing_key_and_callback_url()
    {
        var (db, service) = CreateService(allowPrivateCallbackAddresses: false);
        await using var _ = db;

        var type = await service.CreateEventTypeAsync(new CreateEventTypeRequest("orders", "order.paid", null));

        // Missing name
        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.AddDestinationAsync(type.Id,
            new CreateDestinationRequest("  ", DestinationKind.Broker, BrokerKind.RabbitMq, null, "rk", null, null, null, null, null)));

        // Broker without routing key
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddDestinationAsync(type.Id,
            new CreateDestinationRequest("q", DestinationKind.Broker, BrokerKind.RabbitMq, "ex", "  ", null, null, null, null, null)));

        // Callback with non-http URL
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddDestinationAsync(type.Id,
            new CreateDestinationRequest("hook", DestinationKind.Callback, null, null, null, "ftp://example.com/hook", null, null, null, null)));

        // Callback with private IP blocked
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddDestinationAsync(type.Id,
            new CreateDestinationRequest("hook", DestinationKind.Callback, null, null, null, "http://127.0.0.1/hook", null, null, null, null)));

        // Unknown DestinationKind
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.AddDestinationAsync(type.Id,
            new CreateDestinationRequest("bad", (DestinationKind)99, null, null, null, null, null, null, null, null)));
    }

    [Fact]
    public async Task GetDestinationsAsync_returns_only_active_event_types_and_destinations()
    {
        var (db, service) = CreateService();
        await using var _ = db;

        var activeType = await service.CreateEventTypeAsync(new CreateEventTypeRequest("orders", "order.paid", null));
        var d1 = await service.AddDestinationAsync(activeType.Id, new CreateDestinationRequest(
            "active-dest", DestinationKind.Broker, BrokerKind.RabbitMq, "ex", "rk.1", null, null, null, null, null));
        var d2 = await service.AddDestinationAsync(activeType.Id, new CreateDestinationRequest(
            "inactive-dest", DestinationKind.Broker, BrokerKind.RabbitMq, "ex", "rk.2", null, null, null, null, null));

        // Deactivate second destination directly in DB.
        var entity = await db.Destinations.FirstAsync(x => x.Id == d2!.Id);
        entity.IsActive = false;
        await db.SaveChangesAsync();

        var snapshots = await service.GetDestinationsAsync("orders", "order.paid");
        var single = Assert.Single(snapshots);
        Assert.Equal(d1!.Id, single.DestinationId);

        // Deactivate event type -> no snapshots returned.
        var typeEntity = await db.EventTypes.FirstAsync(x => x.Id == activeType.Id);
        typeEntity.IsActive = false;
        await db.SaveChangesAsync();

        Assert.Empty(await service.GetDestinationsAsync("orders", "order.paid"));
        Assert.Null(await service.GetAuthHeaderAsync(d1.Id));
    }
}
