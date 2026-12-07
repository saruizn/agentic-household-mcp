using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using BuildingBlocks.Infrastructure.Messaging;
using BuildingBlocks.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddBuildingBlocksInfrastructure<TDbContext>(
        this IServiceCollection services,
        IConfiguration configuration,
        bool enableOutboxProcessor = true)
        where TDbContext : ModuleDbContextBase
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<RabbitMqOptions>(configuration.GetSection(RabbitMqOptions.SectionName));
        services.TryAddSingleton<IClock>(SystemClock.Instance);

        services.AddScoped<IUnitOfWork, EfUnitOfWork<TDbContext>>();
        services.AddScoped<IIdempotencyStore, EfIdempotencyStore<TDbContext>>();
        services.AddScoped<IOutboxWriter, EfOutboxWriter<TDbContext>>();

        services.TryAddSingleton<RabbitMqConnectionProvider>();
        services.TryAddSingleton<IIntegrationEventPublisher, RabbitMqEventPublisher>();

        if (enableOutboxProcessor)
        {
            services.AddHostedService<OutboxProcessorBackgroundService<TDbContext>>();
        }

        return services;
    }

    public static IServiceCollection AddRabbitMqEventConsumer<TDbContext>(
        this IServiceCollection services,
        string queueName,
        string consumerName,
        params IntegrationEventSubscription[] subscriptions)
        where TDbContext : ModuleDbContextBase
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(queueName);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerName);

        services.AddHostedService(sp => new RabbitMqConsumerBackgroundService<TDbContext>(
            queueName,
            consumerName,
            subscriptions,
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<RabbitMqConnectionProvider>(),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<ILogger<RabbitMqConsumerBackgroundService<TDbContext>>>()));

        return services;
    }
}
