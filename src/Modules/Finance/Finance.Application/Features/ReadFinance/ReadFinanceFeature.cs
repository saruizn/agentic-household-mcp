using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using Finance.Application.Abstractions;
using Finance.Application.Common;
using Finance.Application.Features.ManageRecurringExpenses;
using Finance.Application.Features.RecordExpense;
using Finance.Application.Features.RecordSettlement;
using Finance.Domain;

namespace Finance.Application.Features.ReadFinance;

public sealed record GetFinanceSummaryQuery(Guid WorkspaceId) : IQuery<Result<FinanceSummaryResponse>>;

public sealed record DefaultWeightDto(Guid MemberId, string Alias, decimal Weight);

public sealed record MemberBalanceDetailDto(
    Guid MemberId,
    string Alias,
    string Status,
    decimal NetBalance,
    decimal SharedPoolContributions);

public sealed record FinanceSummaryResponse(
    Guid WorkspaceId,
    string WorkspaceName,
    string Currency,
    string DefaultSplitRule,
    IReadOnlyCollection<DefaultWeightDto> DefaultWeights,
    decimal SharedPoolBalance,
    IReadOnlyCollection<MemberBalanceDetailDto> MemberBalances,
    IReadOnlyCollection<SuggestedTransferDto> SuggestedPaymentPlan,
    IReadOnlyCollection<string> Alerts);

public sealed class GetFinanceSummaryHandler(
    IFinanceRepository repository,
    ICurrentUser currentUser)
    : IRequestHandler<GetFinanceSummaryQuery, Result<FinanceSummaryResponse>>
{
    public Task<Result<FinanceSummaryResponse>> HandleAsync(
        GetFinanceSummaryQuery request,
        CancellationToken cancellationToken = default) =>
        repository.ExecuteInReadSnapshotAsync<Result<FinanceSummaryResponse>>(async ct =>
        {
            var accessResult = await FinanceAccessGuard.ValidateAccessAsync(
                repository,
                currentUser,
                request.WorkspaceId,
                ct);

            if (accessResult.IsFailure)
            {
                return Result.Failure<FinanceSummaryResponse>(accessResult.Error);
            }

            var access = accessResult.Value;
            var membersById = access.Members.ToDictionary(m => m.Id);
            var expenses = await repository.GetExpensesAsync(request.WorkspaceId, ct);
            var settlements = await repository.GetSettlementsAsync(request.WorkspaceId, ct);
            var recurringRules = await repository.GetRecurringRulesAsync(request.WorkspaceId, ct);

            var snapshot = DebtSimplifier.ComputeWorkspaceBalances(expenses, settlements);
            var alerts = new List<string>();

            if (snapshot.SharedPoolBalanceCents < 0)
            {
                alerts.Add(
                    $"La cuenta común (SHARED_POOL) tiene saldo negativo ({MoneyMath.Format(snapshot.SharedPoolBalanceCents, access.Config.Currency)}).");
            }

            foreach (var archived in access.Members.Where(m => m.IsArchived))
            {
                var bal = snapshot.MemberNetBalancesCents.GetValueOrDefault(archived.Id);
                if (bal != 0)
                {
                    alerts.Add(
                        $"Miembro archivado '{archived.Alias}' conserva saldo pendiente ({MoneyMath.Format(bal, access.Config.Currency)}). Se puede liquidar con record_settlement.");
                }
            }

            if (access.Config.DefaultSplitRule == DefaultSplitRuleType.Weights)
            {
                var weightMap = access.Config.GetWeightsMap();
                var unweighted = access.Members
                    .Where(m => !m.IsArchived && (!weightMap.TryGetValue(m.Id, out var w) || w <= 0m))
                    .Select(m => m.Alias)
                    .ToList();

                if (unweighted.Count > 0)
                {
                    alerts.Add(
                        $"Miembros activos sin peso configurado en la regla WEIGHTS: {string.Join(", ", unweighted)}.");
                }
            }

            foreach (var paused in recurringRules.Where(r => r.Status == RecurringRuleStatus.AutoPausedMemberArchived))
            {
                var detail = string.IsNullOrWhiteSpace(paused.PauseReason)
                    ? "porque un participante fue archivado."
                    : $"({paused.PauseReason})";
                alerts.Add(
                    $"Regla recurrente '{paused.Title}' (ruleId={paused.Id}) auto-pausada {detail}");
            }

            var memberBalances = access.Members
                .Where(m => !m.IsArchived ||
                            snapshot.MemberNetBalancesCents.GetValueOrDefault(m.Id) != 0 ||
                            snapshot.PoolContributionsByMemberCents.GetValueOrDefault(m.Id) != 0)
                .OrderBy(m => m.IsArchived ? 1 : 0)
                .ThenBy(m => m.Alias, StringComparer.OrdinalIgnoreCase)
                .Select(m => new MemberBalanceDetailDto(
                    m.Id,
                    m.Alias,
                    m.Status,
                    MoneyMath.FromCents(snapshot.MemberNetBalancesCents.GetValueOrDefault(m.Id)),
                    MoneyMath.FromCents(snapshot.PoolContributionsByMemberCents.GetValueOrDefault(m.Id))))
                .ToArray();

            var defaultWeights = access.Config.DefaultWeights
                .Select(w => new DefaultWeightDto(
                    w.MemberId,
                    membersById.TryGetValue(w.MemberId, out var m) ? m.Alias : w.MemberId.ToString(),
                    w.Weight))
                .ToArray();

            var suggestedPlan = snapshot.SuggestedTransfers
                .Select(t => new SuggestedTransferDto(
                    t.FromAccount,
                    FinanceAccessGuard.ResolveAccountLabel(t.FromAccount, membersById),
                    t.ToAccount,
                    FinanceAccessGuard.ResolveAccountLabel(t.ToAccount, membersById),
                    MoneyMath.FromCents(t.AmountCents)))
                .ToArray();

            return Result.Success(new FinanceSummaryResponse(
                access.Config.Id,
                access.Config.WorkspaceName,
                access.Config.Currency,
                access.Config.DefaultSplitRule.ToString().ToUpperInvariant(),
                defaultWeights,
                MoneyMath.FromCents(snapshot.SharedPoolBalanceCents),
                memberBalances,
                suggestedPlan,
                alerts));
        }, cancellationToken);
}

public sealed record GetFinanceLedgerQuery(Guid WorkspaceId, int Limit = 50) : IQuery<Result<FinanceLedgerResponse>>;

public sealed record LedgerExpenseItemDto(
    Guid ExpenseId,
    string Title,
    string? Category,
    decimal TotalAmount,
    string Status,
    DateTimeOffset OccurredAtUtc,
    string? SourceRef,
    string? VoidReason,
    Guid? ReplacedByEntryId,
    Guid? ReplacesEntryId,
    IReadOnlyCollection<ExpensePayerDto> Payers,
    IReadOnlyCollection<ExpenseLineDto> Lines);

public sealed record LedgerSettlementItemDto(
    Guid SettlementId,
    string FromAccount,
    string FromLabel,
    string ToAccount,
    string ToLabel,
    string Kind,
    decimal Amount,
    string Status,
    string? Note,
    DateTimeOffset SettledAtUtc,
    string? VoidReason,
    Guid? ReplacedByEntryId,
    Guid? ReplacesEntryId);

public sealed record FinanceLedgerResponse(
    Guid WorkspaceId,
    string Currency,
    IReadOnlyCollection<LedgerExpenseItemDto> RecentExpenses,
    IReadOnlyCollection<LedgerSettlementItemDto> RecentSettlements,
    IReadOnlyCollection<RecurringRuleDto> RecurringRules);

public sealed class GetFinanceLedgerHandler(
    IFinanceRepository repository,
    ICurrentUser currentUser)
    : IRequestHandler<GetFinanceLedgerQuery, Result<FinanceLedgerResponse>>
{
    public Task<Result<FinanceLedgerResponse>> HandleAsync(
        GetFinanceLedgerQuery request,
        CancellationToken cancellationToken = default) =>
        repository.ExecuteInReadSnapshotAsync<Result<FinanceLedgerResponse>>(async ct =>
        {
            var accessResult = await FinanceAccessGuard.ValidateAccessAsync(
                repository,
                currentUser,
                request.WorkspaceId,
                ct);

            if (accessResult.IsFailure)
            {
                return Result.Failure<FinanceLedgerResponse>(accessResult.Error);
            }

            var access = accessResult.Value;
            var membersById = access.Members.ToDictionary(m => m.Id);
            var limit = Math.Clamp(request.Limit, 1, 200);

            var expenses = (await repository.GetExpensesAsync(request.WorkspaceId, ct))
                .OrderByDescending(e => e.OccurredAtUtc)
                .ThenByDescending(e => e.CreatedAtUtc)
                .Take(limit)
                .Select(e => new LedgerExpenseItemDto(
                    e.Id,
                    e.Title,
                    e.Category,
                    MoneyMath.FromCents(e.TotalCents),
                    e.Status.ToString().ToUpperInvariant(),
                    e.OccurredAtUtc,
                    e.SourceRef,
                    e.VoidReason,
                    e.ReplacedByEntryId,
                    e.ReplacesEntryId,
                    e.Payers.Select(p => new ExpensePayerDto(
                        p.Account,
                        FinanceAccessGuard.ResolveAccountLabel(p.Account, membersById),
                        MoneyMath.FromCents(p.AmountCents))).ToArray(),
                    e.Lines.OrderBy(l => l.LineOrder).Select(l => new ExpenseLineDto(
                        l.Description,
                        MoneyMath.FromCents(l.AmountCents),
                        l.SplitMode.ToString().ToUpperInvariant(),
                        l.Allocations.Select(a => new ExpenseAllocationDto(
                            a.MemberId,
                            membersById.TryGetValue(a.MemberId, out var m) ? m.Alias : a.MemberId.ToString(),
                            MoneyMath.FromCents(a.AmountCents))).ToArray())).ToArray()))
                .ToArray();

            var settlements = (await repository.GetSettlementsAsync(request.WorkspaceId, ct))
                .OrderByDescending(s => s.SettledAtUtc)
                .ThenByDescending(s => s.CreatedAtUtc)
                .Take(limit)
                .Select(s => new LedgerSettlementItemDto(
                    s.Id,
                    s.FromAccount,
                    FinanceAccessGuard.ResolveAccountLabel(s.FromAccount, membersById),
                    s.ToAccount,
                    FinanceAccessGuard.ResolveAccountLabel(s.ToAccount, membersById),
                    s.Kind.ToString().ToUpperInvariant(),
                    MoneyMath.FromCents(s.AmountCents),
                    s.Status.ToString().ToUpperInvariant(),
                    s.Note,
                    s.SettledAtUtc,
                    s.VoidReason,
                    s.ReplacedByEntryId,
                    s.ReplacesEntryId))
                .ToArray();

            var rules = (await repository.GetRecurringRulesAsync(request.WorkspaceId, ct))
                .Where(r => r.Status != RecurringRuleStatus.Deleted)
                .OrderBy(r => r.NextRunDate)
                .Select(r => new RecurringRuleDto(
                    r.Id,
                    r.Title,
                    r.Category,
                    r.Frequency.ToString().ToUpperInvariant(),
                    r.Interval,
                    r.NextRunDate,
                    r.LastRunDate,
                    r.Status.ToString().ToUpperInvariant(),
                    r.PauseReason))
                .ToArray();

            return Result.Success(new FinanceLedgerResponse(
                access.Config.Id,
                access.Config.Currency,
                expenses,
                settlements,
                rules));
        }, cancellationToken);
}
