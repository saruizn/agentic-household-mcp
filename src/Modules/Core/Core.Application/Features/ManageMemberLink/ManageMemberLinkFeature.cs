using System.Diagnostics;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Core.Application.Abstractions;
using Core.Domain;
using FluentValidation;

namespace Core.Application.Features.ManageMemberLink;

public static class MemberLinkActions
{
    public const string GenerateInvite = "GENERATE_INVITE";
    public const string ClaimInvite = "CLAIM_INVITE";
}

public sealed record ManageMemberLinkCommand(
    Guid IdempotencyKey,
    string Action,
    Guid? WorkspaceId = null,
    Guid? MemberId = null,
    string? InviteCode = null,
    int? ExpiresInHours = null)
    : ICommand<Result<ManageMemberLinkResponse>>, IIdempotentCommand;

public sealed record ManageMemberLinkResponse(
    string Action,
    Guid WorkspaceId,
    string WorkspaceName,
    Guid MemberId,
    string MemberAlias,
    string MemberStatus,
    string? InviteCode,
    DateTimeOffset? ExpiresAtUtc);

public sealed class ManageMemberLinkValidator : AbstractValidator<ManageMemberLinkCommand>
{
    public ManageMemberLinkValidator()
    {
        RuleFor(x => x.Action)
            .NotEmpty()
            .Must(a => string.Equals(a.Trim(), MemberLinkActions.GenerateInvite, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(a.Trim(), MemberLinkActions.ClaimInvite, StringComparison.OrdinalIgnoreCase))
            .WithMessage("Acción no válida. Usa GENERATE_INVITE o CLAIM_INVITE.");
    }
}

public sealed class ManageMemberLinkHandler(
    IWorkspaceRepository repository,
    IInviteCodeGenerator codeGenerator,
    ICurrentUser currentUser,
    IClock clock,
    IOutboxWriter outboxWriter)
    : IRequestHandler<ManageMemberLinkCommand, Result<ManageMemberLinkResponse>>
{
    public async Task<Result<ManageMemberLinkResponse>> HandleAsync(
        ManageMemberLinkCommand request,
        CancellationToken cancellationToken = default)
    {
        if (!currentUser.IsAuthenticated)
        {
            return DomainError.Unauthorized();
        }

        var now = clock.UtcNow;
        var action = request.Action.Trim().ToUpperInvariant();

        if (action == MemberLinkActions.GenerateInvite)
        {
            if (!request.WorkspaceId.HasValue || !request.MemberId.HasValue)
            {
                return DomainError.Validation(
                    "GENERATE_INVITE requiere workspaceId y memberId.",
                    suggestedNextStep: "Consulta core://workspaces/{workspaceId} para identificar el memberId MANAGED a invitar.");
            }

            var workspace = await repository.GetByIdAsync(request.WorkspaceId.Value, cancellationToken);
            if (workspace is null)
            {
                return DomainError.NotFound(
                    "WORKSPACE_NOT_FOUND",
                    $"No se encontró el espacio '{request.WorkspaceId}'.",
                    suggestedNextStep: "Consulta core://context/me para listar tus espacios.");
            }

            var actor = workspace.FindMemberByUserId(currentUser.UserId);
            if (actor is null || actor.Role != MemberRole.Admin)
            {
                return DomainError.Forbidden(
                    "Solo un ADMIN del espacio puede generar códigos de invitación.",
                    currentContext: $"WorkspaceId={workspace.Id}",
                    suggestedNextStep: "Pide a un ADMIN que ejecute manage_member_link con GENERATE_INVITE.");
            }

            var hours = Math.Clamp(request.ExpiresInHours ?? 72, 1, 720);
            var code = codeGenerator.GenerateCode();
            var inviteResult = workspace.GenerateInvite(
                request.MemberId.Value,
                actor.Id,
                code,
                now,
                TimeSpan.FromHours(hours));

            if (inviteResult.IsFailure)
            {
                return inviteResult.Error;
            }

            var invite = inviteResult.Value;
            var target = workspace.FindMemberById(invite.MemberId)!;

            return new ManageMemberLinkResponse(
                MemberLinkActions.GenerateInvite,
                workspace.Id,
                workspace.Name,
                target.Id,
                target.Alias,
                target.Status.ToString().ToUpperInvariant(),
                invite.Code,
                invite.ExpiresAtUtc);
        }

        if (string.IsNullOrWhiteSpace(request.InviteCode))
        {
            return DomainError.Validation(
                "CLAIM_INVITE requiere inviteCode.",
                suggestedNextStep: "Proporciona el código de invitación temporal facilitado por un ADMIN.");
        }

        var normalizedCode = request.InviteCode.Trim().ToUpperInvariant();
        var inviteWorkspace = await repository.GetByInviteCodeAsync(normalizedCode, cancellationToken);
        if (inviteWorkspace is null)
        {
            return DomainError.NotFound(
                "INVITE_NOT_FOUND",
                $"No existe ninguna invitación con el código '{normalizedCode}'.",
                suggestedNextStep: "Verifica el código o solicita al ADMIN que genere uno nuevo.");
        }

        var claimResult = inviteWorkspace.ClaimInvite(normalizedCode, currentUser.UserId, now);
        if (claimResult.IsFailure)
        {
            return claimResult.Error;
        }

        var linkedMember = claimResult.Value;

        outboxWriter.Enqueue(new MemberLinkedIntegrationEvent(
            Guid.NewGuid(),
            now,
            inviteWorkspace.Id,
            linkedMember.Id,
            linkedMember.Alias,
            currentUser.UserId,
            Activity.Current?.Id));

        return new ManageMemberLinkResponse(
            MemberLinkActions.ClaimInvite,
            inviteWorkspace.Id,
            inviteWorkspace.Name,
            linkedMember.Id,
            linkedMember.Alias,
            linkedMember.Status.ToString().ToUpperInvariant(),
            normalizedCode,
            null);
    }
}
