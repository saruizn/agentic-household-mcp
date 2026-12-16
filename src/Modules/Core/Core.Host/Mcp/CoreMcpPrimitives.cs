using System.ComponentModel;
using System.Globalization;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Mcp;
using Core.Application.Features.CreateWorkspace;
using Core.Application.Features.ManageMemberLink;
using Core.Application.Features.ReadContext;
using Core.Application.Features.UpdateWorkspaceContext;
using Core.Application.Features.UpsertWorkspaceMembers;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Core.Host.Mcp;

[McpServerResourceType]
public sealed class CoreMcpResources(ISender sender)
{
    [McpServerResource(
        UriTemplate = "core://context/me",
        Name = "core_context_me",
        Title = "Contexto global del usuario autenticado",
        MimeType = "application/json")]
    [Description("Devuelve los espacios activos del usuario autenticado, módulos habilitados, catálogo availableModules activable con update_workspace_context y su myMemberId/myAlias.")]
    public async Task<string> GetMyContextAsync(CancellationToken cancellationToken)
    {
        var result = await sender.SendAsync(new GetMyContextQuery(), cancellationToken);
        return result.IsSuccess
            ? McpResponseFormatter.SerializeResourceJson(result.Value)
            : McpResponseFormatter.SerializeResourceJson(new { error = result.Error.ToFormattedAgentMessage() });
    }

    [McpServerResource(
        UriTemplate = "core://workspaces/{workspaceId}",
        Name = "core_workspace_detail",
        Title = "Detalle completo del espacio de convivencia",
        MimeType = "application/json")]
    [Description("Devuelve configuración, módulos activos, catálogo availableModules activable con update_workspace_context, notas compartidas y lista de miembros (alias, rol, estado y notas personales) de un espacio.")]
    public async Task<string> GetWorkspaceDetailAsync(
        [Description("UUID del espacio de convivencia.")] Guid workspaceId,
        CancellationToken cancellationToken)
    {
        var result = await sender.SendAsync(new GetWorkspaceDetailQuery(workspaceId), cancellationToken);
        return result.IsSuccess
            ? McpResponseFormatter.SerializeResourceJson(result.Value)
            : McpResponseFormatter.SerializeResourceJson(new { error = result.Error.ToFormattedAgentMessage() });
    }
}

[McpServerToolType]
public sealed class CoreMcpTools(ISender sender)
{
    [McpServerTool(Name = "create_workspace")]
    [Description("Crea un espacio de convivencia aislado, asigna al usuario autenticado como ADMIN LINKED y opcionalmente da de alta miembros MANAGED iniciales en lote.")]
    public async Task<CallToolResult> CreateWorkspaceAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("Nombre del espacio (ej. 'Piso Centro', 'Viaje Japón').")] string name,
        [Description("Zona horaria IANA (por defecto Europe/Madrid).")] string? timeZone = null,
        [Description("Alias del creador dentro del espacio.")] string? creatorAlias = null,
        [Description("Módulos activos iniciales (CORE siempre activo; ej. ['CORE', 'FINANCE']).")] IReadOnlyCollection<string>? initialModules = null,
        [Description("Alias de miembros MANAGED iniciales a incorporar en lote.")] IReadOnlyCollection<string>? initialMemberAliases = null,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new CreateWorkspaceCommand(idempotencyKey, name, timeZone, creatorAlias, initialModules, initialMemberAliases),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value => new McpToolResponsePayload(
            ConfirmationAndDiff: $"+ Espacio creado: '{value.Name}' (workspaceId={value.WorkspaceId}, tz={value.TimeZone}).",
            DomainBreakdown: string.Join(
                Environment.NewLine,
                [
                    $"- Módulos activos: {string.Join(", ", value.EnabledModules)}",
                    .. value.Members.Select(m => $"- Miembro '{m.Alias}' ({m.Role}, {m.Status}, memberId={m.MemberId})"),
                ]),
            WarningsAndSummary: string.Create(
                CultureInfo.InvariantCulture,
                $"Espacio operativo con {value.Members.Count} miembro(s). Siguiente lectura recomendada: core://workspaces/{value.WorkspaceId}."),
            StructuredData: value));
    }

    [McpServerTool(Name = "upsert_workspace_members")]
    [Description("Gestiona miembros en lote en un espacio: ADD_OR_UPDATE (idempotente), ARCHIVE (baja o archivado si hay historial), CHANGE_ROLE (ADMIN/MEMBER) y UNLINK_USER (LINKED->MANAGED).")]
    public async Task<CallToolResult> UpsertWorkspaceMembersAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("UUID del espacio objetivo.")] Guid workspaceId,
        [Description("Lista de operaciones en lote sobre miembros.")] IReadOnlyCollection<MemberOperationItem> operations,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new UpsertWorkspaceMembersCommand(idempotencyKey, workspaceId, operations),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value => new McpToolResponsePayload(
            ConfirmationAndDiff: $"Operaciones sobre miembros aplicadas en '{value.WorkspaceName}' ({value.Results.Count} operación/es).",
            DomainBreakdown: string.Join(
                Environment.NewLine,
                value.Results.Select(r => $"- [{r.Action}] '{r.Alias}' (memberId={r.MemberId}) -> {r.Outcome} ({r.Role}, {r.Status})")),
            WarningsAndSummary: string.Create(
                CultureInfo.InvariantCulture,
                $"Estado del espacio: {value.ActiveMemberCount} miembro(s) activo(s), {value.ArchivedMemberCount} archivado(s)."),
            Warnings: value.Warnings,
            StructuredData: value));
    }

    [McpServerTool(Name = "manage_member_link")]
    [Description("Genera un código temporal de invitación (GENERATE_INVITE) para un miembro MANAGED o lo canjea (CLAIM_INVITE) para vincular la cuenta autenticada (MANAGED->LINKED).")]
    public async Task<CallToolResult> ManageMemberLinkAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("Acción: GENERATE_INVITE o CLAIM_INVITE.")] string action,
        [Description("UUID del espacio (requerido para GENERATE_INVITE).")] Guid? workspaceId = null,
        [Description("UUID del miembro MANAGED (requerido para GENERATE_INVITE).")] Guid? memberId = null,
        [Description("Código de invitación temporal (requerido para CLAIM_INVITE).")] string? inviteCode = null,
        [Description("Horas de validez de la invitación (por defecto 72h).")] int? expiresInHours = null,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new ManageMemberLinkCommand(idempotencyKey, action, workspaceId, memberId, inviteCode, expiresInHours),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value =>
        {
            var isGenerate = string.Equals(value.Action, MemberLinkActions.GenerateInvite, StringComparison.OrdinalIgnoreCase);
            return new McpToolResponsePayload(
                ConfirmationAndDiff: isGenerate
                    ? $"+ Invitación generada para '{value.MemberAlias}' en '{value.WorkspaceName}': código {value.InviteCode}."
                    : $"+ Cuenta vinculada: '{value.MemberAlias}' en '{value.WorkspaceName}' pasó de MANAGED a LINKED.",
                DomainBreakdown: isGenerate
                    ? $"- Miembro objetivo: {value.MemberAlias} ({value.MemberId})\n- Código: {value.InviteCode}\n- Expira (UTC): {value.ExpiresAtUtc:O}"
                    : $"- Espacio: {value.WorkspaceName} ({value.WorkspaceId})\n- Miembro vinculado: {value.MemberAlias} ({value.MemberId})\n- Estado actual: {value.MemberStatus}",
                WarningsAndSummary: isGenerate
                    ? "Comparte este código con la persona para que ejecute manage_member_link con CLAIM_INVITE desde su agente."
                    : $"Tu cuenta hereda todo el historial previo de '{value.MemberAlias}'. Consulta core://workspaces/{value.WorkspaceId}.",
                StructuredData: value);
        });
    }

    [McpServerTool(Name = "update_workspace_context")]
    [Description("Activa o desactiva módulos en el espacio y gestiona notas de contexto operativo compartido a nivel de espacio o miembro.")]
    public async Task<CallToolResult> UpdateWorkspaceContextAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("UUID del espacio objetivo.")] Guid workspaceId,
        [Description("Módulos a activar/desactivar (ej. [{moduleName:'FINANCE', isEnabled:true}]).")] IReadOnlyCollection<ModuleToggleItem>? moduleToggles = null,
        [Description("Notas de convivencia a añadir (con memberId opcional para notas de miembro).")] IReadOnlyCollection<NoteAddItem>? notesToAdd = null,
        [Description("IDs de notas a eliminar.")] IReadOnlyCollection<Guid>? noteIdsToRemove = null,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new UpdateWorkspaceContextCommand(idempotencyKey, workspaceId, moduleToggles, notesToAdd, noteIdsToRemove),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value => new McpToolResponsePayload(
            ConfirmationAndDiff: $"Contexto actualizado en '{value.WorkspaceName}' ({value.AppliedChanges.Count} cambio/s).",
            DomainBreakdown: string.Join(Environment.NewLine, value.AppliedChanges.Select(c => $"- {c}")),
            WarningsAndSummary: string.Create(
                CultureInfo.InvariantCulture,
                $"Módulos activos: {string.Join(", ", value.EnabledModules)} | Notas totales activas: {value.CurrentNotes.Count}."),
            StructuredData: value));
    }
}
