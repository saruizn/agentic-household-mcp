using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Core.Application.Abstractions;
using Core.Domain;

namespace Core.Application.Features.ReadContext;

public sealed record GetMyContextQuery : IQuery<Result<MyContextResponse>>;

public sealed record AvailableModuleDto(
    string Name,
    string Description,
    bool IsAlwaysEnabled);

public sealed record UserWorkspaceSummaryDto(
    Guid WorkspaceId,
    string Name,
    string TimeZone,
    Guid MyMemberId,
    string MyAlias,
    string MyRole,
    IReadOnlyCollection<string> EnabledModules,
    int ActiveMembersCount);

public sealed record MyContextResponse(
    string UserId,
    string? Email,
    string? DisplayName,
    IReadOnlyCollection<AvailableModuleDto> AvailableModules,
    IReadOnlyCollection<UserWorkspaceSummaryDto> Workspaces);

public sealed class GetMyContextHandler(
    IWorkspaceRepository repository,
    ICurrentUser currentUser)
    : IRequestHandler<GetMyContextQuery, Result<MyContextResponse>>
{
    internal static IReadOnlyCollection<AvailableModuleDto> CatalogDtos { get; } = ModuleCatalog.All
        .Select(m => new AvailableModuleDto(m.Name, m.Description, m.IsAlwaysEnabled))
        .ToArray();

    public async Task<Result<MyContextResponse>> HandleAsync(
        GetMyContextQuery request,
        CancellationToken cancellationToken = default)
    {
        if (!currentUser.IsAuthenticated)
        {
            return DomainError.Unauthorized();
        }

        var workspaces = await repository.GetByUserIdAsync(currentUser.UserId, cancellationToken);
        var items = new List<UserWorkspaceSummaryDto>(workspaces.Count);

        foreach (var ws in workspaces.OrderBy(w => w.CreatedAtUtc))
        {
            var me = ws.FindMemberByUserId(currentUser.UserId);
            if (me is null)
            {
                continue;
            }

            items.Add(new UserWorkspaceSummaryDto(
                ws.Id,
                ws.Name,
                ws.TimeZone,
                me.Id,
                me.Alias,
                me.Role.ToString().ToUpperInvariant(),
                ws.Modules.Where(m => m.IsEnabled).Select(m => m.ModuleName).OrderBy(m => m, StringComparer.Ordinal).ToArray(),
                ws.Members.Count(m => m.IsActive)));
        }

        return new MyContextResponse(
            currentUser.UserId,
            currentUser.Email,
            currentUser.DisplayName,
            CatalogDtos,
            items);
    }
}

public sealed record GetWorkspaceDetailQuery(Guid WorkspaceId) : IQuery<Result<WorkspaceDetailResponse>>;

public sealed record MemberDetailDto(
    Guid MemberId,
    string Alias,
    string Role,
    string Status,
    string? UserId,
    IReadOnlyCollection<NoteItemDto> Notes);

public sealed record NoteItemDto(Guid NoteId, string Content, DateTimeOffset CreatedAtUtc);

public sealed record WorkspaceDetailResponse(
    Guid WorkspaceId,
    string Name,
    string TimeZone,
    Guid ActorMemberId,
    string ActorAlias,
    string ActorRole,
    IReadOnlyCollection<string> EnabledModules,
    IReadOnlyCollection<AvailableModuleDto> AvailableModules,
    IReadOnlyCollection<NoteItemDto> WorkspaceNotes,
    IReadOnlyCollection<MemberDetailDto> Members);

public sealed class GetWorkspaceDetailHandler(
    IWorkspaceRepository repository,
    ICurrentUser currentUser)
    : IRequestHandler<GetWorkspaceDetailQuery, Result<WorkspaceDetailResponse>>
{
    public async Task<Result<WorkspaceDetailResponse>> HandleAsync(
        GetWorkspaceDetailQuery request,
        CancellationToken cancellationToken = default)
    {
        if (!currentUser.IsAuthenticated)
        {
            return DomainError.Unauthorized();
        }

        var workspace = await repository.GetByIdAsync(request.WorkspaceId, cancellationToken);
        if (workspace is null)
        {
            return DomainError.NotFound(
                "WORKSPACE_NOT_FOUND",
                $"No se encontró el espacio '{request.WorkspaceId}'.",
                suggestedNextStep: "Consulta core://context/me para obtener tus workspaceId activos.");
        }

        var actor = workspace.FindMemberByUserId(currentUser.UserId);
        if (actor is null)
        {
            return DomainError.Forbidden(
                "No tienes acceso a este espacio.",
                suggestedNextStep: "Consulta core://context/me para ver los espacios a los que perteneces.");
        }

        var workspaceNotes = workspace.Notes
            .Where(n => !n.MemberId.HasValue)
            .OrderBy(n => n.CreatedAtUtc)
            .Select(n => new NoteItemDto(n.Id, n.Content, n.CreatedAtUtc))
            .ToArray();

        var members = workspace.Members
            .OrderBy(m => m.Status == MemberStatus.Archived ? 1 : 0)
            .ThenBy(m => m.Alias, StringComparer.OrdinalIgnoreCase)
            .Select(m => new MemberDetailDto(
                m.Id,
                m.Alias,
                m.Role.ToString().ToUpperInvariant(),
                m.Status.ToString().ToUpperInvariant(),
                m.UserId,
                workspace.Notes
                    .Where(n => n.MemberId == m.Id)
                    .OrderBy(n => n.CreatedAtUtc)
                    .Select(n => new NoteItemDto(n.Id, n.Content, n.CreatedAtUtc))
                    .ToArray()))
            .ToArray();

        return new WorkspaceDetailResponse(
            workspace.Id,
            workspace.Name,
            workspace.TimeZone,
            actor.Id,
            actor.Alias,
            actor.Role.ToString().ToUpperInvariant(),
            workspace.Modules.Where(m => m.IsEnabled).Select(m => m.ModuleName).OrderBy(m => m, StringComparer.Ordinal).ToArray(),
            GetMyContextHandler.CatalogDtos,
            workspaceNotes,
            members);
    }
}
