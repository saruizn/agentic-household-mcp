namespace Pantry.Domain;

public sealed class PantryWorkspaceProjection
{
    public Guid WorkspaceId { get; private set; }
    public bool IsPantryEnabled { get; private set; }
    public bool IsFinanceEnabled { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }
    public DateTimeOffset LastPantryToggleOccurredAtUtc { get; private set; }
    public DateTimeOffset LastFinanceToggleOccurredAtUtc { get; private set; }

    private PantryWorkspaceProjection()
    {
    }

    public static PantryWorkspaceProjection Create(
        Guid workspaceId,
        bool isPantryEnabled,
        bool isFinanceEnabled,
        DateTimeOffset pantryOccurredAtUtc,
        DateTimeOffset now,
        DateTimeOffset? financeOccurredAtUtc = null) =>
        new()
        {
            WorkspaceId = workspaceId,
            IsPantryEnabled = isPantryEnabled,
            IsFinanceEnabled = isFinanceEnabled,
            UpdatedAtUtc = now,
            LastPantryToggleOccurredAtUtc = pantryOccurredAtUtc,
            LastFinanceToggleOccurredAtUtc = financeOccurredAtUtc ?? pantryOccurredAtUtc,
        };

    public void ApplyPantryModuleState(bool isEnabled, DateTimeOffset occurredAtUtc, DateTimeOffset now)
    {
        if (occurredAtUtc < LastPantryToggleOccurredAtUtc)
        {
            return;
        }

        IsPantryEnabled = isEnabled;
        LastPantryToggleOccurredAtUtc = occurredAtUtc;
        UpdatedAtUtc = now;
    }

    public void ApplyFinanceModuleState(bool isEnabled, DateTimeOffset occurredAtUtc, DateTimeOffset now)
    {
        if (occurredAtUtc < LastFinanceToggleOccurredAtUtc)
        {
            return;
        }

        IsFinanceEnabled = isEnabled;
        LastFinanceToggleOccurredAtUtc = occurredAtUtc;
        UpdatedAtUtc = now;
    }
}

public sealed class PantryMemberProjection
{
    public Guid Id { get; private set; }
    public Guid WorkspaceId { get; private set; }
    public string? UserId { get; private set; }
    public string Alias { get; private set; } = string.Empty;
    public string Role { get; private set; } = "MEMBER";
    public bool IsArchived { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }
    public DateTimeOffset LastEventOccurredAtUtc { get; private set; }

    private PantryMemberProjection()
    {
    }

    public static PantryMemberProjection Create(
        Guid id,
        Guid workspaceId,
        string? userId,
        string alias,
        string role,
        bool isArchived,
        DateTimeOffset occurredAtUtc,
        DateTimeOffset now) =>
        new()
        {
            Id = id,
            WorkspaceId = workspaceId,
            UserId = string.IsNullOrWhiteSpace(userId) ? null : userId.Trim(),
            Alias = alias.Trim(),
            Role = string.IsNullOrWhiteSpace(role) ? "MEMBER" : role.Trim().ToUpperInvariant(),
            IsArchived = isArchived,
            UpdatedAtUtc = now,
            LastEventOccurredAtUtc = occurredAtUtc,
        };

    public void ApplySnapshot(
        string? userId,
        string? alias,
        string? role,
        bool? isArchived,
        DateTimeOffset occurredAtUtc,
        DateTimeOffset now)
    {
        if (occurredAtUtc < LastEventOccurredAtUtc)
        {
            return;
        }

        if (userId is not null)
        {
            UserId = string.IsNullOrWhiteSpace(userId) ? null : userId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(alias))
        {
            Alias = alias.Trim();
        }

        if (!string.IsNullOrWhiteSpace(role))
        {
            Role = role.Trim().ToUpperInvariant();
        }

        if (isArchived.HasValue)
        {
            IsArchived = isArchived.Value;
        }

        LastEventOccurredAtUtc = occurredAtUtc;
        UpdatedAtUtc = now;
    }
}
