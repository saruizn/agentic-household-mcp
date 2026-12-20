using BuildingBlocks.Application;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using Pantry.Application.Abstractions;
using Pantry.Application.Common;
using Pantry.Domain;

namespace Pantry.Application.Features.ReadPantry;

public sealed record PantryMemberDto(Guid MemberId, string Alias, string Role);

public sealed record HouseholdItemDto(
    Guid ItemId,
    string Name,
    string StockLevel,
    bool IsEssential,
    string? ExpiresOn,
    bool OnShoppingList,
    string? ShoppingListNote,
    string? Notes,
    DateTimeOffset UpdatedAtUtc);

public sealed record PantryInventorySummaryDto(
    int TotalItems,
    int HighCount,
    int LowCount,
    int OutCount,
    int UnclearCount,
    int OnShoppingListCount,
    int ExpiringSoonCount,
    int ExpiredCount,
    int LowOrOutEssentialsCount);

public sealed record PantryAlertsDto(
    IReadOnlyList<HouseholdItemDto> Expired,
    IReadOnlyList<HouseholdItemDto> ExpiringSoon,
    IReadOnlyList<HouseholdItemDto> LowOrOutEssentials);

public sealed record PantryInventoryResponse(
    Guid WorkspaceId,
    bool IsFinanceEnabled,
    IReadOnlyList<PantryMemberDto> ActiveMembers,
    PantryInventorySummaryDto Summary,
    PantryAlertsDto Alerts,
    IReadOnlyList<HouseholdItemDto> Items,
    string? OnboardingHint);

public sealed record ShoppingTripItemDto(
    Guid TripItemId,
    Guid HouseholdItemId,
    string ItemName,
    decimal? LineAmount,
    string? Notes,
    DateTimeOffset AddedAtUtc);

public sealed record ShoppingTripDto(
    Guid TripId,
    string Title,
    string? StoreName,
    string Status,
    decimal? TotalAmount,
    string? PayerAccount,
    Guid StartedByMemberId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    IReadOnlyList<ShoppingTripItemDto> Items);

public sealed record ShoppingStateResponse(
    Guid WorkspaceId,
    bool IsFinanceEnabled,
    IReadOnlyList<PantryMemberDto> ActiveMembers,
    IReadOnlyList<HouseholdItemDto> ShoppingList,
    IReadOnlyList<ShoppingTripDto> InProgressTrips,
    IReadOnlyList<ShoppingTripDto> RecentTrips);

public sealed record GetPantryInventoryQuery(Guid WorkspaceId) : IQuery<Result<PantryInventoryResponse>>;

public sealed record GetShoppingStateQuery(Guid WorkspaceId, int TripLimit = 10) : IQuery<Result<ShoppingStateResponse>>;

public sealed class GetPantryInventoryHandler(
    IPantryRepository repository,
    ICurrentUser currentUser,
    IClock clock) : IRequestHandler<GetPantryInventoryQuery, Result<PantryInventoryResponse>>
{
    private const string EmptyPantryOnboardingHint =
        "La despensa aún está vacía. Invita al usuario a darse una vuelta por casa y contarte qué productos tiene; " +
        "puede decirte si le queda mucho (HIGH), poco (LOW), nada (OUT) o no está seguro (UNCLEAR), si quiere tenerlo siempre disponible (isEssential) " +
        "y su fecha de caducidad (expiresOn, opcional). Regístralos en lote con upsert_pantry_items.";

    public Task<Result<PantryInventoryResponse>> HandleAsync(
        GetPantryInventoryQuery request,
        CancellationToken cancellationToken = default) =>
        repository.ExecuteInRepeatableReadSnapshotAsync(async ct =>
        {
            var access = await PantryAccessGuard.EnsureAccessAsync(repository, request.WorkspaceId, currentUser.UserId, ct);
            if (access.IsFailure)
            {
                return Result.Failure<PantryInventoryResponse>(access.Error);
            }

            var items = await repository.GetItemsAsync(request.WorkspaceId, includeArchived: false, ct);
            var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
            var expiringThreshold = today.AddDays(7);

            var dtos = items
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .Select(PantryMappings.ToDto)
                .ToList();

            var expired = items
                .Where(i => i.ExpiresOn.HasValue && i.ExpiresOn.Value < today && i.StockLevel != StockLevel.Out)
                .OrderBy(i => i.ExpiresOn)
                .Select(PantryMappings.ToDto)
                .ToList();

            var expiringSoon = items
                .Where(i => i.ExpiresOn.HasValue && i.ExpiresOn.Value >= today && i.ExpiresOn.Value <= expiringThreshold && i.StockLevel != StockLevel.Out)
                .OrderBy(i => i.ExpiresOn)
                .Select(PantryMappings.ToDto)
                .ToList();

            var lowOrOutEssentials = items
                .Where(i => i.IsEssential && i.StockLevel is StockLevel.Low or StockLevel.Out)
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .Select(PantryMappings.ToDto)
                .ToList();

            var summary = new PantryInventorySummaryDto(
                TotalItems: items.Count,
                HighCount: items.Count(i => i.StockLevel == StockLevel.High),
                LowCount: items.Count(i => i.StockLevel == StockLevel.Low),
                OutCount: items.Count(i => i.StockLevel == StockLevel.Out),
                UnclearCount: items.Count(i => i.StockLevel == StockLevel.Unclear),
                OnShoppingListCount: items.Count(i => i.OnShoppingList),
                ExpiringSoonCount: expiringSoon.Count,
                ExpiredCount: expired.Count,
                LowOrOutEssentialsCount: lowOrOutEssentials.Count);

            var members = access.Value.ActiveMembers
                .Select(m => new PantryMemberDto(m.Id, m.Alias, m.Role))
                .ToList();

            return Result.Success(new PantryInventoryResponse(
                request.WorkspaceId,
                access.Value.Workspace.IsFinanceEnabled,
                members,
                summary,
                new PantryAlertsDto(expired, expiringSoon, lowOrOutEssentials),
                dtos,
                OnboardingHint: items.Count == 0 ? EmptyPantryOnboardingHint : null));
        }, cancellationToken);
}

public sealed class GetShoppingStateHandler(
    IPantryRepository repository,
    ICurrentUser currentUser) : IRequestHandler<GetShoppingStateQuery, Result<ShoppingStateResponse>>
{
    public Task<Result<ShoppingStateResponse>> HandleAsync(
        GetShoppingStateQuery request,
        CancellationToken cancellationToken = default) =>
        repository.ExecuteInRepeatableReadSnapshotAsync(async ct =>
        {
            var access = await PantryAccessGuard.EnsureAccessAsync(repository, request.WorkspaceId, currentUser.UserId, ct);
            if (access.IsFailure)
            {
                return Result.Failure<ShoppingStateResponse>(access.Error);
            }

            var items = await repository.GetItemsAsync(request.WorkspaceId, includeArchived: false, ct);
            var shoppingList = items
                .Where(i => i.OnShoppingList)
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .Select(PantryMappings.ToDto)
                .ToList();

            var boundedLimit = Math.Clamp(request.TripLimit, 1, 50);
            var trips = await repository.GetTripsAsync(request.WorkspaceId, boundedLimit, ct);

            var inProgress = trips
                .Where(t => t.Status == ShoppingTripStatus.InProgress)
                .OrderByDescending(t => t.StartedAtUtc)
                .Select(PantryMappings.ToDto)
                .ToList();

            var recent = trips
                .Where(t => t.Status != ShoppingTripStatus.InProgress)
                .OrderByDescending(t => t.CompletedAtUtc ?? t.StartedAtUtc)
                .Select(PantryMappings.ToDto)
                .ToList();

            var members = access.Value.ActiveMembers
                .Select(m => new PantryMemberDto(m.Id, m.Alias, m.Role))
                .ToList();

            return Result.Success(new ShoppingStateResponse(
                request.WorkspaceId,
                access.Value.Workspace.IsFinanceEnabled,
                members,
                shoppingList,
                inProgress,
                recent));
        }, cancellationToken);
}

internal static class PantryMappings
{
    public static HouseholdItemDto ToDto(HouseholdItem item) =>
        new(
            item.Id,
            item.Name,
            item.StockLevel.ToWireValue(),
            item.IsEssential,
            item.ExpiresOn?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            item.OnShoppingList,
            item.ShoppingListNote,
            item.Notes,
            item.UpdatedAtUtc);

    public static ShoppingTripDto ToDto(ShoppingTrip trip) =>
        new(
            trip.Id,
            trip.Title,
            trip.StoreName,
            trip.Status.ToWireValue(),
            trip.TotalCents.HasValue ? PantryParsers.FromCents(trip.TotalCents.Value) : null,
            trip.PayerAccount,
            trip.StartedByMemberId,
            trip.StartedAtUtc,
            trip.CompletedAtUtc,
            trip.Items
                .OrderBy(i => i.AddedAtUtc)
                .Select(i => new ShoppingTripItemDto(
                    i.Id,
                    i.HouseholdItemId,
                    i.ItemNameSnapshot,
                    i.LineAmountCents.HasValue ? PantryParsers.FromCents(i.LineAmountCents.Value) : null,
                    i.Notes,
                    i.AddedAtUtc))
                .ToList());
}
