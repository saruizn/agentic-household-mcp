using BuildingBlocks.Domain;

namespace Pantry.Domain;

public sealed class HouseholdItem : Entity<Guid>
{
    public Guid WorkspaceId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string NormalizedName { get; private set; } = string.Empty;
    public StockLevel StockLevel { get; private set; } = StockLevel.Unclear;
    public bool IsEssential { get; private set; }
    public DateOnly? ExpiresOn { get; private set; }
    public bool OnShoppingList { get; private set; }
    public string? ShoppingListNote { get; private set; }
    public string? Notes { get; private set; }
    public bool IsArchived { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    private HouseholdItem()
    {
    }

    public static string NormalizeName(string name) => name.Trim().ToUpperInvariant();

    public static Result<HouseholdItem> Create(
        Guid workspaceId,
        string name,
        StockLevel stockLevel,
        bool isEssential,
        DateOnly? expiresOn,
        bool onShoppingList,
        string? shoppingListNote,
        string? notes,
        DateTimeOffset now)
    {
        if (workspaceId == Guid.Empty)
        {
            return Result.Failure<HouseholdItem>(new DomainError(PantryErrors.WorkspaceNotFound, "El workspaceId es obligatorio."));
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return Result.Failure<HouseholdItem>(new DomainError("INVALID_ITEM_NAME", "El nombre del producto no puede estar vacío."));
        }

        var trimmedName = name.Trim();
        if (trimmedName.Length > 120)
        {
            return Result.Failure<HouseholdItem>(new DomainError("INVALID_ITEM_NAME", "El nombre del producto no puede superar los 120 caracteres."));
        }

        return Result.Success(new HouseholdItem
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            Name = trimmedName,
            NormalizedName = NormalizeName(trimmedName),
            StockLevel = stockLevel,
            IsEssential = isEssential,
            ExpiresOn = expiresOn,
            OnShoppingList = onShoppingList,
            ShoppingListNote = onShoppingList ? NormalizeOptional(shoppingListNote, 300) : null,
            Notes = NormalizeOptional(notes, 500),
            IsArchived = false,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        });
    }

    public Result UpdateDetails(
        string? name,
        StockLevel? stockLevel,
        bool? isEssential,
        DateOnly? expiresOn,
        bool clearExpiresOn,
        bool? onShoppingList,
        string? shoppingListNote,
        bool clearShoppingListNote,
        string? notes,
        bool clearNotes,
        DateTimeOffset now)
    {
        if (name is not null)
        {
            var trimmed = name.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 120)
            {
                return Result.Failure(new DomainError("INVALID_ITEM_NAME", "El nombre del producto debe tener entre 1 y 120 caracteres."));
            }

            Name = trimmed;
            NormalizedName = NormalizeName(trimmed);
        }

        if (stockLevel.HasValue)
        {
            StockLevel = stockLevel.Value;
        }

        if (isEssential.HasValue)
        {
            IsEssential = isEssential.Value;
        }

        if (clearExpiresOn)
        {
            ExpiresOn = null;
        }
        else if (expiresOn.HasValue)
        {
            ExpiresOn = expiresOn.Value;
        }

        if (onShoppingList.HasValue)
        {
            OnShoppingList = onShoppingList.Value;
            if (!OnShoppingList)
            {
                ShoppingListNote = null;
            }
        }

        if (clearShoppingListNote)
        {
            ShoppingListNote = null;
        }
        else if (shoppingListNote is not null && OnShoppingList)
        {
            ShoppingListNote = NormalizeOptional(shoppingListNote, 300);
        }

        if (clearNotes)
        {
            Notes = null;
        }
        else if (notes is not null)
        {
            Notes = NormalizeOptional(notes, 500);
        }

        IsArchived = false;
        UpdatedAtUtc = now;
        return Result.Success();
    }

    public void AddToShoppingList(string? note, DateTimeOffset now)
    {
        IsArchived = false;
        OnShoppingList = true;
        if (note is not null)
        {
            ShoppingListNote = NormalizeOptional(note, 300);
        }

        UpdatedAtUtc = now;
    }

    public void RemoveFromShoppingList(DateTimeOffset now)
    {
        OnShoppingList = false;
        ShoppingListNote = null;
        UpdatedAtUtc = now;
    }

    public void MarkPurchased(DateOnly? expiresOn, DateTimeOffset now)
    {
        IsArchived = false;
        StockLevel = StockLevel.High;
        OnShoppingList = false;
        ShoppingListNote = null;
        if (expiresOn.HasValue)
        {
            ExpiresOn = expiresOn.Value;
        }

        UpdatedAtUtc = now;
    }

    public void Archive(DateTimeOffset now)
    {
        IsArchived = true;
        OnShoppingList = false;
        ShoppingListNote = null;
        UpdatedAtUtc = now;
    }

    private static string? NormalizeOptional(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
