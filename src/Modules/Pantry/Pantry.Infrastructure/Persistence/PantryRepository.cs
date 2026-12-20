using System.Data;
using Microsoft.EntityFrameworkCore;
using Pantry.Application.Abstractions;
using Pantry.Domain;

namespace Pantry.Infrastructure.Persistence;

public sealed class PantryRepository(PantryDbContext dbContext) : IPantryRepository
{
    public Task<PantryWorkspaceProjection?> GetWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        dbContext.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, cancellationToken);

    public void AddWorkspace(PantryWorkspaceProjection workspace) =>
        dbContext.Workspaces.Add(workspace);

    public async Task<IReadOnlyList<PantryMemberProjection>> GetMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        await dbContext.Members
            .Where(m => m.WorkspaceId == workspaceId)
            .OrderBy(m => m.Alias)
            .ToListAsync(cancellationToken);

    public Task<PantryMemberProjection?> GetMemberByIdAsync(Guid memberId, CancellationToken cancellationToken = default) =>
        dbContext.Members.FirstOrDefaultAsync(m => m.Id == memberId, cancellationToken);

    public void AddMember(PantryMemberProjection member) =>
        dbContext.Members.Add(member);

    public async Task<IReadOnlyList<HouseholdItem>> GetItemsAsync(
        Guid workspaceId,
        bool includeArchived = false,
        CancellationToken cancellationToken = default)
    {
        var query = dbContext.HouseholdItems.Where(i => i.WorkspaceId == workspaceId);
        if (!includeArchived)
        {
            query = query.Where(i => !i.IsArchived);
        }

        return await query.OrderBy(i => i.Name).ToListAsync(cancellationToken);
    }

    public Task<HouseholdItem?> GetItemByIdAsync(Guid workspaceId, Guid itemId, CancellationToken cancellationToken = default) =>
        dbContext.HouseholdItems.FirstOrDefaultAsync(i => i.WorkspaceId == workspaceId && i.Id == itemId, cancellationToken);

    public Task<HouseholdItem?> GetItemByNormalizedNameAsync(Guid workspaceId, string normalizedName, CancellationToken cancellationToken = default) =>
        dbContext.HouseholdItems.FirstOrDefaultAsync(
            i => i.WorkspaceId == workspaceId && i.NormalizedName == normalizedName,
            cancellationToken);

    public void AddItem(HouseholdItem item) =>
        dbContext.HouseholdItems.Add(item);

    public async Task<IReadOnlyList<ShoppingTrip>> GetTripsAsync(
        Guid workspaceId,
        int limit = 20,
        CancellationToken cancellationToken = default) =>
        await dbContext.ShoppingTrips
            .Include(t => t.Items)
            .Where(t => t.WorkspaceId == workspaceId)
            .OrderByDescending(t => t.StartedAtUtc)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public Task<ShoppingTrip?> GetTripByIdAsync(Guid workspaceId, Guid tripId, CancellationToken cancellationToken = default) =>
        dbContext.ShoppingTrips
            .Include(t => t.Items)
            .FirstOrDefaultAsync(t => t.WorkspaceId == workspaceId && t.Id == tripId, cancellationToken);

    public void AddTrip(ShoppingTrip trip) =>
        dbContext.ShoppingTrips.Add(trip);

    public async Task<TResult> ExecuteInRepeatableReadSnapshotAsync<TResult>(
        Func<CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (dbContext.Database.CurrentTransaction is not null)
        {
            return await action(cancellationToken);
        }

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
            var result = await action(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        });
    }
}
