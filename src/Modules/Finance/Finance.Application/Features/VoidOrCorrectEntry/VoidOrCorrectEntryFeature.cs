using System.Diagnostics;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Finance.Application.Abstractions;
using Finance.Application.Common;
using Finance.Application.Features.RecordExpense;
using Finance.Domain;
using FluentValidation;

namespace Finance.Application.Features.VoidOrCorrectEntry;

public sealed record ReplacementExpensePayload(
    string Title,
    IReadOnlyCollection<ExpensePayerInput> Payers,
    IReadOnlyCollection<ExpenseLineInput> Lines,
    string? Category = null,
    DateTimeOffset? OccurredAtUtc = null);

public sealed record ReplacementSettlementPayload(
    string FromAccount,
    string ToAccount,
    decimal Amount,
    string? Note = null,
    DateTimeOffset? SettledAtUtc = null);

public sealed record VoidOrCorrectEntryCommand(
    Guid IdempotencyKey,
    Guid WorkspaceId,
    Guid EntryId,
    string Reason,
    ReplacementExpensePayload? ReplacementExpense = null,
    ReplacementSettlementPayload? ReplacementSettlement = null)
    : ICommand<Result<VoidOrCorrectEntryResponse>>, IIdempotentCommand
{
    Guid? IIdempotentCommand.WorkspaceId => WorkspaceId;
}

public sealed record VoidOrCorrectEntryResponse(
    Guid VoidedEntryId,
    string EntryType,
    string Reason,
    Guid? ReplacementEntryId,
    decimal SharedPoolBalance,
    IReadOnlyCollection<BalanceBriefDto> UpdatedBalances);

public sealed class VoidOrCorrectEntryValidator : AbstractValidator<VoidOrCorrectEntryCommand>
{
    public VoidOrCorrectEntryValidator()
    {
        RuleFor(x => x.WorkspaceId).NotEmpty();
        RuleFor(x => x.EntryId).NotEmpty();
        RuleFor(x => x.Reason).NotEmpty().MaximumLength(400);
        RuleFor(x => x)
            .Must(x => !(x.ReplacementExpense is not null && x.ReplacementSettlement is not null))
            .WithMessage("Solo puedes indicar replacementExpense o replacementSettlement, no ambos a la vez.");

        When(x => x.ReplacementExpense is not null, () =>
        {
            RuleFor(x => x.ReplacementExpense!.Title).NotEmpty().MaximumLength(200);
            RuleFor(x => x.ReplacementExpense!.Payers).NotNull().NotEmpty();
            RuleFor(x => x.ReplacementExpense!.Lines).NotNull().NotEmpty();
            RuleForEach(x => x.ReplacementExpense!.Lines!).ChildRules(line =>
            {
                line.RuleFor(l => l.Description).NotEmpty().MaximumLength(200);
                line.RuleFor(l => l.Amount).GreaterThan(0m).LessThanOrEqualTo(1_000_000_000m);
            });
            RuleForEach(x => x.ReplacementExpense!.Payers!).ChildRules(payer =>
            {
                payer.RuleFor(p => p.Account).NotEmpty();
                payer.RuleFor(p => p.Amount).GreaterThan(0m).LessThanOrEqualTo(1_000_000_000m);
            });
        });

        When(x => x.ReplacementSettlement is not null, () =>
        {
            RuleFor(x => x.ReplacementSettlement!.FromAccount).NotEmpty();
            RuleFor(x => x.ReplacementSettlement!.ToAccount).NotEmpty();
            RuleFor(x => x.ReplacementSettlement!.Amount).GreaterThan(0m).LessThanOrEqualTo(1_000_000_000m);
        });
    }
}

public sealed class VoidOrCorrectEntryHandler(
    IFinanceRepository repository,
    ICurrentUser currentUser,
    IClock clock,
    IOutboxWriter outboxWriter)
    : IRequestHandler<VoidOrCorrectEntryCommand, Result<VoidOrCorrectEntryResponse>>
{
    public async Task<Result<VoidOrCorrectEntryResponse>> HandleAsync(
        VoidOrCorrectEntryCommand request,
        CancellationToken cancellationToken = default)
    {
        var accessResult = await FinanceAccessGuard.ValidateAccessAsync(
            repository,
            currentUser,
            request.WorkspaceId,
            cancellationToken);

        if (accessResult.IsFailure)
        {
            return accessResult.Error;
        }

        var access = accessResult.Value;
        var now = clock.UtcNow;

        var expense = await repository.GetExpenseByIdAsync(request.WorkspaceId, request.EntryId, cancellationToken);
        if (expense is not null)
        {
            if (request.ReplacementSettlement is not null)
            {
                return DomainError.Validation(
                    "Un gasto solo puede reemplazarse con replacementExpense, no con replacementSettlement.");
            }

            Expense? replacement = null;
            if (request.ReplacementExpense is not null)
            {
                var repResult = ExpenseCreationEngine.BuildValidatedExpense(
                    access.Config,
                    access.Members,
                    access.Actor.Id,
                    request.ReplacementExpense.Title,
                    request.ReplacementExpense.Category,
                    request.ReplacementExpense.OccurredAtUtc ?? expense.OccurredAtUtc,
                    request.ReplacementExpense.Payers,
                    request.ReplacementExpense.Lines,
                    expense.SourceRef,
                    replacesEntryId: expense.Id,
                    now);

                if (repResult.IsFailure)
                {
                    return repResult.Error;
                }

                replacement = repResult.Value;
            }

            var voidResult = expense.Void(request.Reason, access.Actor.Id, replacement?.Id, now);
            if (voidResult.IsFailure)
            {
                return voidResult.Error;
            }

            if (replacement is not null)
            {
                repository.AddExpense(replacement);
                outboxWriter.Enqueue(new ExpenseRecordedIntegrationEvent(
                    Guid.NewGuid(),
                    now,
                    replacement.WorkspaceId,
                    replacement.Id,
                    replacement.Title,
                    MoneyMath.FromCents(replacement.TotalCents),
                    replacement.Currency,
                    replacement.SourceRef,
                    Activity.Current?.Id));
            }

            outboxWriter.Enqueue(new EntryVoidedIntegrationEvent(
                Guid.NewGuid(),
                now,
                expense.WorkspaceId,
                expense.Id,
                "EXPENSE",
                request.Reason.Trim(),
                replacement?.Id,
                Activity.Current?.Id));

            return await BuildResponseAsync(
                request.WorkspaceId,
                expense.Id,
                "EXPENSE",
                request.Reason.Trim(),
                replacement?.Id,
                access.Members,
                addedExpense: replacement,
                addedSettlement: null,
                cancellationToken);
        }

        var settlement = await repository.GetSettlementByIdAsync(request.WorkspaceId, request.EntryId, cancellationToken);
        if (settlement is not null)
        {
            if (request.ReplacementExpense is not null)
            {
                return DomainError.Validation(
                    "Una liquidación solo puede reemplazarse con replacementSettlement, no con replacementExpense.");
            }

            Settlement? replacement = null;
            if (request.ReplacementSettlement is not null)
            {
                if (request.ReplacementSettlement.Amount <= 0m || !MoneyMath.HasValidScale(request.ReplacementSettlement.Amount))
                {
                    return DomainError.Validation("Importe de liquidación de reemplazo inválido.");
                }

                var membersById = access.Members.ToDictionary(m => m.Id);
                var fromCheck = FinanceAccessGuard.ValidateSettlementAccount(
                    request.ReplacementSettlement.FromAccount,
                    membersById,
                    access.Config.Id);
                if (fromCheck.IsFailure)
                {
                    return fromCheck.Error;
                }

                var toCheck = FinanceAccessGuard.ValidateSettlementAccount(
                    request.ReplacementSettlement.ToAccount,
                    membersById,
                    access.Config.Id);
                if (toCheck.IsFailure)
                {
                    return toCheck.Error;
                }

                var repResult = Settlement.Create(
                    access.Config.Id,
                    request.ReplacementSettlement.FromAccount,
                    request.ReplacementSettlement.ToAccount,
                    MoneyMath.ToCents(request.ReplacementSettlement.Amount),
                    access.Config.Currency,
                    request.ReplacementSettlement.Note,
                    request.ReplacementSettlement.SettledAtUtc ?? settlement.SettledAtUtc,
                    access.Actor.Id,
                    replacesEntryId: settlement.Id,
                    now);

                if (repResult.IsFailure)
                {
                    return repResult.Error;
                }

                replacement = repResult.Value;
            }

            var voidResult = settlement.Void(request.Reason, access.Actor.Id, replacement?.Id, now);
            if (voidResult.IsFailure)
            {
                return voidResult.Error;
            }

            if (replacement is not null)
            {
                repository.AddSettlement(replacement);
                outboxWriter.Enqueue(new SettlementRecordedIntegrationEvent(
                    Guid.NewGuid(),
                    now,
                    replacement.WorkspaceId,
                    replacement.Id,
                    replacement.FromAccount,
                    replacement.ToAccount,
                    MoneyMath.FromCents(replacement.AmountCents),
                    replacement.Currency,
                    Activity.Current?.Id));
            }

            outboxWriter.Enqueue(new EntryVoidedIntegrationEvent(
                Guid.NewGuid(),
                now,
                settlement.WorkspaceId,
                settlement.Id,
                "SETTLEMENT",
                request.Reason.Trim(),
                replacement?.Id,
                Activity.Current?.Id));

            return await BuildResponseAsync(
                request.WorkspaceId,
                settlement.Id,
                "SETTLEMENT",
                request.Reason.Trim(),
                replacement?.Id,
                access.Members,
                addedExpense: null,
                addedSettlement: replacement,
                cancellationToken);
        }

        return DomainError.NotFound(
            "ENTRY_NOT_FOUND",
            $"No se encontró ningún gasto ni liquidación con entryId '{request.EntryId}' en este espacio.",
            suggestedNextStep: $"Consulta finance://workspaces/{request.WorkspaceId}/ledger para ver los entryId existentes.");
    }

    private async Task<VoidOrCorrectEntryResponse> BuildResponseAsync(
        Guid workspaceId,
        Guid voidedEntryId,
        string entryType,
        string reason,
        Guid? replacementId,
        IReadOnlyList<WorkspaceMemberProjection> members,
        Expense? addedExpense,
        Settlement? addedSettlement,
        CancellationToken cancellationToken)
    {
        var expenses = (await repository.GetExpensesAsync(workspaceId, cancellationToken)).ToList();
        if (addedExpense is not null && expenses.All(e => e.Id != addedExpense.Id))
        {
            expenses.Add(addedExpense);
        }

        var settlements = (await repository.GetSettlementsAsync(workspaceId, cancellationToken)).ToList();
        if (addedSettlement is not null && settlements.All(s => s.Id != addedSettlement.Id))
        {
            settlements.Add(addedSettlement);
        }

        var balances = DebtSimplifier.ComputeWorkspaceBalances(expenses, settlements);
        return new VoidOrCorrectEntryResponse(
            voidedEntryId,
            entryType,
            reason,
            replacementId,
            MoneyMath.FromCents(balances.SharedPoolBalanceCents),
            members
                .Where(m => !m.IsArchived || balances.MemberNetBalancesCents.GetValueOrDefault(m.Id) != 0)
                .Select(m => new BalanceBriefDto(
                    m.Id,
                    m.Alias,
                    MoneyMath.FromCents(balances.MemberNetBalancesCents.GetValueOrDefault(m.Id))))
                .ToArray());
    }
}
