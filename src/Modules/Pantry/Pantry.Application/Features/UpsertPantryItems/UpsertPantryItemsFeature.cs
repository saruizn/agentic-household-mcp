using BuildingBlocks.Application;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using FluentValidation;
using Pantry.Application.Abstractions;
using Pantry.Application.Common;
using Pantry.Application.Features.ReadPantry;
using Pantry.Domain;

namespace Pantry.Application.Features.UpsertPantryItems;

public sealed record PantryItemOperationInput(
    string? Action,
    Guid? ItemId,
    string? Name,
    string? StockLevel,
    bool? IsEssential,
    string? ExpiresOn,
    bool ClearExpiresOn = false,
    bool? OnShoppingList = null,
    string? ShoppingListNote = null,
    bool ClearShoppingListNote = false,
    string? Notes = null,
    bool ClearNotes = false);

public sealed record UpsertPantryItemsCommand(
    Guid IdempotencyKey,
    Guid WorkspaceId,
    IReadOnlyCollection<PantryItemOperationInput> Operations)
    : ICommand<Result<UpsertPantryItemsResponse>>, IIdempotentCommand
{
    Guid? IIdempotentCommand.WorkspaceId => WorkspaceId;
}

public sealed record UpsertPantryItemsResponse(
    Guid WorkspaceId,
    int CreatedCount,
    int UpdatedCount,
    int ArchivedCount,
    IReadOnlyList<string> Diffs,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<HouseholdItemDto> AffectedItems);

public sealed class UpsertPantryItemsValidator : AbstractValidator<UpsertPantryItemsCommand>
{
    public UpsertPantryItemsValidator()
    {
        RuleFor(x => x.IdempotencyKey).NotEmpty();
        RuleFor(x => x.WorkspaceId).NotEmpty();
        RuleFor(x => x.Operations).NotEmpty().WithMessage("Debes indicar al menos una operación sobre productos.");
        RuleFor(x => x.Operations.Count).LessThanOrEqualTo(100).WithMessage("Máximo 100 productos por lote.");
    }
}

public sealed class UpsertPantryItemsHandler(
    IPantryRepository repository,
    ICurrentUser currentUser,
    IClock clock) : IRequestHandler<UpsertPantryItemsCommand, Result<UpsertPantryItemsResponse>>
{
    public async Task<Result<UpsertPantryItemsResponse>> HandleAsync(
        UpsertPantryItemsCommand request,
        CancellationToken cancellationToken = default)
    {
        var access = await PantryAccessGuard.EnsureAccessAsync(repository, request.WorkspaceId, currentUser.UserId, cancellationToken);
        if (access.IsFailure)
        {
            return Result.Failure<UpsertPantryItemsResponse>(access.Error);
        }

        var now = clock.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var createdCount = 0;
        var updatedCount = 0;
        var archivedCount = 0;
        var diffs = new List<string>();
        var warnings = new List<string>();
        var affected = new List<HouseholdItem>();
        var sessionNewItems = new Dictionary<string, HouseholdItem>(StringComparer.Ordinal);

        foreach (var op in request.Operations)
        {
            var action = string.IsNullOrWhiteSpace(op.Action) ? "UPSERT" : op.Action.Trim().ToUpperInvariant();
            if (action is not ("UPSERT" or "ARCHIVE"))
            {
                return Result.Failure<UpsertPantryItemsResponse>(new DomainError(
                    PantryErrors.InvalidAction,
                    $"Acción no soportada: '{op.Action}'.",
                    "Acciones válidas: UPSERT, ARCHIVE.",
                    "Usa action='UPSERT' para crear/actualizar productos o action='ARCHIVE' para archivarlos."));
            }

            HouseholdItem? existing = null;
            if (op.ItemId.HasValue && op.ItemId.Value != Guid.Empty)
            {
                existing = await repository.GetItemByIdAsync(request.WorkspaceId, op.ItemId.Value, cancellationToken);
            }

            if (existing is null && !string.IsNullOrWhiteSpace(op.Name))
            {
                var normalized = HouseholdItem.NormalizeName(op.Name);
                if (!sessionNewItems.TryGetValue(normalized, out existing))
                {
                    existing = await repository.GetItemByNormalizedNameAsync(request.WorkspaceId, normalized, cancellationToken);
                }
            }

            if (action == "ARCHIVE")
            {
                if (existing is null)
                {
                    return Result.Failure<UpsertPantryItemsResponse>(new DomainError(
                        PantryErrors.ItemNotFound,
                        $"No se encontró el producto '{op.Name ?? op.ItemId?.ToString()}' para archivar.",
                        $"workspaceId={request.WorkspaceId}",
                        "Lee pantry://workspaces/{workspaceId}/inventory para ver los productos existentes."));
                }

                existing.Archive(now);
                archivedCount++;
                diffs.Add($"Archivado '{existing.Name}'");
                affected.Add(existing);
                continue;
            }

            StockLevel? parsedStock = null;
            if (!string.IsNullOrWhiteSpace(op.StockLevel))
            {
                if (!PantryParsers.TryParseStockLevel(op.StockLevel, out var stock))
                {
                    return Result.Failure<UpsertPantryItemsResponse>(new DomainError(
                        PantryErrors.InvalidStockLevel,
                        $"Nivel de stock inválido '{op.StockLevel}' para '{op.Name ?? existing?.Name}'.",
                        "Valores permitidos: HIGH, LOW, OUT, UNCLEAR.",
                        "Usa HIGH (queda mucho), LOW (queda poco), OUT (agotado) o UNCLEAR (sin confirmar)."));
                }

                parsedStock = stock;
            }

            if (!PantryParsers.TryParseOptionalDate(op.ExpiresOn, out var parsedExpiresOn))
            {
                return Result.Failure<UpsertPantryItemsResponse>(new DomainError(
                    PantryErrors.InvalidExpirationDate,
                    $"Fecha de caducidad inválida '{op.ExpiresOn}'.",
                    "Formato requerido: yyyy-MM-dd (ej. 2026-12-31).",
                    "Corrige expiresOn al formato ISO yyyy-MM-dd o déjalo vacío."));
            }

            if (existing is null)
            {
                if (string.IsNullOrWhiteSpace(op.Name))
                {
                    return Result.Failure<UpsertPantryItemsResponse>(new DomainError(
                        "INVALID_ITEM_NAME",
                        "Para crear un producto nuevo debes indicar su 'name'.",
                        null,
                        "Proporciona 'name' (y opcionalmente stockLevel, isEssential, expiresOn, onShoppingList)."));
                }

                var createResult = HouseholdItem.Create(
                    request.WorkspaceId,
                    op.Name,
                    parsedStock ?? StockLevel.Unclear,
                    op.IsEssential ?? false,
                    op.ClearExpiresOn ? null : parsedExpiresOn,
                    op.OnShoppingList ?? false,
                    op.ClearShoppingListNote ? null : op.ShoppingListNote,
                    op.ClearNotes ? null : op.Notes,
                    now);

                if (createResult.IsFailure)
                {
                    return Result.Failure<UpsertPantryItemsResponse>(createResult.Error);
                }

                var item = createResult.Value;
                repository.AddItem(item);
                sessionNewItems[item.NormalizedName] = item;
                createdCount++;
                diffs.Add($"Creado '{item.Name}' (stock={item.StockLevel.ToWireValue()}, esencial={item.IsEssential}, lista={item.OnShoppingList})");
                affected.Add(item);
                CollectAdvisoryWarnings(item, today, warnings);
            }
            else
            {
                var updateResult = existing.UpdateDetails(
                    op.Name,
                    parsedStock,
                    op.IsEssential,
                    parsedExpiresOn,
                    op.ClearExpiresOn,
                    op.OnShoppingList,
                    op.ShoppingListNote,
                    op.ClearShoppingListNote,
                    op.Notes,
                    op.ClearNotes,
                    now);

                if (updateResult.IsFailure)
                {
                    return Result.Failure<UpsertPantryItemsResponse>(updateResult.Error);
                }

                updatedCount++;
                diffs.Add($"Actualizado '{existing.Name}' (stock={existing.StockLevel.ToWireValue()}, esencial={existing.IsEssential}, lista={existing.OnShoppingList})");
                if (!affected.Contains(existing))
                {
                    affected.Add(existing);
                }

                CollectAdvisoryWarnings(existing, today, warnings);
            }
        }

        return Result.Success(new UpsertPantryItemsResponse(
            request.WorkspaceId,
            createdCount,
            updatedCount,
            archivedCount,
            diffs,
            warnings.Distinct(StringComparer.Ordinal).ToList(),
            affected.Select(PantryMappings.ToDto).ToList()));
    }

    private static void CollectAdvisoryWarnings(HouseholdItem item, DateOnly today, List<string> warnings)
    {
        if (item.IsEssential && item.StockLevel is StockLevel.Low or StockLevel.Out && !item.OnShoppingList)
        {
            warnings.Add($"'{item.Name}' es indispensable y está en {item.StockLevel.ToWireValue()} (puedes añadirlo a la lista de la compra si el usuario quiere).");
        }

        if (item.ExpiresOn.HasValue && item.StockLevel != StockLevel.Out)
        {
            if (item.ExpiresOn.Value < today)
            {
                warnings.Add($"'{item.Name}' figura caducado desde el {item.ExpiresOn.Value:yyyy-MM-dd}.");
            }
            else if (item.ExpiresOn.Value <= today.AddDays(7))
            {
                warnings.Add($"'{item.Name}' caduca pronto ({item.ExpiresOn.Value:yyyy-MM-dd}).");
            }
        }
    }
}
