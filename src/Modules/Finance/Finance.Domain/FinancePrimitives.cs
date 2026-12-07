using System.Globalization;

namespace Finance.Domain;

public static class FinanceAccounts
{
    public const string SharedPool = "SHARED_POOL";

    public static bool IsSharedPool(string account) =>
        string.Equals(account?.Trim(), SharedPool, StringComparison.OrdinalIgnoreCase);

    public static string ForMember(Guid memberId) => memberId.ToString("D");

    public static bool TryParseMemberId(string account, out Guid memberId)
    {
        memberId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(account) || IsSharedPool(account))
        {
            return false;
        }

        return Guid.TryParse(account.Trim(), out memberId) && memberId != Guid.Empty;
    }

    public static string Normalize(string account)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        if (IsSharedPool(account))
        {
            return SharedPool;
        }

        if (TryParseMemberId(account, out var memberId))
        {
            return ForMember(memberId);
        }

        return account.Trim();
    }
}

public static class MoneyMath
{
    public static long ToCents(decimal amount) =>
        (long)Math.Round(amount * 100m, 0, MidpointRounding.AwayFromZero);

    public static decimal FromCents(long cents) => cents / 100m;

    public static bool HasValidScale(decimal amount) =>
        decimal.Round(amount, 2, MidpointRounding.AwayFromZero) == amount;

    public static string Format(long cents, string currency) =>
        string.Create(CultureInfo.InvariantCulture, $"{FromCents(cents):0.00} {currency}");
}

public enum DefaultSplitRuleType
{
    Equal = 0,
    Weights = 1,
}

public enum LineSplitMode
{
    Default = 0,
    Equal = 1,
    Weights = 2,
    Exact = 3,
    SharedPool = 4,
}

public enum LedgerEntryStatus
{
    Active = 0,
    Voided = 1,
}

public enum RecurrenceFrequency
{
    Weekly = 0,
    Monthly = 1,
    Yearly = 2,
}

public enum RecurringRuleStatus
{
    Active = 0,
    Paused = 1,
    AutoPausedMemberArchived = 2,
    Deleted = 3,
}

public enum SettlementKind
{
    MemberToMember = 0,
    PoolContribution = 1,
    PoolReimbursement = 2,
}
