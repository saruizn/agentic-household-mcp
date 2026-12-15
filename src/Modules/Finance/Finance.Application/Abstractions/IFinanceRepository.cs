using Finance.Domain;

namespace Finance.Application.Abstractions;

public interface IFinanceRepository
{
    Task<FinanceWorkspaceConfig?> GetWorkspaceConfigAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    void AddWorkspaceConfig(FinanceWorkspaceConfig config);

    Task<IReadOnlyList<WorkspaceMemberProjection>> GetMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    Task<WorkspaceMemberProjection?> GetMemberByIdAsync(Guid workspaceId, Guid memberId, CancellationToken cancellationToken = default);
    Task<WorkspaceMemberProjection?> GetMemberByUserIdAsync(Guid workspaceId, string userId, CancellationToken cancellationToken = default);
    void AddMemberProjection(WorkspaceMemberProjection member);
    void RemoveMemberProjection(WorkspaceMemberProjection member);

    Task<bool> HasLedgerEntriesAsync(Guid workspaceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Expense>> GetExpensesAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    Task<Expense?> GetExpenseByIdAsync(Guid workspaceId, Guid expenseId, CancellationToken cancellationToken = default);
    Task<bool> ExistsExpenseBySourceRefAsync(Guid workspaceId, string sourceRef, CancellationToken cancellationToken = default);
    void AddExpense(Expense expense);

    Task<IReadOnlyList<Settlement>> GetSettlementsAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    Task<Settlement?> GetSettlementByIdAsync(Guid workspaceId, Guid settlementId, CancellationToken cancellationToken = default);
    void AddSettlement(Settlement settlement);

    Task<IReadOnlyList<RecurringExpenseRule>> GetRecurringRulesAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    Task<RecurringExpenseRule?> GetRecurringRuleByIdAsync(Guid workspaceId, Guid ruleId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RecurringExpenseRule>> GetDueRecurringRulesAsync(DateOnly today, Guid? workspaceId = null, CancellationToken cancellationToken = default);
    void AddRecurringRule(RecurringExpenseRule rule);

    Task<TResult> ExecuteInReadSnapshotAsync<TResult>(
        Func<CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken = default) =>
        action(cancellationToken);
}
