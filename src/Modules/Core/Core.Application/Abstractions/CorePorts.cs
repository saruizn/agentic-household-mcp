using Core.Domain;

namespace Core.Application.Abstractions;

public interface IWorkspaceRepository
{
    Task<Workspace?> GetByIdAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    Task<Workspace?> GetByInviteCodeAsync(string inviteCode, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Workspace>> GetByUserIdAsync(string userId, CancellationToken cancellationToken = default);
    void Add(Workspace workspace);
    Task<bool> WorkspaceHasHistoricalActivityAsync(Guid workspaceId, CancellationToken cancellationToken = default);
    Task MarkWorkspaceActivityAsync(Guid workspaceId, string sourceModule, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken = default);
}

public interface IInviteCodeGenerator
{
    string GenerateCode();
}
