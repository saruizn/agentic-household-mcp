using System.Diagnostics;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Finance.Application.Abstractions;
using Finance.Application.Features.RecordExpense;
using Finance.Domain;

namespace Finance.Application.Features.ConsumeExternalEvents;

public sealed class WorkspaceCreatedConsumer(IFinanceRepository repository, IClock clock)
    : IIntegrationEventConsumer<WorkspaceCreatedIntegrationEvent>
{
    public async Task HandleAsync(
        WorkspaceCreatedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var financeEnabled = integrationEvent.EnabledModules
            .Any(m => string.Equals(m, ModuleNames.Finance, StringComparison.OrdinalIgnoreCase));

        var existing = await repository.GetWorkspaceConfigAsync(integrationEvent.WorkspaceId, cancellationToken);
        if (existing is null)
        {
            repository.AddWorkspaceConfig(new FinanceWorkspaceConfig(
                integrationEvent.WorkspaceId,
                integrationEvent.WorkspaceName,
                currency: "EUR",
                isModuleEnabled: financeEnabled,
                now: clock.UtcNow));
        }
        else
        {
            existing.SetModuleEnabled(financeEnabled, clock.UtcNow);
        }

        foreach (var member in integrationEvent.InitialMembers)
        {
            var existingMember = await repository.GetMemberByIdAsync(
                integrationEvent.WorkspaceId,
                member.MemberId,
                cancellationToken);

            if (existingMember is null)
            {
                repository.AddMemberProjection(new WorkspaceMemberProjection(
                    member.MemberId,
                    integrationEvent.WorkspaceId,
                    member.Alias,
                    member.Role,
                    member.Status,
                    member.UserId));
            }
            else
            {
                existingMember.Update(member.Alias, member.Role, member.Status, member.UserId);
            }
        }
    }
}

public sealed class ModuleToggledConsumer(IFinanceRepository repository, IClock clock)
    : IIntegrationEventConsumer<ModuleToggledIntegrationEvent>
{
    public async Task HandleAsync(
        ModuleToggledIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(integrationEvent.ModuleName, ModuleNames.Finance, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var config = await repository.GetWorkspaceConfigAsync(integrationEvent.WorkspaceId, cancellationToken);
        if (config is not null)
        {
            config.SetModuleEnabled(integrationEvent.IsEnabled, clock.UtcNow);
        }
    }
}

public sealed class MemberAddedConsumer(IFinanceRepository repository)
    : IIntegrationEventConsumer<MemberAddedIntegrationEvent>
{
    public async Task HandleAsync(
        MemberAddedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var existing = await repository.GetMemberByIdAsync(
            integrationEvent.WorkspaceId,
            integrationEvent.MemberId,
            cancellationToken);

        if (existing is null)
        {
            repository.AddMemberProjection(new WorkspaceMemberProjection(
                integrationEvent.MemberId,
                integrationEvent.WorkspaceId,
                integrationEvent.Alias,
                integrationEvent.Role,
                integrationEvent.Status,
                integrationEvent.UserId));
        }
        else
        {
            existing.Update(integrationEvent.Alias, integrationEvent.Role, integrationEvent.Status, integrationEvent.UserId);
        }
    }
}

public sealed class MemberUpdatedConsumer(IFinanceRepository repository)
    : IIntegrationEventConsumer<MemberUpdatedIntegrationEvent>
{
    public async Task HandleAsync(
        MemberUpdatedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var existing = await repository.GetMemberByIdAsync(
            integrationEvent.WorkspaceId,
            integrationEvent.MemberId,
            cancellationToken);

        if (existing is null)
        {
            repository.AddMemberProjection(new WorkspaceMemberProjection(
                integrationEvent.MemberId,
                integrationEvent.WorkspaceId,
                integrationEvent.Alias,
                integrationEvent.Role,
                integrationEvent.Status,
                integrationEvent.UserId));
        }
        else
        {
            existing.Update(integrationEvent.Alias, integrationEvent.Role, integrationEvent.Status, integrationEvent.UserId);
        }
    }
}

public sealed class MemberLinkedConsumer(IFinanceRepository repository)
    : IIntegrationEventConsumer<MemberLinkedIntegrationEvent>
{
    public async Task HandleAsync(
        MemberLinkedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var existing = await repository.GetMemberByIdAsync(
            integrationEvent.WorkspaceId,
            integrationEvent.MemberId,
            cancellationToken);

        if (existing is null)
        {
            repository.AddMemberProjection(new WorkspaceMemberProjection(
                integrationEvent.MemberId,
                integrationEvent.WorkspaceId,
                integrationEvent.Alias,
                "MEMBER",
                "LINKED",
                integrationEvent.UserId));
        }
        else
        {
            existing.Link(integrationEvent.UserId);
        }
    }
}

public sealed class MemberArchivedConsumer(IFinanceRepository repository, IClock clock)
    : IIntegrationEventConsumer<MemberArchivedIntegrationEvent>
{
    public async Task HandleAsync(
        MemberArchivedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var member = await repository.GetMemberByIdAsync(
            integrationEvent.WorkspaceId,
            integrationEvent.MemberId,
            cancellationToken);

        if (member is not null)
        {
            if (integrationEvent.HardDeleted)
            {
                repository.RemoveMemberProjection(member);
            }
            else
            {
                member.MarkArchived();
            }
        }

        // Auto-pause any active recurring rules referencing the archived/removed member
        var rules = await repository.GetRecurringRulesAsync(integrationEvent.WorkspaceId, cancellationToken);
        var now = clock.UtcNow;
        foreach (var rule in rules.Where(r => r.Status == RecurringRuleStatus.Active && r.ReferencesMember(integrationEvent.MemberId)))
        {
            rule.Pause(
                $"Auto-pausada porque el miembro '{integrationEvent.Alias}' pasó a ARCHIVED.",
                autoPausedByArchive: true,
                now);
        }
    }
}

public sealed class ShoppingTripCompletedConsumer(
    IFinanceRepository repository,
    IClock clock,
    IOutboxWriter outboxWriter)
    : IIntegrationEventConsumer<ShoppingTripCompletedIntegrationEvent>
{
    public async Task HandleAsync(
        ShoppingTripCompletedIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        var config = await repository.GetWorkspaceConfigAsync(integrationEvent.WorkspaceId, cancellationToken);
        if (config is null || !config.IsModuleEnabled)
        {
            return;
        }

        var sourceRef = $"shopping:{integrationEvent.ShoppingTripId:D}";
        if (await repository.ExistsExpenseBySourceRefAsync(integrationEvent.WorkspaceId, sourceRef, cancellationToken))
        {
            return;
        }

        var members = await repository.GetMembersAsync(integrationEvent.WorkspaceId, cancellationToken);
        var recorderMemberId = FinanceAccounts.TryParseMemberId(integrationEvent.PayerAccount, out var payerMemberId)
            ? payerMemberId
            : members.FirstOrDefault(m => !m.IsArchived)?.Id ?? Guid.Empty;

        var payers = new[] { new ExpensePayerInput(integrationEvent.PayerAccount, integrationEvent.TotalAmount) };
        var lines = integrationEvent.Lines
            .Select(l => new ExpenseLineInput(
                l.Description,
                l.Amount,
                l.SplitMode,
                l.ParticipantMemberIds.Select(id => new ExpenseLineParticipantInput(id)).ToArray()))
            .ToArray();

        var now = clock.UtcNow;
        var expenseResult = ExpenseCreationEngine.BuildValidatedExpense(
            config,
            members,
            recorderMemberId,
            integrationEvent.Title,
            category: "Compras",
            integrationEvent.OccurredAtUtc,
            payers,
            lines,
            sourceRef,
            replacesEntryId: null,
            now);

        if (expenseResult.IsFailure)
        {
            return;
        }

        var expense = expenseResult.Value;
        repository.AddExpense(expense);

        outboxWriter.Enqueue(new ExpenseRecordedIntegrationEvent(
            Guid.NewGuid(),
            now,
            expense.WorkspaceId,
            expense.Id,
            expense.Title,
            MoneyMath.FromCents(expense.TotalCents),
            expense.Currency,
            expense.SourceRef,
            Activity.Current?.Id));
    }
}
