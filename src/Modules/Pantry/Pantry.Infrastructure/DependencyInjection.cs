using BuildingBlocks.Contracts;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Infrastructure.Messaging;
using BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pantry.Application.Abstractions;
using Pantry.Infrastructure.Persistence;

namespace Pantry.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddPantryInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        bool enableBackgroundWorkers = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDbContext<PantryDbContext>((sp, options) =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var connectionString = cfg.GetConnectionString("pantrydb")
                ?? cfg.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("No se encontró la cadena de conexión 'pantrydb'.");

            options.UseNpgsql(connectionString, npgsql =>
            {
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", PantryDbContext.SchemaName);
                npgsql.EnableRetryOnFailure(3);
            });
        });

        services.AddHealthChecks().AddDbContextCheck<PantryDbContext>("pantrydb");

        services.AddScoped<IPantryRepository, PantryRepository>();
        services.AddBuildingBlocksInfrastructure<PantryDbContext>(configuration, enableOutboxProcessor: enableBackgroundWorkers);

        if (enableBackgroundWorkers)
        {
            services.AddRabbitMqEventConsumer<PantryDbContext>(
                queueName: "pantry.integration-events",
                consumerName: "pantry-core-projection",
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
                    typeof(MemberArchivedIntegrationEvent)));
        }

        return services;
    }
}
