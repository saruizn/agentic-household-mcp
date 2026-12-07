namespace BuildingBlocks.Application.Abstractions;

public interface IRequest<out TResponse>
{
}

public interface ICommand<out TResponse> : IRequest<TResponse>
{
}

public interface IQuery<out TResponse> : IRequest<TResponse>
{
}

public interface IIdempotentCommand
{
    Guid IdempotencyKey { get; }
    Guid? WorkspaceId { get; }
}

public interface IRequestHandler<in TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    Task<TResponse> HandleAsync(TRequest request, CancellationToken cancellationToken = default);
}

public delegate Task<TResponse> PipelineNext<TResponse>();

public interface IPipelineBehavior<in TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    Task<TResponse> HandleAsync(
        TRequest request,
        PipelineNext<TResponse> nextStep,
        CancellationToken cancellationToken = default);
}

public interface ISender
{
    Task<TResponse> SendAsync<TResponse>(
        IRequest<TResponse> request,
        CancellationToken cancellationToken = default);
}
