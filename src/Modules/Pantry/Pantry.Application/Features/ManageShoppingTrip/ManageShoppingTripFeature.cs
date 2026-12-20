using System.Diagnostics;
using BuildingBlocks.Application;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using FluentValidation;
using Pantry.Application.Abstractions;
using Pantry.Application.Common;
using Pantry.Application.Features.ReadPantry;
using Pantry.Domain;

namespace Pantry.Application.Features.ManageShoppingTrip;

public sealed record ShoppingTripItemInput(
    Guid? HouseholdItemId,
    string? Name,
    decimal? LineAmount = null,
    string? ExpiresOn = null,
    string? Notes = null);

public sealed record ManageShoppingTripCommand(
    Guid IdempotencyKey,
    Guid WorkspaceId,
    string Action,
    Guid? TripId = null,
    string? Title = null,
    string? StoreName = null,
    IReadOnlyCollection<ShoppingTripItemInput>? Items = null,
    decimal? TotalAmount = null,
    string? PayerAccount = null,
    bool? RecordInFinance = null)
    : ICommand<Result<ManageShoppingTripResponse>>, IIdempotentCommand
{
    Guid? IIdempotentCommand.WorkspaceId => WorkspaceId;
}

public sealed record ManageShoppingTripResponse(
    Guid WorkspaceId,
    string Action,
    ShoppingTripDto Trip,
    bool FinanceEventPublished,
    IReadOnlyList<string> Diffs,
    IReadOnlyList<string> Warnings);

public sealed class ManageShoppingTripValidator : AbstractValidator<ManageShoppingTripCommand>
{
    public ManageShoppingTripValidator()
    {
        RuleFor(x => x.IdempotencyKey).NotEmpty();
        RuleFor(x => x.WorkspaceId).NotEmpty();
        RuleFor(x => x.Action).NotEmpty();
        RuleFor(x => x.TotalAmount)
            .GreaterThanOrEqualTo(0m)
            .When(x => x.TotalAmount.HasValue);
    }
}

public sealed class ManageShoppingTripHandler(
    IPantryRepository repository,
    ICurrentUser currentUser,
    IClock clock,
    IOutboxWriter outboxWriter) : IRequestHandler<ManageShoppingTripCommand, Result<ManageShoppingTripResponse>>
{
    public async Task<Result<ManageShoppingTripResponse>> HandleAsync(
        ManageShoppingTripCommand request,
        CancellationToken cancellationToken = default)
    {
        var access = await PantryAccessGuard.EnsureAccessAsync(repository, request.WorkspaceId, currentUser.UserId, cancellationToken);
        if (access.IsFailure)
        {
            return Result.Failure<ManageShoppingTripResponse>(access.Error);
        }

        var action = request.Action.Trim().ToUpperInvariant();
        if (action is not ("START" or "ADD_ITEMS" or "COMPLETE" or "CANCEL"))
        {
            return Result.Failure<ManageShoppingTripResponse>(new DomainError(
                PantryErrors.InvalidAction,
                $"Acción de compra no soportada: '{request.Action}'.",
                "Acciones válidas: START, ADD_ITEMS, COMPLETE, CANCEL.",
                "Usa START para abrir una compra en curso, ADD_ITEMS para añadir productos comprados, COMPLETE para cerrarla o CANCEL para cancelarla."));
        }

        var now = clock.UtcNow;
        var diffs = new List<string>();
        var warnings = new List<string>();

        ShoppingTrip trip;
        if (action == "START")
        {
            var startResult = ShoppingTrip.Start(
                request.WorkspaceId,
                access.Value.ActorMember.Id,
                request.Title,
                request.StoreName,
                now);

            if (startResult.IsFailure)
            {
                return Result.Failure<ManageShoppingTripResponse>(startResult.Error);
            }

            trip = startResult.Value;
            repository.AddTrip(trip);
            diffs.Add($"Iniciada compra '{trip.Title}' (estado=IN_PROGRESS)");
        }
        else
        {
            if (!request.TripId.HasValue || request.TripId.Value == Guid.Empty)
            {
                return Result.Failure<ManageShoppingTripResponse>(new DomainError(
                    PantryErrors.TripNotFound,
                    $"La acción '{action}' requiere indicar 'tripId'.",
                    null,
                    "Lee pantry://workspaces/{workspaceId}/shopping para obtener el 'tripId' de la compra en curso."));
            }

            var existingTrip = await repository.GetTripByIdAsync(request.WorkspaceId, request.TripId.Value, cancellationToken);
            if (existingTrip is null)
            {
                return Result.Failure<ManageShoppingTripResponse>(new DomainError(
                    PantryErrors.TripNotFound,
                    $"No se encontró la compra '{request.TripId}' en este espacio.",
                    $"tripId={request.TripId}",
                    "Lee pantry://workspaces/{workspaceId}/shopping para ver las compras activas y recientes."));
            }

            trip = existingTrip;
        }

        if (action == "CANCEL")
        {
            var cancelResult = trip.Cancel(now);
            if (cancelResult.IsFailure)
            {
                return Result.Failure<ManageShoppingTripResponse>(cancelResult.Error);
            }

            diffs.Add($"Cancelada compra '{trip.Title}' sin registrar gasto en Finanzas.");
            return Result.Success(new ManageShoppingTripResponse(
                request.WorkspaceId,
                action,
                PantryMappings.ToDto(trip),
                FinanceEventPublished: false,
                diffs,
                warnings));
        }

        if (action == "ADD_ITEMS" && (request.Items is null || request.Items.Count == 0))
        {
            return Result.Failure<ManageShoppingTripResponse>(new DomainError(
                "EMPTY_ITEMS",
                "La acción ADD_ITEMS requiere al menos un producto en 'items'.",
                null,
                "Indica 'items' con los productos comprados para sacarlos de la lista y ponerlos a HIGH en la despensa."));
        }

        if (request.Items is { Count: > 0 })
        {
            var allItems = (await repository.GetItemsAsync(request.WorkspaceId, includeArchived: true, cancellationToken)).ToList();
            foreach (var entry in request.Items)
            {
                if (!PantryParsers.TryParseOptionalDate(entry.ExpiresOn, out var expiresOn))
                {
                    return Result.Failure<ManageShoppingTripResponse>(new DomainError(
                        PantryErrors.InvalidExpirationDate,
                        $"Fecha de caducidad inválida '{entry.ExpiresOn}' para '{entry.Name}'.",
                        "Formato requerido: yyyy-MM-dd."));
                }

                if (entry.LineAmount.HasValue && entry.LineAmount.Value < 0m)
                {
                    return Result.Failure<ManageShoppingTripResponse>(new DomainError(
                        PantryErrors.InvalidAmount,
                        $"El importe de '{entry.Name}' no puede ser negativo."));
                }

                HouseholdItem? householdItem = null;
                if (entry.HouseholdItemId.HasValue && entry.HouseholdItemId.Value != Guid.Empty)
                {
                    householdItem = allItems.FirstOrDefault(i => i.Id == entry.HouseholdItemId.Value);
                }

                if (householdItem is null && !string.IsNullOrWhiteSpace(entry.Name))
                {
                    var normalized = HouseholdItem.NormalizeName(entry.Name);
                    householdItem = allItems.FirstOrDefault(i => i.NormalizedName == normalized);
                }

                if (householdItem is null)
                {
                    if (string.IsNullOrWhiteSpace(entry.Name))
                    {
                        return Result.Failure<ManageShoppingTripResponse>(new DomainError(
                            "INVALID_ITEM_NAME",
                            "Cada producto comprado debe indicar 'householdItemId' o 'name'."));
                    }

                    var created = HouseholdItem.Create(
                        request.WorkspaceId,
                        entry.Name,
                        StockLevel.High,
                        isEssential: false,
                        expiresOn: expiresOn,
                        onShoppingList: false,
                        shoppingListNote: null,
                        notes: null,
                        now);

                    if (created.IsFailure)
                    {
                        return Result.Failure<ManageShoppingTripResponse>(created.Error);
                    }

                    householdItem = created.Value;
                    repository.AddItem(householdItem);
                    allItems.Add(householdItem);
                }
                else
                {
                    householdItem.MarkPurchased(expiresOn, now);
                }

                long? lineCents = entry.LineAmount.HasValue ? PantryParsers.ToCents(entry.LineAmount.Value) : null;
                var addItemResult = trip.AddItem(householdItem.Id, householdItem.Name, lineCents, entry.Notes, now);
                if (addItemResult.IsFailure)
                {
                    return Result.Failure<ManageShoppingTripResponse>(addItemResult.Error);
                }

                diffs.Add($"Comprado '{householdItem.Name}' → despensa en HIGH y retirado de la lista de la compra");
            }
        }

        if (action is "START" or "ADD_ITEMS")
        {
            return Result.Success(new ManageShoppingTripResponse(
                request.WorkspaceId,
                action,
                PantryMappings.ToDto(trip),
                FinanceEventPublished: false,
                diffs,
                warnings));
        }

        // COMPLETE flow
        var shouldRecordInFinance = access.Value.Workspace.IsFinanceEnabled && request.RecordInFinance != false;
        long? resolvedTotalCents = request.TotalAmount.HasValue
            ? PantryParsers.ToCents(request.TotalAmount.Value)
            : (trip.SumLineAmountsCents() > 0 ? trip.SumLineAmountsCents() : null);

        string? resolvedPayerAccount = null;

        if (shouldRecordInFinance)
        {
            if (!resolvedTotalCents.HasValue || resolvedTotalCents.Value <= 0)
            {
                return Result.Failure<ManageShoppingTripResponse>(new DomainError(
                    PantryErrors.TripAmountRequired,
                    "El módulo FINANCE está activo en este espacio y falta el importe total de la compra para contabilizar el gasto.",
                    $"tripId={trip.Id}, isFinanceEnabled=true",
                    "Indica 'totalAmount' (> 0) y 'payerAccount' para registrarlo en Finanzas, o pasa recordInFinance=false si no deseas crear gasto."));
            }

            var payerResult = ResolvePayerAccount(request.PayerAccount, access.Value.ActiveMembers);
            if (payerResult.IsFailure)
            {
                return Result.Failure<ManageShoppingTripResponse>(payerResult.Error);
            }

            resolvedPayerAccount = payerResult.Value;
        }
        else if (!access.Value.Workspace.IsFinanceEnabled && (request.TotalAmount.HasValue || !string.IsNullOrWhiteSpace(request.PayerAccount)))
        {
            warnings.Add("El módulo FINANCE está desactivado en este espacio: la compra se cerró en Despensa sin generar asiento contable.");
        }

        var completeResult = trip.Complete(resolvedTotalCents, resolvedPayerAccount, now);
        if (completeResult.IsFailure)
        {
            return Result.Failure<ManageShoppingTripResponse>(completeResult.Error);
        }

        var publishedFinanceEvent = false;
        if (shouldRecordInFinance && resolvedTotalCents.HasValue && resolvedPayerAccount is not null)
        {
            var totalDecimal = PantryParsers.FromCents(resolvedTotalCents.Value);
            var isSharedPool = PantryAccounts.IsSharedPool(resolvedPayerAccount);
            var splitMode = isSharedPool ? "SHARED_POOL" : "DEFAULT";
            var participants = isSharedPool
                ? Array.Empty<Guid>()
                : access.Value.ActiveMembers.Select(m => m.Id).ToArray();

            outboxWriter.Enqueue(new ShoppingTripCompletedIntegrationEvent(
                Guid.NewGuid(),
                now,
                request.WorkspaceId,
                trip.Id,
                trip.Title,
                resolvedPayerAccount,
                totalDecimal,
                [new ShoppingTripLineSnapshot(trip.Title, totalDecimal, splitMode, participants)],
                Activity.Current?.Id));

            publishedFinanceEvent = true;
            diffs.Add($"Compra '{trip.Title}' finalizada y enviada a Finanzas ({totalDecimal:0.00}, pagador={resolvedPayerAccount}).");
        }
        else
        {
            diffs.Add($"Compra '{trip.Title}' finalizada (sin registro en Finanzas).");
        }

        return Result.Success(new ManageShoppingTripResponse(
            request.WorkspaceId,
            action,
            PantryMappings.ToDto(trip),
            publishedFinanceEvent,
            diffs,
            warnings));
    }

    private static Result<string> ResolvePayerAccount(
        string? requestedPayerAccount,
        IReadOnlyList<PantryMemberProjection> activeMembers)
    {
        if (string.IsNullOrWhiteSpace(requestedPayerAccount))
        {
            if (activeMembers.Count == 1)
            {
                return Result.Success(activeMembers[0].Id.ToString("D"));
            }

            var options = string.Join(", ", activeMembers.Select(m => $"{m.Alias} ({m.Id:D})")) + ", SHARED_POOL";
            return Result.Failure<string>(new DomainError(
                PantryErrors.PayerAccountRequired,
                "Este espacio tiene varias cuentas posibles y el módulo FINANCE está activo: indica quién pagó la compra.",
                $"Cuentas disponibles: {options}",
                "Pregunta al usuario qué cuenta o miembro pagó y reintenta con payerAccount='<memberId>' o 'SHARED_POOL' (o recordInFinance=false para no contabilizarla)."));
        }

        if (PantryAccounts.IsSharedPool(requestedPayerAccount))
        {
            return Result.Success(PantryAccounts.SharedPool);
        }

        if (PantryAccounts.TryParseMemberId(requestedPayerAccount, out var memberId) &&
            activeMembers.Any(m => m.Id == memberId))
        {
            return Result.Success(memberId.ToString("D"));
        }

        var validOptions = string.Join(", ", activeMembers.Select(m => $"{m.Alias} ({m.Id:D})")) + ", SHARED_POOL";
        return Result.Failure<string>(new DomainError(
            PantryErrors.InvalidPayerAccount,
            $"La cuenta pagadora '{requestedPayerAccount}' no corresponde a ningún miembro activo ni a SHARED_POOL.",
            $"Cuentas válidas: {validOptions}",
            "Usa el UUID de un miembro activo del espacio o 'SHARED_POOL'."));
    }
}
