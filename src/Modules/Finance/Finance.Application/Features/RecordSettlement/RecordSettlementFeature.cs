using System.Diagnostics;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Finance.Application.Abstractions;
using Finance.Application.Common;
using Finance.Application.Features.RecordExpense;
using Finance.Domain;
using FluentValidation;

namespace Finance.Application.Features.RecordSettlement;

public sealed record SettlementItemInput(
    string FromAccount,
    string ToAccount,
    decimal Amount,
    string? Note = null,
    DateTimeOffset? SettledAtUtc = null);

public sealed record RecordSettlementCommand(
    Guid IdempotencyKey,
    Guid WorkspaceId,
    IReadOnlyCollection<SettlementItemInput> Settlements)
    : ICommand<Result<RecordSettlementResponse>>, IIdempotentCommand
{
    Guid? IIdempotentCommand.WorkspaceId => WorkspaceId;
}

public sealed record SettlementRecordedDto(
    Guid SettlementId,
    string FromAccount,
    string FromLabel,
    string ToAccount,
    string ToLabel,
    string Kind,
    decimal Amount,
    string? Note);

public sealed record SuggestedTransferDto(
    string FromAccount,
    string FromLabel,
    string ToAccount,
    string ToLabel,
    decimal Amount);

public sealed record RecordSettlementResponse(
    Guid WorkspaceId,
    string Currency,
    IReadOnlyCollection<SettlementRecordedDto> RecordedSettlements,
    decimal SharedPoolBalance,
    IReadOnlyCollection<BalanceBriefDto> UpdatedBalances,
    IReadOnlyCollection<SuggestedTransferDto> UpdatedPaymentPlan,
    IReadOnlyCollection<string> Warnings);

public sealed class RecordSettlementValidator : AbstractValidator<RecordSettlementCommand>
{
    public RecordSettlementValidator()
    {
        RuleFor(x => x.WorkspaceId).NotEmpty();
        RuleFor(x => x.Settlements).NotEmpty().WithMessage("Debe indicarse al menos una liquidación o transferencia.");
        RuleForEach(x => x.Settlements).ChildRules(s =>
        {
            s.RuleFor(i => i.FromAccount).NotEmpty();
            s.RuleFor(i => i.ToAccount).NotEmpty();
            s.RuleFor(i => i.Amount)
                .GreaterThan(0m)
                .Must(MoneyMath.HasValidScale)
                .WithMessage("El importe debe ser positivo con máximo 2 decimales.");
        });
    }
}

public sealed class RecordSettlementHandler(
    IFinanceRepository repository,
    ICurrentUser currentUser,
    IClock clock,
    IOutboxWriter outboxWriter)
    : IRequestHandler<RecordSettlementCommand, Result<RecordSettlementResponse>>
{
    public async Task<Result<RecordSettlementResponse>> HandleAsync(
        RecordSettlementCommand request,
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
        var membersById = access.Members.ToDictionary(m => m.Id);
        var now = clock.UtcNow;

        var existingExpenses = await repository.GetExpensesAsync(request.WorkspaceId, cancellationToken);
        var existingSettlements = (await repository.GetSettlementsAsync(request.WorkspaceId, cancellationToken)).ToList();
        var beforeSnapshot = DebtSimplifier.ComputeWorkspaceBalances(existingExpenses, existingSettlements);

        var createdDtos = new List<SettlementRecordedDto>();
        var warnings = new List<string>();

        foreach (var item in request.Settlements)
        {
            var fromCheck = ValidateSettlementAccount(item.FromAccount, membersById, access.Config.Id);
            if (fromCheck.IsFailure)
            {
                return fromCheck.Error;
            }

            var toCheck = ValidateSettlementAccount(item.ToAccount, membersById, access.Config.Id);
            if (toCheck.IsFailure)
            {
                return toCheck.Error;
            }

            var amountCents = MoneyMath.ToCents(item.Amount);
            var settlementResult = Settlement.Create(
                access.Config.Id,
                item.FromAccount,
                item.ToAccount,
                amountCents,
                access.Config.Currency,
                item.Note,
                item.SettledAtUtc ?? now,
                access.Actor.Id,
                replacesEntryId: null,
                now);

            if (settlementResult.IsFailure)
            {
                return settlementResult.Error;
            }

            var settlement = settlementResult.Value;

            // Check overpayment warning for Member -> Member settlements
            if (settlement.Kind == SettlementKind.MemberToMember &&
                FinanceAccounts.TryParseMemberId(settlement.FromAccount, out var fromId))
            {
                var priorBalance = beforeSnapshot.MemberNetBalancesCents.GetValueOrDefault(fromId);
                var priorDebt = priorBalance < 0 ? -priorBalance : 0;
                if (amountCents > priorDebt)
                {
                    var fromLabel = FinanceAccessGuard.ResolveAccountLabel(settlement.FromAccount, membersById);
                    var excess = amountCents - priorDebt;
                    warnings.Add(
                        $"La liquidación de {fromLabel} supera su deuda neta previa ({MoneyMath.Format(priorDebt, access.Config.Currency)}) en {MoneyMath.Format(excess, access.Config.Currency)}; su saldo pasa a positivo.");
                }
            }

            repository.AddSettlement(settlement);
            existingSettlements.Add(settlement);

            outboxWriter.Enqueue(new SettlementRecordedIntegrationEvent(
                Guid.NewGuid(),
                now,
                settlement.WorkspaceId,
                settlement.Id,
                settlement.FromAccount,
                settlement.ToAccount,
                MoneyMath.FromCents(settlement.AmountCents),
                settlement.Currency,
                Activity.Current?.Id));

            createdDtos.Add(new SettlementRecordedDto(
                settlement.Id,
                settlement.FromAccount,
                FinanceAccessGuard.ResolveAccountLabel(settlement.FromAccount, membersById),
                settlement.ToAccount,
                FinanceAccessGuard.ResolveAccountLabel(settlement.ToAccount, membersById),
                settlement.Kind.ToString().ToUpperInvariant(),
                MoneyMath.FromCents(settlement.AmountCents),
                settlement.Note));
        }

        var afterSnapshot = DebtSimplifier.ComputeWorkspaceBalances(existingExpenses, existingSettlements);

        return new RecordSettlementResponse(
            access.Config.Id,
            access.Config.Currency,
            createdDtos,
            MoneyMath.FromCents(afterSnapshot.SharedPoolBalanceCents),
            access.Members
                .Where(m => !m.IsArchived || afterSnapshot.MemberNetBalancesCents.GetValueOrDefault(m.Id) != 0)
                .Select(m => new BalanceBriefDto(
                    m.Id,
                    m.Alias,
                    MoneyMath.FromCents(afterSnapshot.MemberNetBalancesCents.GetValueOrDefault(m.Id))))
                .ToArray(),
            afterSnapshot.SuggestedTransfers.Select(t => new SuggestedTransferDto(
                t.FromAccount,
                FinanceAccessGuard.ResolveAccountLabel(t.FromAccount, membersById),
                t.ToAccount,
                FinanceAccessGuard.ResolveAccountLabel(t.ToAccount, membersById),
                MoneyMath.FromCents(t.AmountCents))).ToArray(),
            warnings);
    }

    private static Result ValidateSettlementAccount(
        string account,
        Dictionary<Guid, WorkspaceMemberProjection> membersById,
        Guid workspaceId)
    {
        if (FinanceAccounts.IsSharedPool(account))
        {
            return Result.Success();
        }

        if (!FinanceAccounts.TryParseMemberId(account, out var memberId) || !membersById.ContainsKey(memberId))
        {
            return Result.Failure(DomainError.NotFound(
                "MEMBER_NOT_FOUND",
                $"La cuenta '{account}' no corresponde a ningún miembro del espacio ni a SHARED_POOL.",
                suggestedNextStep: $"Consulta core://workspaces/{workspaceId} para obtener los memberId válidos o usa 'SHARED_POOL'."));
        }

        // Archived members ARE explicitly allowed in settlements so pending balances can be cleared!
        return Result.Success();
    }
}
