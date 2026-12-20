using BuildingBlocks.Domain;
using Pantry.Application.Abstractions;
using Pantry.Domain;

namespace Pantry.Application.Common;

public sealed record PantryAccessContext(
    PantryWorkspaceProjection Workspace,
    PantryMemberProjection ActorMember,
    IReadOnlyList<PantryMemberProjection> AllMembers,
    IReadOnlyList<PantryMemberProjection> ActiveMembers);

public static class PantryAccessGuard
{
    public static async Task<Result<PantryAccessContext>> EnsureAccessAsync(
        IPantryRepository repository,
        Guid workspaceId,
        string userId,
        CancellationToken cancellationToken)
    {
        var workspace = await repository.GetWorkspaceAsync(workspaceId, cancellationToken);
        if (workspace is null)
        {
            return Result.Failure<PantryAccessContext>(new DomainError(
                PantryErrors.WorkspaceNotFound,
                $"El espacio '{workspaceId}' no existe o aún no se ha sincronizado en Despensa.",
                $"workspaceId={workspaceId}",
                "Lee core://context/me para verificar tus espacios activos y reintenta."));
        }

        if (!workspace.IsPantryEnabled)
        {
            return Result.Failure<PantryAccessContext>(new DomainError(
                PantryErrors.ModuleDisabled,
                "El módulo PANTRY está desactivado en este espacio.",
                $"workspaceId={workspaceId}, isPantryEnabled=false",
                "Actívalo primero usando update_workspace_context en Core (moduleToggles: [{ moduleName: \"PANTRY\", isEnabled: true }])."));
        }

        var members = await repository.GetMembersAsync(workspaceId, cancellationToken);
        var actor = members.FirstOrDefault(m =>
            !m.IsArchived &&
            !string.IsNullOrWhiteSpace(m.UserId) &&
            string.Equals(m.UserId, userId, StringComparison.Ordinal));

        if (actor is null)
        {
            return Result.Failure<PantryAccessContext>(new DomainError(
                PantryErrors.ForbiddenNotMember,
                "No perteneces de forma activa a este espacio.",
                $"workspaceId={workspaceId}, userId={userId}",
                "Comprueba tus espacios activos en core://context/me o reclama una invitación en Core."));
        }

        var activeMembers = members.Where(m => !m.IsArchived).OrderBy(m => m.Alias, StringComparer.OrdinalIgnoreCase).ToList();
        return Result.Success(new PantryAccessContext(workspace, actor, members, activeMembers));
    }
}
