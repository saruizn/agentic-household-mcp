using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace BuildingBlocks.Infrastructure.Messaging;

public interface IIntegrationEventPublisher
{
    Task PublishAsync(
        Guid eventId,
        string eventType,
        string routingKey,
        string payloadJson,
        string? traceParent,
        CancellationToken cancellationToken = default);
}

public sealed class RabbitMqConnectionProvider(
    IOptions<RabbitMqOptions> options,
    IConfiguration configuration) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IConnection? _connection;

    public string ExchangeName => options.Value.ExchangeName;

    public string? ResolveConnectionString()
    {
        if (!string.IsNullOrWhiteSpace(options.Value.ConnectionString))
        {
            return options.Value.ConnectionString;
        }

        return configuration.GetConnectionString("messaging")
            ?? configuration.GetConnectionString("rabbitmq");
    }

    public async Task<IConnection> GetConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (_connection is { IsOpen: true })
        {
            return _connection;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_connection is { IsOpen: true })
            {
                return _connection;
            }

            var connectionString = ResolveConnectionString();
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "No se encontró cadena de conexión de RabbitMQ (configura ConnectionStrings:messaging o RabbitMq:ConnectionString).");
            }

            var factory = new ConnectionFactory
            {
                Uri = new Uri(connectionString),
            };

            _connection = await factory.CreateConnectionAsync(cancellationToken);
            return _connection;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        _lock.Dispose();
    }
}

public sealed class RabbitMqEventPublisher(
    RabbitMqConnectionProvider connectionProvider,
    ILogger<RabbitMqEventPublisher> logger) : IIntegrationEventPublisher
{
    private static readonly ActivitySource ActivitySource = new("AgenticHousehold");

    public async Task PublishAsync(
        Guid eventId,
        string eventType,
        string routingKey,
        string payloadJson,
        string? traceParent,
        CancellationToken cancellationToken = default)
    {
        ActivityContext parentContext = default;
        if (!string.IsNullOrWhiteSpace(traceParent))
        {
            ActivityContext.TryParse(traceParent, null, out parentContext);
        }

        using var activity = ActivitySource.StartActivity(
            $"RabbitMQ Publish {routingKey}",
            ActivityKind.Producer,
            parentContext);

        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.destination.name", connectionProvider.ExchangeName);
        activity?.SetTag("messaging.rabbitmq.destination.routing_key", routingKey);
        activity?.SetTag("messaging.message.id", eventId.ToString());

        var connection = await connectionProvider.GetConnectionAsync(cancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);

        await channel.ExchangeDeclareAsync(
            exchange: connectionProvider.ExchangeName,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        var effectiveTraceParent = activity?.Id ?? traceParent;
        var properties = new BasicProperties
        {
            MessageId = eventId.ToString(),
            Type = eventType,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            Headers = new Dictionary<string, object?>(),
        };

        if (!string.IsNullOrWhiteSpace(effectiveTraceParent))
        {
            properties.Headers["traceparent"] = Encoding.UTF8.GetBytes(effectiveTraceParent);
        }

        var body = Encoding.UTF8.GetBytes(payloadJson);
        await channel.BasicPublishAsync(
            exchange: connectionProvider.ExchangeName,
            routingKey: routingKey,
            mandatory: false,
            basicProperties: properties,
            body: body,
            cancellationToken: cancellationToken);

        LogPublished(logger, eventType, eventId, routingKey, null);
    }

    private static readonly Action<ILogger, string, Guid, string, Exception?> LogPublished =
        LoggerMessage.Define<string, Guid, string>(
            LogLevel.Information,
            new EventId(2001, nameof(RabbitMqEventPublisher)),
            "Published integration event {EventType} ({EventId}) to routing key {RoutingKey}");
}
