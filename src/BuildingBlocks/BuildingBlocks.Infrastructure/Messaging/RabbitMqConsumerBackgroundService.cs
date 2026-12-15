using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace BuildingBlocks.Infrastructure.Messaging;

public sealed record IntegrationEventSubscription(string RoutingKey, Type EventType);

public sealed class RabbitMqConsumerBackgroundService<TDbContext>(
    string queueName,
    string consumerName,
    IReadOnlyCollection<IntegrationEventSubscription> subscriptions,
    IServiceScopeFactory scopeFactory,
    RabbitMqConnectionProvider connectionProvider,
    IClock clock,
    ILogger<RabbitMqConsumerBackgroundService<TDbContext>> logger) : BackgroundService
    where TDbContext : ModuleDbContextBase
{
    private const int MaxDeliveryAttempts = 3;
    private static readonly ActivitySource ActivitySource = new("AgenticHousehold");
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<string, Type> _eventTypeMap = subscriptions
        .ToDictionary(s => s.EventType.Name, s => s.EventType, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _deliveryAttempts = new(StringComparer.Ordinal);
    private readonly string _deadLetterQueueName = $"{queueName}.dlq";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(connectionProvider.ResolveConnectionString()))
        {
            LogConsumerDisabled(logger, consumerName, null);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var connection = await connectionProvider.GetConnectionAsync(stoppingToken);
                await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                await channel.ExchangeDeclareAsync(
                    exchange: connectionProvider.ExchangeName,
                    type: ExchangeType.Topic,
                    durable: true,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: stoppingToken);

                await channel.QueueDeclareAsync(
                    queue: queueName,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: stoppingToken);

                await channel.QueueDeclareAsync(
                    queue: _deadLetterQueueName,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: stoppingToken);

                foreach (var subscription in subscriptions)
                {
                    await channel.QueueBindAsync(
                        queue: queueName,
                        exchange: connectionProvider.ExchangeName,
                        routingKey: subscription.RoutingKey,
                        arguments: null,
                        cancellationToken: stoppingToken);
                }

                await channel.BasicQosAsync(0, 10, false, stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (sender, args) =>
                {
                    var messageKey = !string.IsNullOrWhiteSpace(args.BasicProperties.MessageId)
                        ? args.BasicProperties.MessageId
                        : $"sha256:{Convert.ToHexString(SHA256.HashData(args.Body.Span))}";

                    try
                    {
                        await HandleMessageAsync(args, stoppingToken);
                        _deliveryAttempts.TryRemove(messageKey, out _);
                        await channel.BasicAckAsync(args.DeliveryTag, multiple: false, stoppingToken);
                    }
                    catch (Exception ex)
                    {
                        var attempts = _deliveryAttempts.AddOrUpdate(messageKey, 1, static (_, c) => c + 1);
                        var isPermanentPoison = ex is JsonException || attempts >= MaxDeliveryAttempts;

                        try
                        {
                            if (isPermanentPoison)
                            {
                                _deliveryAttempts.TryRemove(messageKey, out _);
                                LogMessageDeadLettered(logger, consumerName, messageKey, attempts, ex);
                                await PublishToDeadLetterQueueAsync(channel, args, ex.Message, stoppingToken);
                                await channel.BasicAckAsync(args.DeliveryTag, multiple: false, stoppingToken);
                            }
                            else
                            {
                                LogMessageProcessingError(logger, consumerName, messageKey, ex);
                                await channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: true, stoppingToken);
                            }
                        }
                        catch (Exception ackEx)
                        {
                            LogMessageProcessingError(logger, consumerName, messageKey, ackEx);
                        }
                    }
                };

                var channelClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                channel.ChannelShutdownAsync += (_, _) =>
                {
                    channelClosed.TrySetResult();
                    return Task.CompletedTask;
                };

                await channel.BasicConsumeAsync(
                    queue: queueName,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                LogConsumerStarted(logger, consumerName, queueName, null);

                await Task.WhenAny(channelClosed.Task, Task.Delay(Timeout.Infinite, stoppingToken));
                if (!stoppingToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException($"RabbitMQ channel closed unexpectedly for consumer '{consumerName}'.");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogConsumerReconnect(logger, consumerName, ex);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    private async Task HandleMessageAsync(BasicDeliverEventArgs args, CancellationToken cancellationToken)
    {
        var eventTypeName = args.BasicProperties.Type ?? string.Empty;
        if (!_eventTypeMap.TryGetValue(eventTypeName, out var eventType))
        {
            LogUnknownEventType(logger, consumerName, eventTypeName, null);
            return;
        }

        ActivityContext parentContext = default;
        if (args.BasicProperties.Headers is not null &&
            args.BasicProperties.Headers.TryGetValue("traceparent", out var traceHeaderObj))
        {
            var traceParent = traceHeaderObj switch
            {
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                string str => str,
                _ => null,
            };

            if (!string.IsNullOrWhiteSpace(traceParent))
            {
                ActivityContext.TryParse(traceParent, null, out parentContext);
            }
        }

        using var activity = ActivitySource.StartActivity(
            $"RabbitMQ Consume {eventTypeName}",
            ActivityKind.Consumer,
            parentContext);

        activity?.SetTag("messaging.system", "rabbitmq");
        activity?.SetTag("messaging.destination.name", queueName);
        activity?.SetTag("messaging.consumer.name", consumerName);

        var payloadJson = Encoding.UTF8.GetString(args.Body.Span);
        var integrationEvent = (IIntegrationEvent?)JsonSerializer.Deserialize(payloadJson, eventType, SerializerOptions);
        if (integrationEvent is null)
        {
            return;
        }

        activity?.SetTag("messaging.message.id", integrationEvent.EventId.ToString());
        activity?.SetTag("workspace.id", integrationEvent.WorkspaceId.ToString());

        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();

        var alreadyProcessed = await dbContext.InboxMessages
            .AsNoTracking()
            .AnyAsync(
                x => x.EventId == integrationEvent.EventId && x.ConsumerName == consumerName,
                cancellationToken);

        if (alreadyProcessed)
        {
            LogInboxDuplicate(logger, consumerName, integrationEvent.EventId, null);
            return;
        }

        var handlerInterface = typeof(IIntegrationEventConsumer<>).MakeGenericType(eventType);
        var handlers = scope.ServiceProvider.GetServices(handlerInterface).ToList();

        var strategy = dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            dbContext.ChangeTracker.Clear();
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

            var duplicateInsideTx = await dbContext.InboxMessages
                .AsNoTracking()
                .AnyAsync(
                    x => x.EventId == integrationEvent.EventId && x.ConsumerName == consumerName,
                    cancellationToken);

            if (duplicateInsideTx)
            {
                await transaction.RollbackAsync(cancellationToken);
                return;
            }

            var handleMethod = handlerInterface.GetMethod(nameof(IIntegrationEventConsumer<IIntegrationEvent>.HandleAsync))!;
            foreach (var handler in handlers)
            {
                var task = (Task)handleMethod.Invoke(handler, [integrationEvent, cancellationToken])!;
                await task;
            }

            dbContext.InboxMessages.Add(new InboxMessage
            {
                EventId = integrationEvent.EventId,
                EventType = eventTypeName,
                ConsumerName = consumerName,
                ProcessedAtUtc = clock.UtcNow,
            });

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });
    }

    private static readonly Action<ILogger, string, Exception?> LogConsumerDisabled =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(2201, nameof(RabbitMqConsumerBackgroundService<>)),
            "RabbitMQ consumer {ConsumerName} disabled: no RabbitMQ connection string configured.");

    private static readonly Action<ILogger, string, string, Exception?> LogConsumerStarted =
        LoggerMessage.Define<string, string>(
            LogLevel.Information,
            new EventId(2202, nameof(RabbitMqConsumerBackgroundService<>)),
            "RabbitMQ consumer {ConsumerName} listening on queue {QueueName}");

    private static readonly Action<ILogger, string, Exception?> LogConsumerReconnect =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(2203, nameof(RabbitMqConsumerBackgroundService<>)),
            "RabbitMQ consumer {ConsumerName} connection interrupted; retrying...");

    private static readonly Action<ILogger, string, string, Exception?> LogUnknownEventType =
        LoggerMessage.Define<string, string>(
            LogLevel.Debug,
            new EventId(2204, nameof(RabbitMqConsumerBackgroundService<>)),
            "Consumer {ConsumerName} ignored unmapped event type {EventType}");

    private static readonly Action<ILogger, string, Guid, Exception?> LogInboxDuplicate =
        LoggerMessage.Define<string, Guid>(
            LogLevel.Information,
            new EventId(2205, nameof(RabbitMqConsumerBackgroundService<>)),
            "Inbox duplicate skipped by {ConsumerName} for event {EventId}");

    private async Task PublishToDeadLetterQueueAsync(
        IChannel channel,
        BasicDeliverEventArgs args,
        string errorReason,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["x-original-queue"] = queueName,
            ["x-original-routing-key"] = args.RoutingKey,
            ["x-dead-letter-reason"] = errorReason.Length > 500 ? errorReason[..500] : errorReason,
            ["x-dead-lettered-at-utc"] = clock.UtcNow.ToString("O"),
        };

        var props = new BasicProperties
        {
            Persistent = true,
            MessageId = args.BasicProperties.MessageId,
            Type = args.BasicProperties.Type,
            ContentType = args.BasicProperties.ContentType ?? "application/json",
            Headers = headers,
        };

        await channel.BasicPublishAsync(
            exchange: string.Empty,
            routingKey: _deadLetterQueueName,
            mandatory: false,
            basicProperties: props,
            body: args.Body,
            cancellationToken: cancellationToken);
    }

    private static readonly Action<ILogger, string, string, Exception?> LogMessageProcessingError =
        LoggerMessage.Define<string, string>(
            LogLevel.Error,
            new EventId(2206, nameof(RabbitMqConsumerBackgroundService<>)),
            "Consumer {ConsumerName} failed processing message {MessageId}");

    private static readonly Action<ILogger, string, string, int, Exception?> LogMessageDeadLettered =
        LoggerMessage.Define<string, string, int>(
            LogLevel.Error,
            new EventId(2207, nameof(RabbitMqConsumerBackgroundService<>)),
            "Consumer {ConsumerName} dead-lettered poison message {MessageId} after {Attempts} attempt(s)");
}
