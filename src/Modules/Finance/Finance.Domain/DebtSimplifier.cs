namespace Finance.Domain;

public sealed record DebtTransfer(string FromAccount, string ToAccount, long AmountCents);

public sealed record BalanceSnapshot(
    long SharedPoolBalanceCents,
    IReadOnlyDictionary<Guid, long> PoolContributionsByMemberCents,
    IReadOnlyDictionary<Guid, long> MemberNetBalancesCents,
    IReadOnlyList<DebtTransfer> SuggestedTransfers);

public static class DebtSimplifier
{
    public static IReadOnlyList<DebtTransfer> Simplify(IReadOnlyDictionary<Guid, long> netBalancesCents)
    {
        ArgumentNullException.ThrowIfNull(netBalancesCents);

        var debtors = netBalancesCents
            .Where(kv => kv.Value < 0)
            .Select(kv => (MemberId: kv.Key, Remaining: -kv.Value))
            .OrderByDescending(x => x.Remaining)
            .ThenBy(x => x.MemberId)
            .ToList();

        var creditors = netBalancesCents
            .Where(kv => kv.Value > 0)
            .Select(kv => (MemberId: kv.Key, Remaining: kv.Value))
            .OrderByDescending(x => x.Remaining)
            .ThenBy(x => x.MemberId)
            .ToList();

        var transfers = new List<DebtTransfer>();
        var dIdx = 0;
        var cIdx = 0;

        while (dIdx < debtors.Count && cIdx < creditors.Count)
        {
            var debtor = debtors[dIdx];
            var creditor = creditors[cIdx];
            var amount = Math.Min(debtor.Remaining, creditor.Remaining);

            if (amount > 0)
            {
                transfers.Add(new DebtTransfer(
                    FinanceAccounts.ForMember(debtor.MemberId),
                    FinanceAccounts.ForMember(creditor.MemberId),
                    amount));
            }

            debtor.Remaining -= amount;
            creditor.Remaining -= amount;
            debtors[dIdx] = debtor;
            creditors[cIdx] = creditor;

            if (debtor.Remaining == 0)
            {
                dIdx++;
            }

            if (creditor.Remaining == 0)
            {
                cIdx++;
            }
        }

        return transfers;
    }

    public static BalanceSnapshot ComputeWorkspaceBalances(
        IEnumerable<Expense> expenses,
        IEnumerable<Settlement> settlements)
    {
        long sharedPoolBalance = 0;
        var poolContributions = new Dictionary<Guid, long>();
        var personalBalances = new Dictionary<Guid, long>();
        var poolPersonalDebt = new Dictionary<Guid, long>();

        var timeline = new List<(DateTimeOffset Timestamp, int Order, Expense? Expense, Settlement? Settlement)>();
        foreach (var e in expenses.Where(e => e.Status == LedgerEntryStatus.Active))
        {
            timeline.Add((e.OccurredAtUtc, 1, e, null));
        }

        foreach (var s in settlements.Where(s => s.Status == LedgerEntryStatus.Active))
        {
            // Order: prior contributions (0) before same-timestamp expenses (1) before same-timestamp repayments (2)
            var order = s.Kind == SettlementKind.PoolContribution ? 0 : 2;
            timeline.Add((s.SettledAtUtc, order, null, s));
        }

        foreach (var item in timeline.OrderBy(t => t.Timestamp).ThenBy(t => t.Order))
        {
            if (item.Expense is { } expense)
            {
                var poolPaidCents = expense.Payers
                    .Where(p => FinanceAccounts.IsSharedPool(p.Account))
                    .Sum(p => p.AmountCents);

                sharedPoolBalance -= poolPaidCents;

                // Track per-member net contribution within this single expense:
                // expenseNet[m] = paidBy(m) - allocatedTo(m).
                var expenseNet = new Dictionary<Guid, long>();

                foreach (var payer in expense.Payers)
                {
                    if (FinanceAccounts.TryParseMemberId(payer.Account, out var payerMemberId))
                    {
                        AddBalance(expenseNet, payerMemberId, payer.AmountCents);
                    }
                }

                var totalAllocatedToMembers = 0L;
                foreach (var line in expense.Lines)
                {
                    if (line.SplitMode == LineSplitMode.SharedPool)
                    {
                        continue;
                    }

                    foreach (var alloc in line.Allocations)
                    {
                        totalAllocatedToMembers += alloc.AmountCents;
                        AddBalance(expenseNet, alloc.MemberId, -alloc.AmountCents);
                    }
                }

                // Mathematical identity: sum(expenseNet) == memberPaidCents - totalAllocatedToMembers.
                // Any non-zero sum represents net funding between members and SHARED_POOL.
                var memberPaidCents = expense.TotalCents - poolPaidCents;
                var poolOffset = memberPaidCents - totalAllocatedToMembers;

                if (poolOffset > 0)
                {
                    // Members fronted money for SHARED_POOL lines: SHARED_POOL owes positive-net members.
                    var remaining = poolOffset;
                    foreach (var memberId in expenseNet.Keys.OrderBy(id => id).ToList())
                    {
                        if (remaining <= 0)
                        {
                            break;
                        }

                        var net = expenseNet[memberId];
                        if (net <= 0)
                        {
                            continue;
                        }

                        var shift = Math.Min(remaining, net);
                        expenseNet[memberId] = net - shift;
                        AddBalance(poolPersonalDebt, memberId, -shift);
                        remaining -= shift;
                    }
                }
                else if (poolOffset < 0)
                {
                    // SHARED_POOL funded member-allocated lines: negative-net members owe SHARED_POOL.
                    var remaining = -poolOffset;
                    foreach (var memberId in expenseNet.Keys.OrderBy(id => id).ToList())
                    {
                        if (remaining <= 0)
                        {
                            break;
                        }

                        var net = expenseNet[memberId];
                        if (net >= 0)
                        {
                            continue;
                        }

                        var shift = Math.Min(remaining, -net);
                        expenseNet[memberId] = net + shift;
                        AddBalance(poolPersonalDebt, memberId, shift);
                        remaining -= shift;
                    }
                }

                // After shifting poolOffset, sum(expenseNet) is guaranteed == 0 (strict zero-sum invariant).
                foreach (var kv in expenseNet)
                {
                    if (kv.Value != 0)
                    {
                        AddBalance(personalBalances, kv.Key, kv.Value);
                    }
                }
            }
            else if (item.Settlement is { } settlement)
            {
                var fromIsPool = FinanceAccounts.IsSharedPool(settlement.FromAccount);
                var toIsPool = FinanceAccounts.IsSharedPool(settlement.ToAccount);

                if (!fromIsPool && !toIsPool &&
                    FinanceAccounts.TryParseMemberId(settlement.FromAccount, out var fromId) &&
                    FinanceAccounts.TryParseMemberId(settlement.ToAccount, out var toId))
                {
                    AddBalance(personalBalances, fromId, settlement.AmountCents);
                    AddBalance(personalBalances, toId, -settlement.AmountCents);
                }
                else if (!fromIsPool && toIsPool &&
                         FinanceAccounts.TryParseMemberId(settlement.FromAccount, out var contributorId))
                {
                    sharedPoolBalance += settlement.AmountCents;
                    if (poolPersonalDebt.TryGetValue(contributorId, out var owed) && owed > 0)
                    {
                        var repaid = Math.Min(owed, settlement.AmountCents);
                        poolPersonalDebt[contributorId] = owed - repaid;
                        var contribution = settlement.AmountCents - repaid;
                        if (contribution > 0)
                        {
                            AddBalance(poolContributions, contributorId, contribution);
                        }
                    }
                    else
                    {
                        AddBalance(poolContributions, contributorId, settlement.AmountCents);
                    }
                }
                else if (fromIsPool && !toIsPool &&
                         FinanceAccounts.TryParseMemberId(settlement.ToAccount, out var recipientId))
                {
                    sharedPoolBalance -= settlement.AmountCents;
                    if (poolPersonalDebt.TryGetValue(recipientId, out var credit) && credit < 0)
                    {
                        poolPersonalDebt[recipientId] = credit + Math.Min(-credit, settlement.AmountCents);
                    }
                }
            }
        }

        var transfers = new List<DebtTransfer>(Simplify(personalBalances));

        foreach (var kv in poolPersonalDebt.OrderBy(x => x.Key))
        {
            if (kv.Value > 0)
            {
                transfers.Add(new DebtTransfer(FinanceAccounts.ForMember(kv.Key), FinanceAccounts.SharedPool, kv.Value));
            }
            else if (kv.Value < 0)
            {
                transfers.Add(new DebtTransfer(FinanceAccounts.SharedPool, FinanceAccounts.ForMember(kv.Key), -kv.Value));
            }
        }

        return new BalanceSnapshot(sharedPoolBalance, poolContributions, personalBalances, transfers);
    }

    private static void AddBalance(Dictionary<Guid, long> map, Guid memberId, long delta)
    {
        map.TryGetValue(memberId, out var current);
        map[memberId] = current + delta;
    }
}
