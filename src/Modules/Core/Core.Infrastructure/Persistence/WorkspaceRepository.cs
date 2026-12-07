using System.Security.Cryptography;
using Core.Application.Abstractions;
using Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace Core.Infrastructure.Persistence;

public sealed class WorkspaceRepository(CoreDbContext dbContext) : IWorkspaceRepository
{
    public Task<Workspace?> GetByIdAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
        QueryAggregate()
            .FirstOrDefaultAsync(w => w.Id == workspaceId, cancellationToken);

    public Task<Workspace?> GetByInviteCodeAsync(string inviteCode, CancellationToken cancellationToken = default)
    {
        var normalized = inviteCode.Trim().ToUpperInvariant();
        return QueryAggregate()
            .FirstOrDefaultAsync(w => w.Invites.Any(i => i.Code == normalized), cancellationToken);
    }

    public async Task<IReadOnlyList<Workspace>> GetByUserIdAsync(
        string userId,
        CancellationToken cancellationToken = default) =>
        await QueryAggregate()
            .Where(w => w.Members.Any(m => m.Status == MemberStatus.Linked && m.UserId == userId))
            .ToListAsync(cancellationToken);

    public void Add(Workspace workspace) => dbContext.Workspaces.Add(workspace);

    public Task<bool> WorkspaceHasHistoricalActivityAsync(
        Guid workspaceId,
        CancellationToken cancellationToken = default) =>
        dbContext.WorkspaceActivityProjections
            .AsNoTracking()
            .AnyAsync(x => x.WorkspaceId == workspaceId, cancellationToken);

    public async Task MarkWorkspaceActivityAsync(
        Guid workspaceId,
        string sourceModule,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken = default)
    {
        var existing = await dbContext.WorkspaceActivityProjections
            .FirstOrDefaultAsync(
                x => x.WorkspaceId == workspaceId && x.SourceModule == sourceModule,
                cancellationToken);

        if (existing is null)
        {
            dbContext.WorkspaceActivityProjections.Add(new WorkspaceActivityProjection
            {
                WorkspaceId = workspaceId,
                SourceModule = sourceModule,
                LastActivityAtUtc = occurredAtUtc,
            });
        }
        else if (occurredAtUtc > existing.LastActivityAtUtc)
        {
            existing.LastActivityAtUtc = occurredAtUtc;
        }
    }

    private IQueryable<Workspace> QueryAggregate() =>
        dbContext.Workspaces
            .Include(w => w.Modules)
            .Include(w => w.Members)
            .Include(w => w.Notes)
            .Include(w => w.Invites)
            .AsSplitQuery();
}

public sealed class CryptoInviteCodeGenerator : IInviteCodeGenerator
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public string GenerateCode()
    {
        Span<char> chars = stackalloc char[8];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return $"{new string(chars[..4])}-{new string(chars[4..])}";
    }
}
