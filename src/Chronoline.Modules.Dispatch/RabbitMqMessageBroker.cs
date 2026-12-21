using System.Text;
using Chronoline.Modules.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Chronoline.Modules.Dispatch;

/// <summary>RabbitMQ implementation of <see cref="IMessageBroker"/>.</summary>
public sealed class RabbitMqMessageBroker(
    IOptions<RabbitMqOptions> options,
    ILogger<RabbitMqMessageBroker> logger) : IMessageBroker, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection? _connection;
    private IChannel? _channel;

    public BrokerKind Kind => BrokerKind.RabbitMq;

    public async Task PublishAsync(DestinationSnapshot destination, string payloadJson, CancellationToken ct = default)
    {
        var channel = await GetChannelAsync(ct);
        var exchange = destination.Exchange ?? string.Empty;
        var routingKey = destination.RoutingKey
            ?? throw new InvalidOperationException("Broker destination has no routing key.");

        if (!string.IsNullOrEmpty(exchange))
        {
            await channel.ExchangeDeclareAsync(
                exchange, ExchangeType.Topic, durable: true, autoDelete: false,
                cancellationToken: ct);
        }

        var properties = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = Guid.NewGuid().ToString(),
            Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        };

        await channel.BasicPublishAsync(
            exchange, routingKey, mandatory: false, basicProperties: properties,
            body: Encoding.UTF8.GetBytes(payloadJson), cancellationToken: ct);

        logger.LogInformation(
            "Published to RabbitMQ exchange {Exchange} routing key {RoutingKey} ({Bytes} bytes)",
            string.IsNullOrEmpty(exchange) ? "(default)" : exchange, routingKey, payloadJson.Length);
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true }) return _channel;

        await _gate.WaitAsync(ct);
        try
        {
            if (_channel is { IsOpen: true }) return _channel;

            var o = options.Value;
            var factory = new ConnectionFactory
            {
                HostName = o.HostName,
                Port = o.Port,
                UserName = o.UserName,
                Password = o.Password,
                VirtualHost = o.VirtualHost
            };
            _connection = await factory.CreateConnectionAsync(ct);
            _channel = await _connection.CreateChannelAsync(cancellationToken: ct);
            return _channel;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null) await _channel.DisposeAsync();
        if (_connection is not null) await _connection.DisposeAsync();
        _gate.Dispose();
    }
}
