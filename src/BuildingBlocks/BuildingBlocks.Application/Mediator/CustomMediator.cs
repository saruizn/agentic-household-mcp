using System.Collections.Concurrent;
using BuildingBlocks.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingBlocks.Application.Mediator;

public sealed class CustomMediator(IServiceProvider serviceProvider) : ISender
{
    private static readonly ConcurrentDictionary<(Type RequestType, Type ResponseType), RequestHandlerWrapper> WrapperCache = new();

    public Task<TResponse> SendAsync<TResponse>(
        IRequest<TResponse> request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var wrapper = (RequestHandlerWrapper<TResponse>)WrapperCache.GetOrAdd(
            (request.GetType(), typeof(TResponse)),
            static key =>
            {
                var wrapperType = typeof(RequestHandlerWrapperImpl<,>).MakeGenericType(key.RequestType, key.ResponseType);
                return (RequestHandlerWrapper)Activator.CreateInstance(wrapperType)!;
            });

        return wrapper.HandleAsync(request, serviceProvider, cancellationToken);
    }

    private abstract class RequestHandlerWrapper;

    private abstract class RequestHandlerWrapper<TResponse> : RequestHandlerWrapper
    {
        public abstract Task<TResponse> HandleAsync(
            IRequest<TResponse> request,
            IServiceProvider serviceProvider,
            CancellationToken cancellationToken);
    }

    private sealed class RequestHandlerWrapperImpl<TRequest, TResponse> : RequestHandlerWrapper<TResponse>
        where TRequest : IRequest<TResponse>
    {
        public override Task<TResponse> HandleAsync(
            IRequest<TResponse> request,
            IServiceProvider serviceProvider,
            CancellationToken cancellationToken)
        {
            var handler = serviceProvider.GetRequiredService<IRequestHandler<TRequest, TResponse>>();
            var behaviors = serviceProvider.GetServices<IPipelineBehavior<TRequest, TResponse>>().ToArray();

            PipelineNext<TResponse> pipeline = () =>
                handler.HandleAsync((TRequest)request, cancellationToken);

            for (var i = behaviors.Length - 1; i >= 0; i--)
            {
                var behavior = behaviors[i];
                var next = pipeline;
                pipeline = () => behavior.HandleAsync((TRequest)request, next, cancellationToken);
            }

            return pipeline();
        }
    }
}
