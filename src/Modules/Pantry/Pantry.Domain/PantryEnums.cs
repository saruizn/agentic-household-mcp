using System.Globalization;

namespace Pantry.Domain;

public enum StockLevel
{
    High = 0,
    Low = 1,
    Out = 2,
    Unclear = 3,
}

public enum ShoppingTripStatus
{
    InProgress = 0,
    Completed = 1,
    Cancelled = 2,
}

public static class PantryAccounts
{
    public const string SharedPool = "SHARED_POOL";

    public static bool IsSharedPool(string? account) =>
        string.Equals(account?.Trim(), SharedPool, StringComparison.OrdinalIgnoreCase);

    public static bool TryParseMemberId(string? account, out Guid memberId) =>
        Guid.TryParse(account?.Trim(), out memberId) && memberId != Guid.Empty;
}

public static class PantryParsers
{
    public static bool TryParseStockLevel(string? value, out StockLevel stockLevel)
    {
        stockLevel = StockLevel.Unclear;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim().ToUpperInvariant();
        switch (normalized)
        {
            case "HIGH":
                stockLevel = StockLevel.High;
                return true;
            case "LOW":
                stockLevel = StockLevel.Low;
                return true;
            case "OUT":
                stockLevel = StockLevel.Out;
                return true;
            case "UNCLEAR":
                stockLevel = StockLevel.Unclear;
                return true;
            default:
                return false;
        }
    }

    public static string ToWireValue(this StockLevel level) => level switch
    {
        StockLevel.High => "HIGH",
        StockLevel.Low => "LOW",
        StockLevel.Out => "OUT",
        _ => "UNCLEAR",
    };

    public static string ToWireValue(this ShoppingTripStatus status) => status switch
    {
        ShoppingTripStatus.InProgress => "IN_PROGRESS",
        ShoppingTripStatus.Completed => "COMPLETED",
        _ => "CANCELLED",
    };

    public static bool TryParseOptionalDate(string? value, out DateOnly? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            parsed = date;
            return true;
        }

        return false;
    }

    public static long ToCents(decimal amount) =>
        (long)Math.Round(amount * 100m, 0, MidpointRounding.AwayFromZero);

    public static decimal FromCents(long cents) => cents / 100m;
}

public static class PantryErrors
{
    public const string ModuleDisabled = "MODULE_DISABLED";
    public const string WorkspaceNotFound = "WORKSPACE_NOT_FOUND";
    public const string ForbiddenNotMember = "FORBIDDEN_NOT_MEMBER";
    public const string InvalidStockLevel = "INVALID_STOCK_LEVEL";
    public const string InvalidExpirationDate = "INVALID_EXPIRATION_DATE";
    public const string InvalidAction = "INVALID_ACTION";
    public const string ItemNotFound = "ITEM_NOT_FOUND";
    public const string TripNotFound = "TRIP_NOT_FOUND";
    public const string TripNotInProgress = "TRIP_NOT_IN_PROGRESS";
    public const string PayerAccountRequired = "PAYER_ACCOUNT_REQUIRED";
    public const string InvalidPayerAccount = "INVALID_PAYER_ACCOUNT";
    public const string TripAmountRequired = "TRIP_AMOUNT_REQUIRED";
    public const string InvalidAmount = "INVALID_AMOUNT";
}
