using Finance.Application.Abstractions;
using Finance.Domain;
using Microsoft.EntityFrameworkCore;

namespace Finance.Infrastructure.Persistence;

public sealed class FinanceRepository(FinanceDbContext dbContext) : IFinanceRepository
{
    public Task<FinanceWorkspaceConfig?> GetWorkspaceConfigAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        dbContext.WorkspaceConfigs
            .Include(x => x.DefaultWeights)
            .FirstOrDefaultAsync(x => x.Id == workspaceId, cancellationToken);

    public void AddWorkspaceConfig(FinanceWorkspaceConfig config) =>
        dbContext.WorkspaceConfigs.Add(config);

    public async Task<IReadOnlyList<WorkspaceMemberProjection>> GetMembersAsync(
        Guid workspaceId,
        CancellationToken cancellationToken = default) =>
        await dbContext.MemberProjections
            .Where(x => x.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

    public Task<WorkspaceMemberProjection?> GetMemberByIdAsync(
        Guid workspaceId,
        Guid memberId,
        CancellationToken cancellationToken = default) =>
        dbContext.MemberProjections
            .FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.Id == memberId, cancellationToken);

    public Task<WorkspaceMemberProjection?> GetMemberByUserIdAsync(
        Guid workspaceId,
        string userId,
        CancellationToken cancellationToken = default) =>
        dbContext.MemberProjections
            .FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.UserId == userId, cancellationToken);

    public void AddMemberProjection(WorkspaceMemberProjection member) =>
        dbContext.MemberProjections.Add(member);

    public void RemoveMemberProjection(WorkspaceMemberProjection member) =>
        dbContext.MemberProjections.Remove(member);

    public async Task<bool> HasLedgerEntriesAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await dbContext.Expenses.AsNoTracking().AnyAsync(x => x.WorkspaceId == workspaceId, cancellationToken) ||
        await dbContext.Settlements.AsNoTracking().AnyAsync(x => x.WorkspaceId == workspaceId, cancellationToken);

    public async Task<IReadOnlyList<Expense>> GetExpensesAsync(
        Guid workspaceId,
        CancellationToken cancellationToken = default) =>
        await QueryExpenses()
            .Where(x => x.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

    public Task<Expense?> GetExpenseByIdAsync(
        Guid workspaceId,
        Guid expenseId,
        CancellationToken cancellationToken = default) =>
        QueryExpenses()
            .FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.Id == expenseId, cancellationToken);

    public Task<bool> ExistsExpenseBySourceRefAsync(
        Guid workspaceId,
        string sourceRef,
        CancellationToken cancellationToken = default) =>
        dbContext.Expenses
            .AsNoTracking()
            .AnyAsync(x => x.WorkspaceId == workspaceId && x.SourceRef == sourceRef, cancellationToken);

    public void AddExpense(Expense expense) => dbContext.Expenses.Add(expense);

    public async Task<IReadOnlyList<Settlement>> GetSettlementsAsync(
        Guid workspaceId,
        CancellationToken cancellationToken = default) =>
        await dbContext.Settlements
            .Where(x => x.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

    public Task<Settlement?> GetSettlementByIdAsync(
        Guid workspaceId,
        Guid settlementId,
        CancellationToken cancellationToken = default) =>
        dbContext.Settlements
            .FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.Id == settlementId, cancellationToken);

    public void AddSettlement(Settlement settlement) => dbContext.Settlements.Add(settlement);

    public async Task<IReadOnlyList<RecurringExpenseRule>> GetRecurringRulesAsync(
        Guid workspaceId,
        CancellationToken cancellationToken = default) =>
        await dbContext.RecurringRules
            .Where(x => x.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

    public Task<RecurringExpenseRule?> GetRecurringRuleByIdAsync(
        Guid workspaceId,
        Guid ruleId,
        CancellationToken cancellationToken = default) =>
        dbContext.RecurringRules
            .FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.Id == ruleId, cancellationToken);

    public async Task<IReadOnlyList<RecurringExpenseRule>> GetDueRecurringRulesAsync(
        DateOnly today,
        Guid? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        var query = dbContext.RecurringRules
            .Where(x => x.Status == RecurringRuleStatus.Active && x.NextRunDate <= today);

        if (workspaceId.HasValue)
        {
            query = query.Where(x => x.WorkspaceId == workspaceId.Value);
        }

        return await query.OrderBy(x => x.NextRunDate).ToListAsync(cancellationToken);
    }

    public void AddRecurringRule(RecurringExpenseRule rule) => dbContext.RecurringRules.Add(rule);

    public async Task<TResult> ExecuteInReadSnapshotAsync<TResult>(
        Func<CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (dbContext.Database.CurrentTransaction is not null || !dbContext.Database.IsNpgsql())
        {
            return await action(cancellationToken);
        }

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.RepeatableRead,
                cancellationToken);
            try
            {
                var result = await action(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        });
    }

    private IQueryable<Expense> QueryExpenses() =>
        dbContext.Expenses
            .Include(x => x.Payers)
            .Include(x => x.Lines)
                .ThenInclude(l => l.Allocations)
            .AsSplitQuery();
}
