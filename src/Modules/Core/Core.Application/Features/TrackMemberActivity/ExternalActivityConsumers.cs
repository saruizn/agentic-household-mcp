using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using Core.Application.Abstractions;

namespace Core.Application.Features.TrackMemberActivity;

public sealed class ExpenseActivityConsumer(IWorkspaceRepository repository)
    : IIntegrationEventConsumer<ExpenseRecordedIntegrationEvent>
{
    public Task HandleAsync(
        ExpenseRecordedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default) =>
        repository.MarkWorkspaceActivityAsync(
            integrationEvent.WorkspaceId,
            ModuleNames.Finance,
            integrationEvent.OccurredAtUtc,
            cancellationToken);
}

public sealed class SettlementActivityConsumer(IWorkspaceRepository repository)
    : IIntegrationEventConsumer<SettlementRecordedIntegrationEvent>
{
    public Task HandleAsync(
        SettlementRecordedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default) =>
        repository.MarkWorkspaceActivityAsync(
            integrationEvent.WorkspaceId,
            ModuleNames.Finance,
            integrationEvent.OccurredAtUtc,
            cancellationToken);
}
