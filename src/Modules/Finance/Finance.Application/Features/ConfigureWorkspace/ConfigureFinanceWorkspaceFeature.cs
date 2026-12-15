using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using Finance.Application.Abstractions;
using Finance.Application.Common;
using Finance.Domain;
using FluentValidation;

namespace Finance.Application.Features.ConfigureWorkspace;

public sealed record MemberWeightItem(Guid MemberId, decimal Weight);

public sealed record ConfigureFinanceWorkspaceCommand(
    Guid IdempotencyKey,
    Guid WorkspaceId,
    string Currency,
    string DefaultSplitRule,
    IReadOnlyCollection<MemberWeightItem>? DefaultWeights = null)
    : ICommand<Result<ConfigureFinanceWorkspaceResponse>>, IIdempotentCommand
{
    Guid? IIdempotentCommand.WorkspaceId => WorkspaceId;
}

public sealed record SampleSplitAllocationDto(Guid MemberId, string Alias, decimal AmountFor100);

public sealed record ConfigureFinanceWorkspaceResponse(
    Guid WorkspaceId,
    string WorkspaceName,
    string PreviousCurrency,
    string Currency,
    string PreviousSplitRule,
    string DefaultSplitRule,
    IReadOnlyCollection<SampleSplitAllocationDto> Sample100Breakdown,
    IReadOnlyCollection<string> Warnings);

public sealed class ConfigureFinanceWorkspaceValidator : AbstractValidator<ConfigureFinanceWorkspaceCommand>
{
    public ConfigureFinanceWorkspaceValidator()
    {
        RuleFor(x => x.WorkspaceId).NotEmpty();
        RuleFor(x => x.Currency)
            .NotEmpty()
            .Must(IsValidIso4217Currency)
            .WithMessage("currency debe ser un código ISO-4217 de 3 letras ASCII (por ejemplo EUR, USD, GBP).");
        RuleFor(x => x.DefaultSplitRule)
            .NotEmpty()
            .Must(IsValidSplitRuleType)
            .WithMessage("defaultSplitRule debe ser EQUAL o WEIGHTS.");
        When(x => x.DefaultWeights is not null, () =>
        {
            RuleForEach(x => x.DefaultWeights!).ChildRules(weight =>
            {
                weight.RuleFor(w => w.Weight)
                    .GreaterThan(0m)
                    .LessThanOrEqualTo(1_000_000m);
            });
        });
    }

    private static bool IsValidSplitRuleType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        return !int.TryParse(trimmed, out _) &&
               Enum.TryParse<DefaultSplitRuleType>(trimmed, ignoreCase: true, out var parsed) &&
               Enum.IsDefined(parsed);
    }

    private static bool IsValidIso4217Currency(string? currency)
    {
        if (string.IsNullOrWhiteSpace(currency))
        {
            return false;
        }

        var trimmed = currency.Trim();
        return trimmed.Length == 3 && trimmed.All(char.IsAsciiLetter);
    }
}

public sealed class ConfigureFinanceWorkspaceHandler(
    IFinanceRepository repository,
    ICurrentUser currentUser,
    IClock clock)
    : IRequestHandler<ConfigureFinanceWorkspaceCommand, Result<ConfigureFinanceWorkspaceResponse>>
{
    public async Task<Result<ConfigureFinanceWorkspaceResponse>> HandleAsync(
        ConfigureFinanceWorkspaceCommand request,
        CancellationToken cancellationToken = default)
    {
        var accessResult = await FinanceAccessGuard.ValidateAccessAsync(
            repository,
            currentUser,
            request.WorkspaceId,
            cancellationToken);

        if (accessResult.IsFailure)
        {
            return accessResult.Error;
        }

        var access = accessResult.Value;
        var membersById = access.Members.ToDictionary(m => m.Id);
        var activeMembers = access.Members.Where(m => !m.IsArchived).ToList();
        var ruleType = Enum.Parse<DefaultSplitRuleType>(request.DefaultSplitRule.Trim(), ignoreCase: true);

        Dictionary<Guid, decimal>? weightMap = null;
        var warnings = new List<string>();

        if (ruleType == DefaultSplitRuleType.Weights)
        {
            weightMap = [];
            foreach (var item in request.DefaultWeights ?? [])
            {
                if (!membersById.TryGetValue(item.MemberId, out var member))
                {
                    return DomainError.NotFound(
                        "MEMBER_NOT_FOUND",
                        $"El miembro '{item.MemberId}' no existe en el espacio.",
                        suggestedNextStep: $"Consulta core://workspaces/{request.WorkspaceId} para obtener los memberId válidos.");
                }

                if (member.IsArchived)
                {
                    return DomainError.Conflict(
                        "ARCHIVED_MEMBER_NOT_ALLOWED",
                        $"El miembro archivado '{member.Alias}' no puede tener peso en la regla por defecto.",
                        suggestedNextStep: "Incluye únicamente miembros activos (LINKED o MANAGED).");
                }

                weightMap[item.MemberId] = item.Weight;
            }

            var unweightedActive = activeMembers
                .Where(m => !weightMap.TryGetValue(m.Id, out var w) || w <= 0m)
                .Select(m => m.Alias)
                .ToList();

            if (unweightedActive.Count > 0)
            {
                warnings.Add(
                    $"Miembros activos con peso 0 en el reparto por defecto: {string.Join(", ", unweightedActive)}.");
            }
        }

        var prevCurrency = access.Config.Currency;
        var prevRule = access.Config.DefaultSplitRule.ToString().ToUpperInvariant();
        var hasLedgerEntries = await repository.HasLedgerEntriesAsync(request.WorkspaceId, cancellationToken);

        var configResult = access.Config.Configure(
            request.Currency,
            ruleType,
            weightMap,
            hasLedgerEntries,
            clock.UtcNow);

        if (configResult.IsFailure)
        {
            return configResult.Error;
        }

        var sampleSplit = SplitCalculator.Calculate(
            10_000,
            LineSplitMode.Default,
            [],
            access.Config.DefaultSplitRule,
            access.Config.GetWeightsMap(),
            activeMembers.Select(m => m.Id).ToArray());

        var sampleBreakdown = sampleSplit.IsSuccess
            ? sampleSplit.Value.Select(s => new SampleSplitAllocationDto(
                s.MemberId,
                membersById.TryGetValue(s.MemberId, out var m) ? m.Alias : s.MemberId.ToString(),
                MoneyMath.FromCents(s.AmountCents))).ToArray()
            : [];

        return new ConfigureFinanceWorkspaceResponse(
            access.Config.Id,
            access.Config.WorkspaceName,
            prevCurrency,
            access.Config.Currency,
            prevRule,
            access.Config.DefaultSplitRule.ToString().ToUpperInvariant(),
            sampleBreakdown,
            warnings);
    }
}
