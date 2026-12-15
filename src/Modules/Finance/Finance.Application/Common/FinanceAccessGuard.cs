using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using Finance.Application.Abstractions;
using Finance.Domain;

namespace Finance.Application.Common;

internal sealed record FinanceAccessContext(
    FinanceWorkspaceConfig Config,
    WorkspaceMemberProjection Actor,
    IReadOnlyList<WorkspaceMemberProjection> Members);

internal static class FinanceAccessGuard
{
    public static async Task<Result<FinanceAccessContext>> ValidateAccessAsync(
        IFinanceRepository repository,
        ICurrentUser currentUser,
        Guid workspaceId,
        CancellationToken cancellationToken)
    {
        if (!currentUser.IsAuthenticated)
        {
            return DomainError.Unauthorized();
        }

        var config = await repository.GetWorkspaceConfigAsync(workspaceId, cancellationToken);
        if (config is null)
        {
            return DomainError.NotFound(
                "WORKSPACE_NOT_FOUND",
                $"El espacio '{workspaceId}' no existe o aún no se ha sincronizado en Finanzas.",
                suggestedNextStep: "Consulta core://context/me para verificar el workspaceId o espera unos instantes tras crear el espacio.");
        }

        if (!config.IsModuleEnabled)
        {
            return DomainError.Conflict(
                "MODULE_DISABLED",
                $"El módulo FINANCE está desactivado en el espacio '{config.WorkspaceName}'.",
                currentContext: $"WorkspaceId={workspaceId}, Module=FINANCE, Enabled=false",
                suggestedNextStep: "Activa FINANCE usando update_workspace_context en Core antes de registrar operaciones financieras.");
        }

        var members = await repository.GetMembersAsync(workspaceId, cancellationToken);
        var actor = members.FirstOrDefault(m =>
            m.IsLinked && string.Equals(m.UserId, currentUser.UserId, StringComparison.Ordinal));

        if (actor is null)
        {
            return DomainError.Forbidden(
                "No perteneces como miembro activo (LINKED) a este espacio.",
                currentContext: $"WorkspaceId={workspaceId}, ActorUserId={currentUser.UserId}",
                suggestedNextStep: "Consulta core://context/me para comprobar tus espacios activos.");
        }

        return new FinanceAccessContext(config, actor, members);
    }

    public static string ResolveAccountLabel(string account, IReadOnlyDictionary<Guid, WorkspaceMemberProjection> members)
    {
        if (FinanceAccounts.IsSharedPool(account))
        {
            return "Cuenta Común (SHARED_POOL)";
        }

        if (FinanceAccounts.TryParseMemberId(account, out var id) && members.TryGetValue(id, out var member))
        {
            return member.Alias;
        }

        return account;
    }

    public static Result ValidateSettlementAccount(
        string account,
        IReadOnlyDictionary<Guid, WorkspaceMemberProjection> membersById,
        Guid workspaceId)
    {
        if (FinanceAccounts.IsSharedPool(account))
        {
            return Result.Success();
        }

        if (!FinanceAccounts.TryParseMemberId(account, out var memberId) || !membersById.ContainsKey(memberId))
        {
            return Result.Failure(DomainError.NotFound(
                "MEMBER_NOT_FOUND",
                $"La cuenta '{account}' no corresponde a ningún miembro del espacio ni a SHARED_POOL.",
                suggestedNextStep: $"Consulta core://workspaces/{workspaceId} para obtener los memberId válidos o usa 'SHARED_POOL'."));
        }

        // Archived members ARE explicitly allowed in settlements so pending balances can be cleared!
        return Result.Success();
    }
}
