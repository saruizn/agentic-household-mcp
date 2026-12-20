using Pantry.Domain;

namespace Pantry.Application.Abstractions;

public interface IPantryRepository
{
    Task<PantryWorkspaceProjection?> GetWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    void AddWorkspace(PantryWorkspaceProjection workspace);

    Task<IReadOnlyList<PantryMemberProjection>> GetMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    Task<PantryMemberProjection?> GetMemberByIdAsync(Guid memberId, CancellationToken cancellationToken = default);
    void AddMember(PantryMemberProjection member);

    Task<IReadOnlyList<HouseholdItem>> GetItemsAsync(Guid workspaceId, bool includeArchived = false, CancellationToken cancellationToken = default);
    Task<HouseholdItem?> GetItemByIdAsync(Guid workspaceId, Guid itemId, CancellationToken cancellationToken = default);
    Task<HouseholdItem?> GetItemByNormalizedNameAsync(Guid workspaceId, string normalizedName, CancellationToken cancellationToken = default);
    void AddItem(HouseholdItem item);

    Task<IReadOnlyList<ShoppingTrip>> GetTripsAsync(Guid workspaceId, int limit = 20, CancellationToken cancellationToken = default);
    Task<ShoppingTrip?> GetTripByIdAsync(Guid workspaceId, Guid tripId, CancellationToken cancellationToken = default);
    void AddTrip(ShoppingTrip trip);

    Task<TResult> ExecuteInRepeatableReadSnapshotAsync<TResult>(
        Func<CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken = default);
}
