using System.Diagnostics;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Core.Application.Abstractions;
using Core.Domain;
using FluentValidation;

namespace Core.Application.Features.CreateWorkspace;

public sealed record CreateWorkspaceCommand(
    Guid IdempotencyKey,
    string Name,
    string? TimeZone,
    string? CreatorAlias,
    IReadOnlyCollection<string>? InitialModules,
    IReadOnlyCollection<string>? InitialMemberAliases)
    : ICommand<Result<CreateWorkspaceResponse>>, IIdempotentCommand
{
    public Guid? WorkspaceId => null;
}

public sealed record MemberSummaryDto(
    Guid MemberId,
    string Alias,
    string Role,
    string Status,
    string? UserId);

public sealed record CreateWorkspaceResponse(
    Guid WorkspaceId,
    string Name,
    string TimeZone,
    IReadOnlyCollection<string> EnabledModules,
    IReadOnlyCollection<MemberSummaryDto> Members);

public sealed class CreateWorkspaceValidator : AbstractValidator<CreateWorkspaceCommand>
{
    public CreateWorkspaceValidator()
    {
        RuleFor(x => x.Name)
            .NotEmpty()
            .MaximumLength(120);

        RuleFor(x => x.TimeZone)
            .MaximumLength(64)
            .When(x => !string.IsNullOrWhiteSpace(x.TimeZone));

        RuleForEach(x => x.InitialModules)
            .Must(m => ModuleNames.All.Contains(ModuleNames.Normalize(m)))
            .WithMessage("Módulo no reconocido. Módulos soportados: CORE, FINANCE, PANTRY.")
            .When(x => x.InitialModules is not null);
    }
}

public sealed class CreateWorkspaceHandler(
    IWorkspaceRepository repository,
    ICurrentUser currentUser,
    IClock clock,
    IOutboxWriter outboxWriter)
    : IRequestHandler<CreateWorkspaceCommand, Result<CreateWorkspaceResponse>>
{
    public Task<Result<CreateWorkspaceResponse>> HandleAsync(
        CreateWorkspaceCommand request,
        CancellationToken cancellationToken = default)
    {
        if (!currentUser.IsAuthenticated)
        {
            return Task.FromResult(Result.Failure<CreateWorkspaceResponse>(DomainError.Unauthorized()));
        }

        var now = clock.UtcNow;
        var creatorAlias = !string.IsNullOrWhiteSpace(request.CreatorAlias)
            ? request.CreatorAlias
            : (!string.IsNullOrWhiteSpace(currentUser.DisplayName) ? currentUser.DisplayName : currentUser.UserId);

        var modules = request.InitialModules is { Count: > 0 }
            ? request.InitialModules.Select(ModuleNames.Normalize).ToArray()
            : [ModuleNames.Core, ModuleNames.Finance];

        var workspaceResult = Workspace.Create(
            request.Name,
            request.TimeZone ?? "Europe/Madrid",
            currentUser.UserId,
            creatorAlias,
            modules,
            request.InitialMemberAliases,
            now);

        if (workspaceResult.IsFailure)
        {
            return Task.FromResult(Result.Failure<CreateWorkspaceResponse>(workspaceResult.Error));
        }

        var workspace = workspaceResult.Value;
        repository.Add(workspace);

        var enabledModules = workspace.Modules
            .Where(m => m.IsEnabled)
            .Select(m => m.ModuleName)
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToArray();

        var membersDto = workspace.Members
            .Select(m => new MemberSummaryDto(
                m.Id,
                m.Alias,
                m.Role.ToString().ToUpperInvariant(),
                m.Status.ToString().ToUpperInvariant(),
                m.UserId))
            .ToArray();

        outboxWriter.Enqueue(new WorkspaceCreatedIntegrationEvent(
            Guid.NewGuid(),
            now,
            workspace.Id,
            workspace.Name,
            workspace.TimeZone,
            enabledModules,
            membersDto.Select(m => new InitialMemberSnapshot(m.MemberId, m.Alias, m.Role, m.Status, m.UserId)).ToArray(),
            Activity.Current?.Id));

        return Task.FromResult(Result.Success(new CreateWorkspaceResponse(
            workspace.Id,
            workspace.Name,
            workspace.TimeZone,
            enabledModules,
            membersDto)));
    }
}
