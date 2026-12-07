using System.Diagnostics;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Core.Application.Abstractions;
using Core.Domain;
using FluentValidation;

namespace Core.Application.Features.UpdateWorkspaceContext;

public sealed record ModuleToggleItem(string ModuleName, bool IsEnabled);

public sealed record NoteAddItem(string Content, Guid? MemberId = null);

public sealed record UpdateWorkspaceContextCommand(
    Guid IdempotencyKey,
    Guid WorkspaceId,
    IReadOnlyCollection<ModuleToggleItem>? ModuleToggles = null,
    IReadOnlyCollection<NoteAddItem>? NotesToAdd = null,
    IReadOnlyCollection<Guid>? NoteIdsToRemove = null)
    : ICommand<Result<UpdateWorkspaceContextResponse>>, IIdempotentCommand
{
    Guid? IIdempotentCommand.WorkspaceId => WorkspaceId;
}

public sealed record WorkspaceNoteDto(
    Guid NoteId,
    Guid? MemberId,
    string? MemberAlias,
    string Content,
    DateTimeOffset CreatedAtUtc);

public sealed record UpdateWorkspaceContextResponse(
    Guid WorkspaceId,
    string WorkspaceName,
    IReadOnlyCollection<string> EnabledModules,
    IReadOnlyCollection<string> AppliedChanges,
    IReadOnlyCollection<WorkspaceNoteDto> CurrentNotes);

public sealed class UpdateWorkspaceContextValidator : AbstractValidator<UpdateWorkspaceContextCommand>
{
    public UpdateWorkspaceContextValidator()
    {
        RuleFor(x => x.WorkspaceId).NotEmpty();
        RuleFor(x => x)
            .Must(x => (x.ModuleToggles is { Count: > 0 }) ||
                       (x.NotesToAdd is { Count: > 0 }) ||
                       (x.NoteIdsToRemove is { Count: > 0 }))
            .WithMessage("Debes indicar al menos un cambio en moduleToggles, notesToAdd o noteIdsToRemove.");

        RuleForEach(x => x.ModuleToggles)
            .Must(t => ModuleNames.All.Contains(ModuleNames.Normalize(t.ModuleName)))
            .WithMessage("Módulo no reconocido. Módulos soportados: CORE, FINANCE, PANTRY.")
            .When(x => x.ModuleToggles is not null);
    }
}

public sealed class UpdateWorkspaceContextHandler(
    IWorkspaceRepository repository,
    ICurrentUser currentUser,
    IClock clock,
    IOutboxWriter outboxWriter)
    : IRequestHandler<UpdateWorkspaceContextCommand, Result<UpdateWorkspaceContextResponse>>
{
    public async Task<Result<UpdateWorkspaceContextResponse>> HandleAsync(
        UpdateWorkspaceContextCommand request,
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
                suggestedNextStep: "Consulta core://context/me para ver los workspaceId válidos.");
        }

        var actor = workspace.FindMemberByUserId(currentUser.UserId);
        if (actor is null)
        {
            return DomainError.Forbidden(
                "No perteneces a este espacio.",
                suggestedNextStep: "Consulta core://context/me para verificar tus espacios activos.");
        }

        var now = clock.UtcNow;
        var appliedChanges = new List<string>();

        if (request.ModuleToggles is { Count: > 0 })
        {
            if (actor.Role != MemberRole.Admin)
            {
                return DomainError.Forbidden(
                    "Solo un ADMIN puede activar o desactivar módulos del espacio.",
                    currentContext: $"ActorAlias={actor.Alias}, ActorRole={actor.Role}",
                    suggestedNextStep: "Pide a un ADMIN que configure los módulos.");
            }

            foreach (var toggle in request.ModuleToggles)
            {
                var normalized = ModuleNames.Normalize(toggle.ModuleName);
                var result = workspace.SetModuleEnabled(normalized, toggle.IsEnabled, now);
                if (result.IsFailure)
                {
                    return result.Error;
                }

                appliedChanges.Add($"Módulo {normalized}: {(toggle.IsEnabled ? "ACTIVADO" : "DESACTIVADO")}");

                outboxWriter.Enqueue(new ModuleToggledIntegrationEvent(
                    Guid.NewGuid(),
                    now,
                    workspace.Id,
                    normalized,
                    toggle.IsEnabled,
                    Activity.Current?.Id));
            }
        }

        if (request.NotesToAdd is { Count: > 0 })
        {
            foreach (var item in request.NotesToAdd)
            {
                var addResult = workspace.AddNote(item.Content, item.MemberId, currentUser.UserId, now);
                if (addResult.IsFailure)
                {
                    return addResult.Error;
                }

                var note = addResult.Value;
                var scope = note.MemberId.HasValue
                    ? $"miembro {workspace.FindMemberById(note.MemberId.Value)?.Alias ?? note.MemberId.Value.ToString()}"
                    : "espacio";
                appliedChanges.Add($"+ Nota ({scope}): \"{note.Content}\"");
            }
        }

        if (request.NoteIdsToRemove is { Count: > 0 })
        {
            foreach (var noteId in request.NoteIdsToRemove)
            {
                var removeResult = workspace.RemoveNote(noteId);
                if (removeResult.IsFailure)
                {
                    return removeResult.Error;
                }

                appliedChanges.Add($"- Nota eliminada: \"{removeResult.Value.Content}\"");
            }
        }

        var enabledModules = workspace.Modules
            .Where(m => m.IsEnabled)
            .Select(m => m.ModuleName)
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToArray();

        var notesDto = workspace.Notes
            .OrderBy(n => n.CreatedAtUtc)
            .Select(n => new WorkspaceNoteDto(
                n.Id,
                n.MemberId,
                n.MemberId.HasValue ? workspace.FindMemberById(n.MemberId.Value)?.Alias : null,
                n.Content,
                n.CreatedAtUtc))
            .ToArray();

        return new UpdateWorkspaceContextResponse(
            workspace.Id,
            workspace.Name,
            enabledModules,
            appliedChanges,
            notesDto);
    }
}
