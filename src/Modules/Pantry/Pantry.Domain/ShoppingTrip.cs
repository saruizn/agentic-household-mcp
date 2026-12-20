using BuildingBlocks.Domain;

namespace Pantry.Domain;

public sealed class ShoppingTrip : AggregateRoot<Guid>
{
    private readonly List<ShoppingTripItem> _items = [];

    public Guid WorkspaceId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string? StoreName { get; private set; }
    public ShoppingTripStatus Status { get; private set; } = ShoppingTripStatus.InProgress;
    public long? TotalCents { get; private set; }
    public string? PayerAccount { get; private set; }
    public Guid StartedByMemberId { get; private set; }
    public DateTimeOffset StartedAtUtc { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }
    public IReadOnlyCollection<ShoppingTripItem> Items => _items;

    private ShoppingTrip()
    {
    }

    public static Result<ShoppingTrip> Start(
        Guid workspaceId,
        Guid startedByMemberId,
        string? title,
        string? storeName,
        DateTimeOffset now)
    {
        if (workspaceId == Guid.Empty)
        {
            return Result.Failure<ShoppingTrip>(new DomainError(PantryErrors.WorkspaceNotFound, "El workspaceId es obligatorio."));
        }

        if (startedByMemberId == Guid.Empty)
        {
            return Result.Failure<ShoppingTrip>(new DomainError(PantryErrors.ForbiddenNotMember, "No se pudo resolver el miembro iniciador de la compra."));
        }

        var normalizedStore = string.IsNullOrWhiteSpace(storeName) ? null : storeName.Trim();
        if (normalizedStore is { Length: > 120 })
        {
            normalizedStore = normalizedStore[..120];
        }

        var resolvedTitle = !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : normalizedStore is not null
                ? $"Compra {normalizedStore}"
                : "Compra del hogar";

        if (resolvedTitle.Length > 160)
        {
            resolvedTitle = resolvedTitle[..160];
        }

        return Result.Success(new ShoppingTrip
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            Title = resolvedTitle,
            StoreName = normalizedStore,
            Status = ShoppingTripStatus.InProgress,
            StartedByMemberId = startedByMemberId,
            StartedAtUtc = now,
            UpdatedAtUtc = now,
        });
    }

    public Result<ShoppingTripItem> AddItem(
        Guid householdItemId,
        string itemName,
        long? lineAmountCents,
        string? notes,
        DateTimeOffset now)
    {
        if (Status != ShoppingTripStatus.InProgress)
        {
            return Result.Failure<ShoppingTripItem>(new DomainError(
                PantryErrors.TripNotInProgress,
                $"La compra '{Title}' no está en curso (estado actual: {Status.ToWireValue()}).",
                $"tripId={Id}, status={Status.ToWireValue()}",
                "Abre una nueva compra con action='START' o consulta pantry://workspaces/{workspaceId}/shopping."));
        }

        if (lineAmountCents.HasValue && lineAmountCents.Value < 0)
        {
            return Result.Failure<ShoppingTripItem>(new DomainError(
                PantryErrors.InvalidAmount,
                "El importe de un artículo comprado no puede ser negativo."));
        }

        var existing = _items.FirstOrDefault(i => i.HouseholdItemId == householdItemId);
        if (existing is not null)
        {
            existing.Update(itemName, lineAmountCents, notes, now);
            UpdatedAtUtc = now;
            return Result.Success(existing);
        }

        var item = ShoppingTripItem.Create(Id, householdItemId, itemName, lineAmountCents, notes, now);
        _items.Add(item);
        UpdatedAtUtc = now;
        return Result.Success(item);
    }

    public Result Complete(long? totalCents, string? payerAccount, DateTimeOffset now)
    {
        if (Status != ShoppingTripStatus.InProgress)
        {
            return Result.Failure(new DomainError(
                PantryErrors.TripNotInProgress,
                $"La compra '{Title}' ya no está en curso (estado actual: {Status.ToWireValue()}).",
                $"tripId={Id}, status={Status.ToWireValue()}",
                "Consulta pantry://workspaces/{workspaceId}/shopping para revisar el estado de las compras."));
        }

        if (totalCents.HasValue && totalCents.Value < 0)
        {
            return Result.Failure(new DomainError(
                PantryErrors.InvalidAmount,
                "El importe total de la compra no puede ser negativo."));
        }

        Status = ShoppingTripStatus.Completed;
        TotalCents = totalCents;
        PayerAccount = string.IsNullOrWhiteSpace(payerAccount) ? null : payerAccount.Trim();
        CompletedAtUtc = now;
        UpdatedAtUtc = now;
        return Result.Success();
    }

    public Result Cancel(DateTimeOffset now)
    {
        if (Status != ShoppingTripStatus.InProgress)
        {
            return Result.Failure(new DomainError(
                PantryErrors.TripNotInProgress,
                $"La compra '{Title}' ya no está en curso (estado actual: {Status.ToWireValue()}).",
                $"tripId={Id}, status={Status.ToWireValue()}",
                "Solo se pueden cancelar compras en estado IN_PROGRESS."));
        }

        Status = ShoppingTripStatus.Cancelled;
        CompletedAtUtc = now;
        UpdatedAtUtc = now;
        return Result.Success();
    }

    public long SumLineAmountsCents() =>
        _items.Where(i => i.LineAmountCents.HasValue).Sum(i => i.LineAmountCents!.Value);
}

public sealed class ShoppingTripItem : Entity<Guid>
{
    public Guid ShoppingTripId { get; private set; }
    public Guid HouseholdItemId { get; private set; }
    public string ItemNameSnapshot { get; private set; } = string.Empty;
    public long? LineAmountCents { get; private set; }
    public string? Notes { get; private set; }
    public DateTimeOffset AddedAtUtc { get; private set; }

    private ShoppingTripItem()
    {
    }

    internal static ShoppingTripItem Create(
        Guid shoppingTripId,
        Guid householdItemId,
        string itemName,
        long? lineAmountCents,
        string? notes,
        DateTimeOffset now)
    {
        var trimmedNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        if (trimmedNotes is { Length: > 300 })
        {
            trimmedNotes = trimmedNotes[..300];
        }

        return new ShoppingTripItem
        {
            Id = Guid.NewGuid(),
            ShoppingTripId = shoppingTripId,
            HouseholdItemId = householdItemId,
            ItemNameSnapshot = itemName.Trim(),
            LineAmountCents = lineAmountCents,
            Notes = trimmedNotes,
            AddedAtUtc = now,
        };
    }

    internal void Update(string itemName, long? lineAmountCents, string? notes, DateTimeOffset now)
    {
        ItemNameSnapshot = itemName.Trim();
        if (lineAmountCents.HasValue)
        {
            LineAmountCents = lineAmountCents.Value;
        }

        if (notes is not null)
        {
            var trimmed = notes.Trim();
            Notes = trimmed.Length == 0 ? null : (trimmed.Length <= 300 ? trimmed : trimmed[..300]);
        }

        AddedAtUtc = now;
    }
}
