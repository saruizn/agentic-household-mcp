using BuildingBlocks.Contracts;
using BuildingBlocks.Infrastructure;
using BuildingBlocks.Infrastructure.Messaging;
using BuildingBlocks.Infrastructure.Persistence;
using Core.Application.Abstractions;
using Core.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Core.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddCoreInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        bool enableBackgroundWorkers = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddDbContext<CoreDbContext>((sp, options) =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var connectionString = cfg.GetConnectionString("coredb")
                ?? cfg.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("No se encontró la cadena de conexión 'coredb'.");

            options.UseNpgsql(connectionString, npgsql =>
            {
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory", CoreDbContext.SchemaName);
                npgsql.EnableRetryOnFailure(3);
            });
        });

        services.AddHealthChecks().AddDbContextCheck<CoreDbContext>("coredb");

        services.AddScoped<IWorkspaceRepository, WorkspaceRepository>();
        services.AddSingleton<IInviteCodeGenerator, CryptoInviteCodeGenerator>();

        services.AddBuildingBlocksInfrastructure<CoreDbContext>(configuration, enableOutboxProcessor: enableBackgroundWorkers);

        if (enableBackgroundWorkers)
        {
            services.AddRabbitMqEventConsumer<CoreDbContext>(
                queueName: "core.external-activity",
                consumerName: "core-activity-tracker",
                new IntegrationEventSubscription(
                    IntegrationEventRouting.ToRoutingKey<ExpenseRecordedIntegrationEvent>(),
                    typeof(ExpenseRecordedIntegrationEvent)),
                new IntegrationEventSubscription(
                    IntegrationEventRouting.ToRoutingKey<SettlementRecordedIntegrationEvent>(),
                    typeof(SettlementRecordedIntegrationEvent)));
        }

        return services;
    }
}
