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

    [Fact]
    public async Task UpdateEventType_and_UpdateDestination_support_toggle_edit_secret_rotation_and_validation()
    {
        var (db, service) = CreateService(allowPrivateCallbackAddresses: false);
        await using var _ = db;

        Assert.Null(await service.UpdateEventTypeAsync(Guid.NewGuid(), new UpdateEventTypeRequest(IsActive: false)));
        Assert.Null(await service.UpdateDestinationAsync(Guid.NewGuid(), new UpdateDestinationRequest(IsActive: false)));

        var type = await service.CreateEventTypeAsync(new CreateEventTypeRequest("orders", "order.updated", "Old"));
        var pausedType = await service.UpdateEventTypeAsync(type.Id, new UpdateEventTypeRequest(Description: "New desc", IsActive: false));
        Assert.NotNull(pausedType);
        Assert.False(pausedType.IsActive);
        Assert.Equal("New desc", pausedType.Description);

        await service.UpdateEventTypeAsync(type.Id, new UpdateEventTypeRequest(IsActive: true));

        var hook = await service.AddDestinationAsync(type.Id, new CreateDestinationRequest(
            "erp-hook", DestinationKind.Callback, null, null, null,
            "https://hooks.example.com/v1", "POST",
            new Dictionary<string, string> { ["X-Env"] = "prod" },
            "Authorization", "Bearer initial-secret",
            MaxAttempts: 5, InitialRetryDelaySeconds: 10));

        // Partial update (URL + pause) preserves existing auth secret.
        var edited = await service.UpdateDestinationAsync(hook!.Id, new UpdateDestinationRequest(
            Name: "erp-hook-v2",
            IsActive: false,
            Url: "https://hooks.example.com/v2",
            HttpMethod: "patch",
            MaxAttempts: 8,
            InitialRetryDelaySeconds: 20));
        Assert.NotNull(edited);
        Assert.Equal("erp-hook-v2", edited.Name);
        Assert.False(edited.IsActive);
        Assert.Equal("PATCH", edited.HttpMethod);
        Assert.Equal("https://hooks.example.com/v2", edited.Url);
        Assert.Equal(8, edited.MaxAttempts);
        Assert.Equal(20, edited.InitialRetryDelaySeconds);
        Assert.True(edited.HasAuthHeaderValue);
        Assert.Equal("Bearer initial-secret", (await service.GetAuthHeaderAsync(hook.Id))?.Value);

        // Rotate secret and clear custom headers.
        var rotated = await service.UpdateDestinationAsync(hook.Id, new UpdateDestinationRequest(
            ClearHeaders: true,
            AuthHeaderValue: "Bearer rotated-secret"));
        Assert.NotNull(rotated);
        Assert.Null(rotated.Headers);
        Assert.Equal("Bearer rotated-secret", (await service.GetAuthHeaderAsync(hook.Id))?.Value);

        // Clear auth header.
        var cleared = await service.UpdateDestinationAsync(hook.Id, new UpdateDestinationRequest(ClearAuthHeader: true));
        Assert.NotNull(cleared);
        Assert.False(cleared.HasAuthHeaderValue);
        Assert.Null(await service.GetAuthHeaderAsync(hook.Id));

        // SSRF check enforced on URL update.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.UpdateDestinationAsync(hook.Id, new UpdateDestinationRequest(Url: "http://169.254.169.254/meta")));

        // Broker validation enforced on routing key update.
        var broker = await service.AddDestinationAsync(type.Id, new CreateDestinationRequest(
            "q", DestinationKind.Broker, BrokerKind.RabbitMq, "ex1", "rk1", null, null, null, null, null));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.UpdateDestinationAsync(broker!.Id, new UpdateDestinationRequest(RoutingKey: "  ")));
        var updatedBroker = await service.UpdateDestinationAsync(broker!.Id, new UpdateDestinationRequest(
            Exchange: "ex2", RoutingKey: "rk2"));
        Assert.Equal("ex2", updatedBroker!.Exchange);
        Assert.Equal("rk2", updatedBroker.RoutingKey);
    }
}
