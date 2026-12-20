using BuildingBlocks.Application;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using FluentValidation;
using Pantry.Application.Abstractions;
using Pantry.Application.Common;
using Pantry.Application.Features.ReadPantry;
using Pantry.Domain;

namespace Pantry.Application.Features.ManageShoppingList;

public sealed record ShoppingListItemInput(
    Guid? ItemId,
    string? Name,
    string? Note = null);

public sealed record ManageShoppingListCommand(
    Guid IdempotencyKey,
    Guid WorkspaceId,
    string Action,
    IReadOnlyCollection<ShoppingListItemInput>? Items = null)
    : ICommand<Result<ManageShoppingListResponse>>, IIdempotentCommand
{
    Guid? IIdempotentCommand.WorkspaceId => WorkspaceId;
}

public sealed record ManageShoppingListResponse(
    Guid WorkspaceId,
    string Action,
    IReadOnlyList<string> Diffs,
    IReadOnlyList<HouseholdItemDto> CurrentShoppingList);

public sealed class ManageShoppingListValidator : AbstractValidator<ManageShoppingListCommand>
{
    public ManageShoppingListValidator()
    {
        RuleFor(x => x.IdempotencyKey).NotEmpty();
        RuleFor(x => x.WorkspaceId).NotEmpty();
        RuleFor(x => x.Action).NotEmpty();
    }
}

public sealed class ManageShoppingListHandler(
    IPantryRepository repository,
    ICurrentUser currentUser,
    IClock clock) : IRequestHandler<ManageShoppingListCommand, Result<ManageShoppingListResponse>>
{
    public async Task<Result<ManageShoppingListResponse>> HandleAsync(
        ManageShoppingListCommand request,
        CancellationToken cancellationToken = default)
    {
        var access = await PantryAccessGuard.EnsureAccessAsync(repository, request.WorkspaceId, currentUser.UserId, cancellationToken);
        if (access.IsFailure)
        {
            return Result.Failure<ManageShoppingListResponse>(access.Error);
        }

        var action = request.Action.Trim().ToUpperInvariant();
        if (action is not ("ADD" or "REMOVE" or "CLEAR_LIST"))
        {
            return Result.Failure<ManageShoppingListResponse>(new DomainError(
                PantryErrors.InvalidAction,
                $"Acción no soportada para la lista de la compra: '{request.Action}'.",
                "Acciones válidas: ADD, REMOVE, CLEAR_LIST.",
                "Usa ADD para apuntar productos, REMOVE para quitarlos o CLEAR_LIST para vaciar la lista."));
        }

        var now = clock.UtcNow;
        var diffs = new List<string>();
        var allItems = (await repository.GetItemsAsync(request.WorkspaceId, includeArchived: true, cancellationToken)).ToList();

        if (action == "CLEAR_LIST")
        {
            var removed = 0;
            foreach (var item in allItems.Where(i => i.OnShoppingList))
            {
                item.RemoveFromShoppingList(now);
                removed++;
            }

            diffs.Add($"Lista de la compra vaciada ({removed} producto(s) quitados de la lista).");
            return Result.Success(new ManageShoppingListResponse(request.WorkspaceId, action, diffs, []));
        }

        if (request.Items is null || request.Items.Count == 0)
        {
            return Result.Failure<ManageShoppingListResponse>(new DomainError(
                "EMPTY_ITEMS",
                $"La acción '{action}' requiere al menos un producto en 'items'.",
                null,
                "Indica 'items' con 'name' o 'itemId' (y opcionalmente 'note' para observaciones)."));
        }

        foreach (var entry in request.Items)
        {
            HouseholdItem? existing = null;
            if (entry.ItemId.HasValue && entry.ItemId.Value != Guid.Empty)
            {
                existing = allItems.FirstOrDefault(i => i.Id == entry.ItemId.Value);
            }

            if (existing is null && !string.IsNullOrWhiteSpace(entry.Name))
            {
                var normalized = HouseholdItem.NormalizeName(entry.Name);
                existing = allItems.FirstOrDefault(i => i.NormalizedName == normalized);
            }

            if (action == "ADD")
            {
                if (existing is null)
                {
                    if (string.IsNullOrWhiteSpace(entry.Name))
                    {
                        return Result.Failure<ManageShoppingListResponse>(new DomainError(
                            "INVALID_ITEM_NAME",
                            "Debes indicar 'name' para añadir un producto nuevo a la lista de la compra."));
                    }

                    var created = HouseholdItem.Create(
                        request.WorkspaceId,
                        entry.Name,
                        StockLevel.Unclear,
                        isEssential: false,
                        expiresOn: null,
                        onShoppingList: true,
                        shoppingListNote: entry.Note,
                        notes: null,
                        now);

                    if (created.IsFailure)
                    {
                        return Result.Failure<ManageShoppingListResponse>(created.Error);
                    }

                    repository.AddItem(created.Value);
                    allItems.Add(created.Value);
                    diffs.Add($"Apuntado '{created.Value.Name}' a la lista (nuevo en despensa, stock=UNCLEAR)");
                }
                else
                {
                    existing.AddToShoppingList(entry.Note, now);
                    diffs.Add($"Apuntado '{existing.Name}' a la lista" + (string.IsNullOrWhiteSpace(existing.ShoppingListNote) ? string.Empty : $" ({existing.ShoppingListNote})"));
                }
            }
            else
            {
                if (existing is null)
                {
                    return Result.Failure<ManageShoppingListResponse>(new DomainError(
                        PantryErrors.ItemNotFound,
                        $"No se encontró el producto '{entry.Name ?? entry.ItemId?.ToString()}' para quitarlo de la lista.",
                        null,
                        "Lee pantry://workspaces/{workspaceId}/shopping para consultar la lista actual."));
                }

                existing.RemoveFromShoppingList(now);
                diffs.Add($"Quitado '{existing.Name}' de la lista de la compra");
            }
        }

        var currentList = allItems
            .Where(i => !i.IsArchived && i.OnShoppingList)
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(PantryMappings.ToDto)
            .ToList();

        return Result.Success(new ManageShoppingListResponse(request.WorkspaceId, action, diffs, currentList));
    }
}
