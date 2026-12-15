using BuildingBlocks.Domain;

namespace Core.Domain;

public sealed class WorkspaceModule : Entity<Guid>
{
    private WorkspaceModule()
    {
    }

    internal WorkspaceModule(Guid workspaceId, string moduleName, bool isEnabled, DateTimeOffset updatedAtUtc)
        : base(Guid.NewGuid())
    {
        WorkspaceId = workspaceId;
        ModuleName = moduleName.Trim().ToUpperInvariant();
        IsEnabled = isEnabled;
        UpdatedAtUtc = updatedAtUtc;
    }

    public Guid WorkspaceId { get; private set; }
    public string ModuleName { get; private set; } = string.Empty;
    public bool IsEnabled { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    internal void SetEnabled(bool isEnabled, DateTimeOffset now)
    {
        IsEnabled = isEnabled;
        UpdatedAtUtc = now;
    }
}

public sealed class WorkspaceMember : Entity<Guid>
{
    private WorkspaceMember()
    {
    }

    internal WorkspaceMember(
        Guid id,
        Guid workspaceId,
        string alias,
        MemberRole role,
        MemberStatus status,
        string? userId,
        DateTimeOffset createdAtUtc)
        : base(id)
    {
        WorkspaceId = workspaceId;
        Alias = alias.Trim();
        NormalizedAlias = AliasNormalizer.Normalize(alias);
        Role = role;
        Status = status;
        UserId = userId;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid WorkspaceId { get; private set; }
    public string Alias { get; private set; } = string.Empty;
    public string NormalizedAlias { get; private set; } = string.Empty;
    public MemberRole Role { get; private set; }
    public MemberStatus Status { get; private set; }
    public string? UserId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? ArchivedAtUtc { get; private set; }

    public bool IsActive => Status != MemberStatus.Archived;

    internal void UpdateDetails(string alias, MemberRole? role)
    {
        Alias = alias.Trim();
        NormalizedAlias = AliasNormalizer.Normalize(alias);
        if (role.HasValue)
        {
            Role = role.Value;
        }
    }

    internal void SetRole(MemberRole role) => Role = role;

    internal void LinkToUser(string userId)
    {
        UserId = userId;
        Status = MemberStatus.Linked;
    }

    internal void UnlinkUser()
    {
        UserId = null;
        Status = MemberStatus.Managed;
    }

    internal void Archive(DateTimeOffset now)
    {
        Status = MemberStatus.Archived;
        UserId = null;
        ArchivedAtUtc = now;
    }
}

public sealed class WorkspaceNote : Entity<Guid>
{
    private WorkspaceNote()
    {
    }

    internal WorkspaceNote(
        Guid workspaceId,
        Guid? memberId,
        string content,
        string createdByUserId,
        DateTimeOffset createdAtUtc)
        : base(Guid.NewGuid())
    {
        WorkspaceId = workspaceId;
        MemberId = memberId;
        Content = content.Trim();
        CreatedByUserId = createdByUserId;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid WorkspaceId { get; private set; }
    public Guid? MemberId { get; private set; }
    public string Content { get; private set; } = string.Empty;
    public string CreatedByUserId { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; private set; }
}

public sealed class MemberInvite : Entity<Guid>
{
    private MemberInvite()
    {
    }

    internal MemberInvite(
        Guid workspaceId,
        Guid memberId,
        string code,
        Guid createdByMemberId,
        DateTimeOffset createdAtUtc,
        DateTimeOffset expiresAtUtc)
        : base(Guid.NewGuid())
    {
        WorkspaceId = workspaceId;
        MemberId = memberId;
        Code = code.Trim().ToUpperInvariant();
        CreatedByMemberId = createdByMemberId;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid WorkspaceId { get; private set; }
    public Guid MemberId { get; private set; }
    public string Code { get; private set; } = string.Empty;
    public Guid CreatedByMemberId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset ExpiresAtUtc { get; private set; }
    public DateTimeOffset? ClaimedAtUtc { get; private set; }
    public string? ClaimedByUserId { get; private set; }

    public bool IsClaimed => ClaimedAtUtc.HasValue;

    internal void MarkClaimed(string userId, DateTimeOffset now)
    {
        ClaimedByUserId = userId;
        ClaimedAtUtc = now;
    }

    internal void Revoke()
    {
        if (!IsClaimed)
        {
            ExpiresAtUtc = DateTimeOffset.UnixEpoch;
        }
    }
}
