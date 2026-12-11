using BuildingBlocks.Contracts;

namespace BuildingBlocks.Application.Abstractions;

public interface ICurrentUser
{
    bool IsAuthenticated { get; }
    string UserId { get; }
    string? Email { get; }
    string? DisplayName { get; }
}

public interface IUnitOfWork
{
    Task<TResponse> ExecuteInTransactionAsync<TResponse>(
        Func<CancellationToken, Task<TResponse>> action,
        CancellationToken cancellationToken = default);

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

public interface IIdempotencyStore
{
    Task<string?> TryGetResponseJsonAsync(
        Guid idempotencyKey,
        string requestName,
        string actorUserId,
        Guid? workspaceId,
        CancellationToken cancellationToken = default);

    Task SaveResponseJsonAsync(
        Guid idempotencyKey,
        string requestName,
        string actorUserId,
        Guid? workspaceId,
        string responseJson,
        CancellationToken cancellationToken = default);
}

public interface IOutboxWriter
{
    void Enqueue(IIntegrationEvent integrationEvent);
}

public interface IIntegrationEventConsumer<in TEvent>
    where TEvent : IIntegrationEvent
{
    Task HandleAsync(TEvent integrationEvent, CancellationToken cancellationToken = default);
}
