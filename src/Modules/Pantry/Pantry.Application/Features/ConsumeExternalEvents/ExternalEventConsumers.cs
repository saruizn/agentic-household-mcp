using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Pantry.Application.Abstractions;
using Pantry.Domain;

namespace Pantry.Application.Features.ConsumeExternalEvents;

public sealed class WorkspaceCreatedConsumer(
    IPantryRepository repository,
    IClock clock)
    : IIntegrationEventConsumer<WorkspaceCreatedIntegrationEvent>
{
    public async Task HandleAsync(
        WorkspaceCreatedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        var isPantryEnabled = integrationEvent.EnabledModules.Any(m =>
            string.Equals(m, ModuleNames.Pantry, StringComparison.OrdinalIgnoreCase));
        var isFinanceEnabled = integrationEvent.EnabledModules.Any(m =>
            string.Equals(m, ModuleNames.Finance, StringComparison.OrdinalIgnoreCase));

        var existing = await repository.GetWorkspaceAsync(integrationEvent.WorkspaceId, cancellationToken);
        if (existing is null)
        {
            repository.AddWorkspace(PantryWorkspaceProjection.Create(
                integrationEvent.WorkspaceId,
                isPantryEnabled,
                isFinanceEnabled,
                integrationEvent.OccurredAtUtc,
                now));
        }
        else
        {
            existing.ApplyPantryModuleState(isPantryEnabled, integrationEvent.OccurredAtUtc, now);
            existing.ApplyFinanceModuleState(isFinanceEnabled, integrationEvent.OccurredAtUtc, now);
        }

        foreach (var member in integrationEvent.InitialMembers)
        {
            var existingMember = await repository.GetMemberByIdAsync(member.MemberId, cancellationToken);
            if (existingMember is null)
            {
                repository.AddMember(PantryMemberProjection.Create(
                    member.MemberId,
                    integrationEvent.WorkspaceId,
                    member.UserId,
                    member.Alias,
                    member.Role,
                    isArchived: false,
                    integrationEvent.OccurredAtUtc,
                    now));
            }
            else
            {
                existingMember.ApplySnapshot(
                    member.UserId,
                    member.Alias,
                    member.Role,
                    isArchived: null,
                    integrationEvent.OccurredAtUtc,
                    now);
            }
        }
    }
}

public sealed class ModuleToggledConsumer(
    IPantryRepository repository,
    IClock clock)
    : IIntegrationEventConsumer<ModuleToggledIntegrationEvent>
{
    public async Task HandleAsync(
        ModuleToggledIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var isPantry = string.Equals(integrationEvent.ModuleName, ModuleNames.Pantry, StringComparison.OrdinalIgnoreCase);
        var isFinance = string.Equals(integrationEvent.ModuleName, ModuleNames.Finance, StringComparison.OrdinalIgnoreCase);
        if (!isPantry && !isFinance)
        {
            return;
        }

        var now = clock.UtcNow;
        var existing = await repository.GetWorkspaceAsync(integrationEvent.WorkspaceId, cancellationToken);
        if (existing is null)
        {
            repository.AddWorkspace(PantryWorkspaceProjection.Create(
                integrationEvent.WorkspaceId,
                isPantryEnabled: isPantry && integrationEvent.IsEnabled,
                isFinanceEnabled: isFinance && integrationEvent.IsEnabled,
                pantryOccurredAtUtc: isPantry ? integrationEvent.OccurredAtUtc : DateTimeOffset.MinValue,
                now: now,
                financeOccurredAtUtc: isFinance ? integrationEvent.OccurredAtUtc : DateTimeOffset.MinValue));
            return;
        }

        if (isPantry)
        {
            existing.ApplyPantryModuleState(integrationEvent.IsEnabled, integrationEvent.OccurredAtUtc, now);
        }
        else if (isFinance)
        {
            existing.ApplyFinanceModuleState(integrationEvent.IsEnabled, integrationEvent.OccurredAtUtc, now);
        }
    }
}

public sealed class MemberAddedConsumer(
    IPantryRepository repository,
    IClock clock)
    : IIntegrationEventConsumer<MemberAddedIntegrationEvent>
{
    public async Task HandleAsync(
        MemberAddedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        var existing = await repository.GetMemberByIdAsync(integrationEvent.MemberId, cancellationToken);
        if (existing is null)
        {
            repository.AddMember(PantryMemberProjection.Create(
                integrationEvent.MemberId,
                integrationEvent.WorkspaceId,
                integrationEvent.UserId,
                integrationEvent.Alias,
                integrationEvent.Role,
                isArchived: false,
                integrationEvent.OccurredAtUtc,
                now));
            return;
        }

        existing.ApplySnapshot(
            integrationEvent.UserId,
            integrationEvent.Alias,
            integrationEvent.Role,
            isArchived: null,
            integrationEvent.OccurredAtUtc,
            now);
    }
}

public sealed class MemberUpdatedConsumer(
    IPantryRepository repository,
    IClock clock)
    : IIntegrationEventConsumer<MemberUpdatedIntegrationEvent>
{
    public async Task HandleAsync(
        MemberUpdatedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        var existing = await repository.GetMemberByIdAsync(integrationEvent.MemberId, cancellationToken);
        if (existing is null)
        {
            repository.AddMember(PantryMemberProjection.Create(
                integrationEvent.MemberId,
                integrationEvent.WorkspaceId,
                integrationEvent.UserId,
                integrationEvent.Alias,
                integrationEvent.Role,
                isArchived: false,
                integrationEvent.OccurredAtUtc,
                now));
            return;
        }

        existing.ApplySnapshot(
            integrationEvent.UserId,
            integrationEvent.Alias,
            integrationEvent.Role,
            isArchived: null,
            integrationEvent.OccurredAtUtc,
            now);
    }
}

public sealed class MemberLinkedConsumer(
    IPantryRepository repository,
    IClock clock)
    : IIntegrationEventConsumer<MemberLinkedIntegrationEvent>
{
    public async Task HandleAsync(
        MemberLinkedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        var existing = await repository.GetMemberByIdAsync(integrationEvent.MemberId, cancellationToken);
        if (existing is null)
        {
            repository.AddMember(PantryMemberProjection.Create(
                integrationEvent.MemberId,
                integrationEvent.WorkspaceId,
                integrationEvent.UserId,
                integrationEvent.Alias,
                role: "MEMBER",
                isArchived: false,
                integrationEvent.OccurredAtUtc,
                now));
            return;
        }

        existing.ApplySnapshot(
            integrationEvent.UserId,
            integrationEvent.Alias,
            role: null,
            isArchived: null,
            integrationEvent.OccurredAtUtc,
            now);
    }
}

public sealed class MemberArchivedConsumer(
    IPantryRepository repository,
    IClock clock)
    : IIntegrationEventConsumer<MemberArchivedIntegrationEvent>
{
    public async Task HandleAsync(
        MemberArchivedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        var existing = await repository.GetMemberByIdAsync(integrationEvent.MemberId, cancellationToken);
        if (existing is null)
        {
            repository.AddMember(PantryMemberProjection.Create(
                integrationEvent.MemberId,
                integrationEvent.WorkspaceId,
                userId: null,
                integrationEvent.Alias,
                role: "MEMBER",
                isArchived: true,
                integrationEvent.OccurredAtUtc,
                now));
            return;
        }

        existing.ApplySnapshot(
            userId: null,
            integrationEvent.Alias,
            role: null,
            isArchived: true,
            integrationEvent.OccurredAtUtc,
            now);
    }
}
