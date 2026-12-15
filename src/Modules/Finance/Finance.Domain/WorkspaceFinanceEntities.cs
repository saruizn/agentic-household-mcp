using BuildingBlocks.Domain;

namespace Finance.Domain;

public sealed class FinanceWorkspaceConfig : Entity<Guid>
{
    private readonly List<DefaultSplitWeight> _defaultWeights = [];

    private FinanceWorkspaceConfig()
    {
    }

    public FinanceWorkspaceConfig(
        Guid workspaceId,
        string workspaceName,
        string currency,
        bool isModuleEnabled,
        DateTimeOffset now)
        : base(workspaceId)
    {
        WorkspaceName = workspaceName.Trim();
        Currency = currency.Trim().ToUpperInvariant();
        DefaultSplitRule = DefaultSplitRuleType.Equal;
        IsModuleEnabled = isModuleEnabled;
        UpdatedAtUtc = now;
    }

    public string WorkspaceName { get; private set; } = string.Empty;
    public string Currency { get; private set; } = "EUR";
    public DefaultSplitRuleType DefaultSplitRule { get; private set; } = DefaultSplitRuleType.Equal;
    public bool IsModuleEnabled { get; private set; } = true;
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public IReadOnlyCollection<DefaultSplitWeight> DefaultWeights => _defaultWeights.AsReadOnly();

    public void SetModuleEnabled(bool isEnabled, DateTimeOffset now)
    {
        IsModuleEnabled = isEnabled;
        UpdatedAtUtc = now;
    }

    public Result<FinanceWorkspaceConfig> Configure(
        string currency,
        DefaultSplitRuleType splitRule,
        IReadOnlyDictionary<Guid, decimal>? weights,
        bool hasLedgerEntries,
        DateTimeOffset now)
    {
        var normalizedCurrency = currency.Trim().ToUpperInvariant();
        if (normalizedCurrency.Length != 3 || !normalizedCurrency.All(char.IsAsciiLetter))
        {
            return DomainError.Validation(
                $"La moneda '{currency}' no es un código ISO-4217 válido de 3 letras ASCII.",
                suggestedNextStep: "Usa un código ISO-4217 como EUR, USD o GBP.");
        }

        if (hasLedgerEntries && !string.Equals(Currency, normalizedCurrency, StringComparison.Ordinal))
        {
            return DomainError.Conflict(
                "CURRENCY_CHANGE_FORBIDDEN",
                $"No se puede cambiar la moneda de '{Currency}' a '{normalizedCurrency}' porque ya existen movimientos en el libro mayor.",
                currentContext: $"CurrentCurrency={Currency}, RequestedCurrency={normalizedCurrency}",
                suggestedNextStep: "Mantén la moneda actual o crea un nuevo espacio para operar en otra divisa.");
        }

        if (splitRule == DefaultSplitRuleType.Weights)
        {
            if (weights is null || weights.Count == 0 || weights.Values.All(v => v <= 0m))
            {
                return DomainError.Validation(
                    "Cuando defaultSplitRule es WEIGHTS debes indicar al menos un miembro con peso positivo.",
                    suggestedNextStep: "Proporciona un mapa de pesos por memberId (ej. 60 y 40).");
            }

            if (weights.Values.Any(v => v < 0m))
            {
                return DomainError.Validation(
                    "Los pesos de reparto no pueden ser negativos.",
                    suggestedNextStep: "Usa pesos mayores o iguales a 0.");
            }
        }

        Currency = normalizedCurrency;
        DefaultSplitRule = splitRule;
        UpdatedAtUtc = now;

        _defaultWeights.Clear();
        if (splitRule == DefaultSplitRuleType.Weights && weights is not null)
        {
            foreach (var kv in weights.Where(w => w.Value > 0m))
            {
                _defaultWeights.Add(new DefaultSplitWeight(Id, kv.Key, kv.Value));
            }
        }

        return this;
    }

    public IReadOnlyDictionary<Guid, decimal> GetWeightsMap() =>
        _defaultWeights.ToDictionary(x => x.MemberId, x => x.Weight);
}

public sealed class DefaultSplitWeight : Entity<Guid>
{
    private DefaultSplitWeight()
    {
    }

    internal DefaultSplitWeight(Guid workspaceId, Guid memberId, decimal weight)
        : base(Guid.NewGuid())
    {
        WorkspaceId = workspaceId;
        MemberId = memberId;
        Weight = weight;
    }

    public Guid WorkspaceId { get; private set; }
    public Guid MemberId { get; private set; }
    public decimal Weight { get; private set; }
}

public sealed class WorkspaceMemberProjection : Entity<Guid>
{
    private WorkspaceMemberProjection()
    {
    }

    public WorkspaceMemberProjection(
        Guid memberId,
        Guid workspaceId,
        string alias,
        string role,
        string status,
        string? userId)
        : base(memberId)
    {
        WorkspaceId = workspaceId;
        Alias = alias.Trim();
        Role = role.Trim().ToUpperInvariant();
        Status = status.Trim().ToUpperInvariant();
        UserId = userId;
    }

    public Guid WorkspaceId { get; private set; }
    public string Alias { get; private set; } = string.Empty;
    public string Role { get; private set; } = "MEMBER";
    public string Status { get; private set; } = "MANAGED";
    public string? UserId { get; private set; }

    public bool IsArchived => string.Equals(Status, "ARCHIVED", StringComparison.OrdinalIgnoreCase);
    public bool IsLinked => string.Equals(Status, "LINKED", StringComparison.OrdinalIgnoreCase);

    public void Update(string alias, string role, string status, string? userId)
    {
        Alias = alias.Trim();
        Role = role.Trim().ToUpperInvariant();
        Status = status.Trim().ToUpperInvariant();
        UserId = userId;
    }

    public void Link(string userId)
    {
        UserId = userId;
        Status = "LINKED";
    }

    public void MarkArchived()
    {
        Status = "ARCHIVED";
        UserId = null;
    }
}
