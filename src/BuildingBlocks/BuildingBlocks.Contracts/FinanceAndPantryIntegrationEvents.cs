namespace BuildingBlocks.Contracts;

public sealed record ExpenseRecordedIntegrationEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    Guid ExpenseId,
    string Title,
    decimal TotalAmount,
    string Currency,
    string? SourceRef,
    string? TraceParent = null) : IntegrationEventBase(EventId, OccurredAtUtc, WorkspaceId, TraceParent);

public sealed record EntryVoidedIntegrationEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    Guid EntryId,
    string EntryType,
    string Reason,
    Guid? ReplacedByEntryId,
    string? TraceParent = null) : IntegrationEventBase(EventId, OccurredAtUtc, WorkspaceId, TraceParent);

public sealed record SettlementRecordedIntegrationEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    Guid SettlementId,
    string FromAccount,
    string ToAccount,
    decimal Amount,
    string Currency,
    string? TraceParent = null) : IntegrationEventBase(EventId, OccurredAtUtc, WorkspaceId, TraceParent);

public sealed record ShoppingTripLineSnapshot(
    string Description,
    decimal Amount,
    string SplitMode,
    IReadOnlyCollection<Guid> ParticipantMemberIds);

public sealed record ShoppingTripCompletedIntegrationEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    Guid ShoppingTripId,
    string Title,
    string PayerAccount,
    decimal TotalAmount,
    IReadOnlyCollection<ShoppingTripLineSnapshot> Lines,
    string? TraceParent = null) : IntegrationEventBase(EventId, OccurredAtUtc, WorkspaceId, TraceParent);
