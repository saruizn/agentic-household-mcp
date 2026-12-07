namespace BuildingBlocks.Contracts;

public sealed record InitialMemberSnapshot(
    Guid MemberId,
    string Alias,
    string Role,
    string Status,
    string? UserId);

public sealed record WorkspaceCreatedIntegrationEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    string WorkspaceName,
    string TimeZone,
    IReadOnlyCollection<string> EnabledModules,
    IReadOnlyCollection<InitialMemberSnapshot> InitialMembers,
    string? TraceParent = null) : IntegrationEventBase(EventId, OccurredAtUtc, WorkspaceId, TraceParent);

public sealed record ModuleToggledIntegrationEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    string ModuleName,
    bool IsEnabled,
    string? TraceParent = null) : IntegrationEventBase(EventId, OccurredAtUtc, WorkspaceId, TraceParent);

public sealed record MemberAddedIntegrationEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    Guid MemberId,
    string Alias,
    string Role,
    string Status,
    string? UserId,
    string? TraceParent = null) : IntegrationEventBase(EventId, OccurredAtUtc, WorkspaceId, TraceParent);

public sealed record MemberUpdatedIntegrationEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    Guid MemberId,
    string Alias,
    string Role,
    string Status,
    string? UserId,
    string? TraceParent = null) : IntegrationEventBase(EventId, OccurredAtUtc, WorkspaceId, TraceParent);

public sealed record MemberLinkedIntegrationEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    Guid MemberId,
    string Alias,
    string UserId,
    string? TraceParent = null) : IntegrationEventBase(EventId, OccurredAtUtc, WorkspaceId, TraceParent);

public sealed record MemberArchivedIntegrationEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    Guid MemberId,
    string Alias,
    bool HardDeleted,
    string? TraceParent = null) : IntegrationEventBase(EventId, OccurredAtUtc, WorkspaceId, TraceParent);
