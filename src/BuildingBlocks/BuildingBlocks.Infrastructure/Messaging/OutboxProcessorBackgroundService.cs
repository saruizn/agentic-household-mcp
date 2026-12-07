using BuildingBlocks.Domain;
using BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.Infrastructure.Messaging;

public sealed class OutboxProcessorBackgroundService<TDbContext>(
    IServiceScopeFactory scopeFactory,
    RabbitMqConnectionProvider connectionProvider,
    IOptions<RabbitMqOptions> options,
    IClock clock,
    ILogger<OutboxProcessorBackgroundService<TDbContext>> logger) : BackgroundService
    where TDbContext : ModuleDbContextBase
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(connectionProvider.ResolveConnectionString()))
        {
            LogMessagingNotConfigured(logger, typeof(TDbContext).Name, null);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessBatchAsync(stoppingToken);
                if (processed == 0)
                {
                    await Task.Delay(options.Value.OutboxPollInterval, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogOutboxLoopError(logger, typeof(TDbContext).Name, ex);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    public async Task<int> ProcessBatchAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IIntegrationEventPublisher>();

        var pending = await dbContext.OutboxMessages
            .Where(x => x.ProcessedAtUtc == null)
            .OrderBy(x => x.OccurredAtUtc)
            .Take(options.Value.OutboxBatchSize)
            .ToListAsync(cancellationToken);

        if (pending.Count == 0)
        {
            return 0;
        }

        var succeeded = 0;
        foreach (var message in pending)
        {
            try
            {
                await publisher.PublishAsync(
                    message.Id,
                    message.EventType,
                    message.RoutingKey,
                    message.PayloadJson,
                    message.TraceParent,
                    cancellationToken);

                message.ProcessedAtUtc = clock.UtcNow;
                message.LastError = null;
                succeeded++;
            }
            catch (Exception ex)
            {
                message.RetryCount++;
                message.LastError = ex.Message.Length > 1900 ? ex.Message[..1900] : ex.Message;
                LogPublishFailed(logger, message.Id, message.EventType, message.RetryCount, ex);
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return succeeded;
    }

    private static readonly Action<ILogger, string, Exception?> LogMessagingNotConfigured =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(2101, nameof(OutboxProcessorBackgroundService<>)),
            "Outbox processor for {DbContext} disabled: no RabbitMQ connection string configured.");

    private static readonly Action<ILogger, string, Exception?> LogOutboxLoopError =
        LoggerMessage.Define<string>(
            LogLevel.Error,
            new EventId(2102, nameof(OutboxProcessorBackgroundService<>)),
            "Error polling outbox table for {DbContext}");

    private static readonly Action<ILogger, Guid, string, int, Exception?> LogPublishFailed =
        LoggerMessage.Define<Guid, string, int>(
            LogLevel.Warning,
            new EventId(2103, nameof(OutboxProcessorBackgroundService<>)),
            "Failed to publish outbox message {MessageId} ({EventType}), retry #{RetryCount}");
}
