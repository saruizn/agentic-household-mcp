using System.Diagnostics;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Core.Application.Abstractions;
using Core.Domain;
using FluentValidation;

namespace Core.Application.Features.UpsertWorkspaceMembers;

public static class MemberOperationActions
{
    public const string AddOrUpdate = "ADD_OR_UPDATE";
    public const string Archive = "ARCHIVE";
    public const string ChangeRole = "CHANGE_ROLE";
    public const string UnlinkUser = "UNLINK_USER";
}

public sealed record MemberOperationItem(
    string Action,
    Guid? MemberId = null,
    string? Alias = null,
    string? Role = null,
    bool? ForceArchive = null);

public sealed record UpsertWorkspaceMembersCommand(
    Guid IdempotencyKey,
    Guid WorkspaceId,
    IReadOnlyCollection<MemberOperationItem> Operations)
    : ICommand<Result<UpsertWorkspaceMembersResponse>>, IIdempotentCommand
{
    Guid? IIdempotentCommand.WorkspaceId => WorkspaceId;
}

public sealed record MemberOperationResultDto(
    string Action,
    Guid MemberId,
    string Alias,
    string Role,
    string Status,
    string Outcome);

public sealed record UpsertWorkspaceMembersResponse(
    Guid WorkspaceId,
    string WorkspaceName,
    IReadOnlyCollection<MemberOperationResultDto> Results,
    IReadOnlyCollection<string> Warnings,
    int ActiveMemberCount,
    int ArchivedMemberCount);

public sealed class UpsertWorkspaceMembersValidator : AbstractValidator<UpsertWorkspaceMembersCommand>
{
    private static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        MemberOperationActions.AddOrUpdate,
        MemberOperationActions.Archive,
        MemberOperationActions.ChangeRole,
        MemberOperationActions.UnlinkUser,
    };

    public UpsertWorkspaceMembersValidator()
    {
        RuleFor(x => x.WorkspaceId).NotEmpty();
        RuleFor(x => x.Operations).NotEmpty().WithMessage("Debes indicar al menos una operación sobre miembros.");
        RuleForEach(x => x.Operations).ChildRules(op =>
        {
            op.RuleFor(i => i.Action)
                .NotEmpty()
                .Must(a => AllowedActions.Contains(a.Trim()))
                .WithMessage("Acción no válida. Usa ADD_OR_UPDATE, ARCHIVE, CHANGE_ROLE o UNLINK_USER.");
        });
    }
}

public sealed class UpsertWorkspaceMembersHandler(
    IWorkspaceRepository repository,
    ICurrentUser currentUser,
    IClock clock,
    IOutboxWriter outboxWriter)
    : IRequestHandler<UpsertWorkspaceMembersCommand, Result<UpsertWorkspaceMembersResponse>>
{
    public async Task<Result<UpsertWorkspaceMembersResponse>> HandleAsync(
        UpsertWorkspaceMembersCommand request,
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
                suggestedNextStep: "Consulta core://context/me para ver los workspaceId disponibles.");
        }

        var actor = workspace.FindMemberByUserId(currentUser.UserId);
        if (actor is null)
        {
            return DomainError.Forbidden(
                "No perteneces a este espacio.",
                currentContext: $"WorkspaceId={workspace.Id}, ActorUserId={currentUser.UserId}",
                suggestedNextStep: "Consulta core://context/me o solicita una invitación a un ADMIN.");
        }

        var now = clock.UtcNow;
        var results = new List<MemberOperationResultDto>();
        var warnings = new List<string>();
        var hasWorkspaceActivity = await repository.WorkspaceHasHistoricalActivityAsync(workspace.Id, cancellationToken);

        foreach (var op in request.Operations)
        {
            var action = op.Action.Trim().ToUpperInvariant();
            switch (action)
            {
                case MemberOperationActions.AddOrUpdate:
                {
                    if (string.IsNullOrWhiteSpace(op.Alias))
                    {
                        return DomainError.Validation(
                            "El campo 'alias' es obligatorio para ADD_OR_UPDATE.",
                            suggestedNextStep: "Indica el alias del participante a añadir o actualizar.");
                    }

                    MemberRole? parsedRole = null;
                    if (!string.IsNullOrWhiteSpace(op.Role))
                    {
                        if (!TryParseRole(op.Role, out var r))
                        {
                            return DomainError.Validation(
                                $"Rol '{op.Role}' no válido.",
                                suggestedNextStep: "Usa ADMIN o MEMBER.");
                        }

                        if (r == MemberRole.Admin && actor.Role != MemberRole.Admin)
                        {
                            return DomainError.Forbidden(
                                "Solo un ADMIN puede asignar el rol ADMIN.",
                                currentContext: $"ActorAlias={actor.Alias}, ActorRole={actor.Role}",
                                suggestedNextStep: "Solicita a un ADMIN que realice el cambio de rol.");
                        }

                        var existingMember = workspace.FindMemberByAlias(op.Alias);
                        if (existingMember is not null && existingMember.Role != r && actor.Role != MemberRole.Admin)
                        {
                            return DomainError.Forbidden(
                                "Solo un ADMIN puede modificar el rol de un miembro existente.",
                                currentContext: $"ActorAlias={actor.Alias}, ActorRole={actor.Role}, TargetAlias={existingMember.Alias}, TargetRole={existingMember.Role}",
                                suggestedNextStep: "Pide a un ADMIN que ejecute CHANGE_ROLE si es necesario modificar roles.");
                        }

                        parsedRole = r;
                    }

                    var outcomeResult = workspace.UpsertManagedMember(op.Alias, parsedRole, now);
                    if (outcomeResult.IsFailure)
                    {
                        return outcomeResult.Error;
                    }

                    var outcome = outcomeResult.Value;
                    var member = outcome.Member;
                    results.Add(new MemberOperationResultDto(
                        action,
                        member.Id,
                        member.Alias,
                        member.Role.ToString().ToUpperInvariant(),
                        member.Status.ToString().ToUpperInvariant(),
                        outcome.WasCreated ? "CREATED_MANAGED" : "UPDATED_EXISTING"));

                    if (outcome.WasCreated)
                    {
                        outboxWriter.Enqueue(new MemberAddedIntegrationEvent(
                            Guid.NewGuid(),
                            now,
                            workspace.Id,
                            member.Id,
                            member.Alias,
                            member.Role.ToString().ToUpperInvariant(),
                            member.Status.ToString().ToUpperInvariant(),
                            member.UserId,
                            Activity.Current?.Id));
                    }
                    else
                    {
                        outboxWriter.Enqueue(new MemberUpdatedIntegrationEvent(
                            Guid.NewGuid(),
                            now,
                            workspace.Id,
                            member.Id,
                            member.Alias,
                            member.Role.ToString().ToUpperInvariant(),
                            member.Status.ToString().ToUpperInvariant(),
                            member.UserId,
                            Activity.Current?.Id));
                    }

                    break;
                }

                case MemberOperationActions.ChangeRole:
                {
                    if (actor.Role != MemberRole.Admin)
                    {
                        return DomainError.Forbidden(
                            "Solo un ADMIN puede cambiar roles de miembros.",
                            currentContext: $"ActorAlias={actor.Alias}, ActorRole={actor.Role}",
                            suggestedNextStep: "Pide a un ADMIN del espacio que ejecute el cambio de rol.");
                    }

                    var target = ResolveTargetMember(workspace, op);
                    if (target is null)
                    {
                        return DomainError.NotFound(
                            "MEMBER_NOT_FOUND",
                            "No se encontró el miembro objetivo para CHANGE_ROLE.",
                            suggestedNextStep: $"Consulta core://workspaces/{workspace.Id} para obtener el memberId o alias exacto.");
                    }

                    if (string.IsNullOrWhiteSpace(op.Role) || !TryParseRole(op.Role, out var newRole))
                    {
                        return DomainError.Validation(
                            "Debes indicar un 'role' válido (ADMIN o MEMBER) para CHANGE_ROLE.",
                            suggestedNextStep: "Usa role='ADMIN' o role='MEMBER'.");
                    }

                    var roleResult = workspace.ChangeMemberRole(target.Id, newRole);
                    if (roleResult.IsFailure)
                    {
                        return roleResult.Error;
                    }

                    var updated = roleResult.Value;
                    results.Add(new MemberOperationResultDto(
                        action,
                        updated.Id,
                        updated.Alias,
                        updated.Role.ToString().ToUpperInvariant(),
                        updated.Status.ToString().ToUpperInvariant(),
                        $"ROLE_CHANGED_TO_{updated.Role.ToString().ToUpperInvariant()}"));

                    outboxWriter.Enqueue(new MemberUpdatedIntegrationEvent(
                        Guid.NewGuid(),
                        now,
                        workspace.Id,
                        updated.Id,
                        updated.Alias,
                        updated.Role.ToString().ToUpperInvariant(),
                        updated.Status.ToString().ToUpperInvariant(),
                        updated.UserId,
                        Activity.Current?.Id));

                    break;
                }

                case MemberOperationActions.UnlinkUser:
                {
                    var target = ResolveTargetMember(workspace, op);
                    if (target is null)
                    {
                        return DomainError.NotFound(
                            "MEMBER_NOT_FOUND",
                            "No se encontró el miembro objetivo para UNLINK_USER.",
                            suggestedNextStep: $"Consulta core://workspaces/{workspace.Id} para obtener el memberId o alias exacto.");
                    }

                    if (actor.Role != MemberRole.Admin && target.Id != actor.Id)
                    {
                        return DomainError.Forbidden(
                            "Solo un ADMIN o el propio miembro puede desvincular una cuenta.",
                            currentContext: $"ActorMemberId={actor.Id}, TargetMemberId={target.Id}",
                            suggestedNextStep: "Pide a un ADMIN que desvincule esta cuenta.");
                    }

                    var unlinkResult = workspace.UnlinkUser(target.Id);
                    if (unlinkResult.IsFailure)
                    {
                        return unlinkResult.Error;
                    }

                    var unlinked = unlinkResult.Value;
                    results.Add(new MemberOperationResultDto(
                        action,
                        unlinked.Id,
                        unlinked.Alias,
                        unlinked.Role.ToString().ToUpperInvariant(),
                        unlinked.Status.ToString().ToUpperInvariant(),
                        "UNLINKED_TO_MANAGED"));

                    outboxWriter.Enqueue(new MemberUpdatedIntegrationEvent(
                        Guid.NewGuid(),
                        now,
                        workspace.Id,
                        unlinked.Id,
                        unlinked.Alias,
                        unlinked.Role.ToString().ToUpperInvariant(),
                        unlinked.Status.ToString().ToUpperInvariant(),
                        unlinked.UserId,
                        Activity.Current?.Id));

                    break;
                }

                case MemberOperationActions.Archive:
                {
                    if (actor.Role != MemberRole.Admin)
                    {
                        return DomainError.Forbidden(
                            "Solo un ADMIN puede archivar o dar de baja a un miembro.",
                            currentContext: $"ActorAlias={actor.Alias}, ActorRole={actor.Role}",
                            suggestedNextStep: "Pide a un ADMIN del espacio que archive a este miembro.");
                    }

                    var target = ResolveTargetMember(workspace, op);
                    if (target is null)
                    {
                        return DomainError.NotFound(
                            "MEMBER_NOT_FOUND",
                            "No se encontró el miembro objetivo para ARCHIVE.",
                            suggestedNextStep: $"Consulta core://workspaces/{workspace.Id} para ver la lista de miembros.");
                    }

                    var keepHistory = (op.ForceArchive ?? false) || hasWorkspaceActivity;
                    var archiveResult = workspace.ArchiveOrRemoveMember(target.Id, keepHistory, now);
                    if (archiveResult.IsFailure)
                    {
                        return archiveResult.Error;
                    }

                    var archiveOutcome = archiveResult.Value;
                    results.Add(new MemberOperationResultDto(
                        action,
                        archiveOutcome.Member.Id,
                        archiveOutcome.Member.Alias,
                        archiveOutcome.Member.Role.ToString().ToUpperInvariant(),
                        archiveOutcome.HardDeleted ? "REMOVED" : "ARCHIVED",
                        archiveOutcome.HardDeleted ? "HARD_DELETED_NO_HISTORY" : "ARCHIVED_WITH_HISTORY"));

                    if (!archiveOutcome.HardDeleted)
                    {
                        warnings.Add(
                            $"El miembro '{archiveOutcome.Member.Alias}' pasó a ARCHIVED. Verifica finance://workspaces/{workspace.Id}/summary por si conserva saldo pendiente de liquidación o reglas recurrentes auto-pausadas.");
                    }

                    outboxWriter.Enqueue(new MemberArchivedIntegrationEvent(
                        Guid.NewGuid(),
                        now,
                        workspace.Id,
                        archiveOutcome.Member.Id,
                        archiveOutcome.Member.Alias,
                        archiveOutcome.HardDeleted,
                        Activity.Current?.Id));

                    break;
                }
            }
        }

        return new UpsertWorkspaceMembersResponse(
            workspace.Id,
            workspace.Name,
            results,
            warnings,
            workspace.Members.Count(m => m.IsActive),
            workspace.Members.Count(m => m.Status == MemberStatus.Archived));
    }

    private static WorkspaceMember? ResolveTargetMember(Workspace workspace, MemberOperationItem op)
    {
        if (op.MemberId.HasValue)
        {
            return workspace.FindMemberById(op.MemberId.Value);
        }

        if (!string.IsNullOrWhiteSpace(op.Alias))
        {
            return workspace.FindMemberByAlias(op.Alias);
        }

        return null;
    }

    private static bool TryParseRole(string value, out MemberRole role)
    {
        var trimmed = value.Trim();
        if (int.TryParse(trimmed, out _))
        {
            role = default;
            return false;
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out role) && Enum.IsDefined(role);
    }
}
