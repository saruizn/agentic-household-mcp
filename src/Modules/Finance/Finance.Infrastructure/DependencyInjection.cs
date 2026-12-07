using BuildingBlocks.Contracts;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Infrastructure.Messaging;
using BuildingBlocks.Infrastructure.Persistence;
using Finance.Application.Abstractions;
using Finance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Finance.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddFinanceInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        bool enableBackgroundWorkers = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDbContext<FinanceDbContext>((sp, options) =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var connectionString = cfg.GetConnectionString("financedb")
                ?? cfg.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("No se encontró la cadena de conexión 'financedb'.");

            options.UseNpgsql(connectionString, npgsql =>
            {
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.SchemaName);
                npgsql.EnableRetryOnFailure(3);
            });
        });

        services.AddHealthChecks().AddDbContextCheck<FinanceDbContext>("financedb");

        services.AddScoped<IFinanceRepository, FinanceRepository>();
        services.AddBuildingBlocksInfrastructure<FinanceDbContext>(configuration, enableOutboxProcessor: enableBackgroundWorkers);

        if (enableBackgroundWorkers)
        {
            services.AddRabbitMqEventConsumer<FinanceDbContext>(
                queueName: "finance.integration-events",
                consumerName: "finance-projection-and-intake",
                new IntegrationEventSubscription(
                    IntegrationEventRouting.ToRoutingKey<WorkspaceCreatedIntegrationEvent>(),
                    typeof(WorkspaceCreatedIntegrationEvent)),
                new IntegrationEventSubscription(
                    IntegrationEventRouting.ToRoutingKey<ModuleToggledIntegrationEvent>(),
                    typeof(ModuleToggledIntegrationEvent)),
                new IntegrationEventSubscription(
                    IntegrationEventRouting.ToRoutingKey<MemberAddedIntegrationEvent>(),
                    typeof(MemberAddedIntegrationEvent)),
                new IntegrationEventSubscription(
                    IntegrationEventRouting.ToRoutingKey<MemberUpdatedIntegrationEvent>(),
                    typeof(MemberUpdatedIntegrationEvent)),
                new IntegrationEventSubscription(
                    IntegrationEventRouting.ToRoutingKey<MemberLinkedIntegrationEvent>(),
                    typeof(MemberLinkedIntegrationEvent)),
                new IntegrationEventSubscription(
                    IntegrationEventRouting.ToRoutingKey<MemberArchivedIntegrationEvent>(),
                    typeof(MemberArchivedIntegrationEvent)),
                new IntegrationEventSubscription(
                    IntegrationEventRouting.ToRoutingKey<ShoppingTripCompletedIntegrationEvent>(),
                    typeof(ShoppingTripCompletedIntegrationEvent)));
        }

        return services;
    }
}
