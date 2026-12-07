namespace BuildingBlocks.Contracts;

public interface IIntegrationEvent
{
    Guid EventId { get; }
    DateTimeOffset OccurredAtUtc { get; }
    Guid WorkspaceId { get; }
    string? TraceParent { get; }
}

public abstract record IntegrationEventBase(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid WorkspaceId,
    string? TraceParent = null) : IIntegrationEvent;
