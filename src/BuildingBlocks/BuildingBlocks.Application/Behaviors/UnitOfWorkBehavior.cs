using BuildingBlocks.Application.Abstractions;

namespace BuildingBlocks.Application.Behaviors;

public sealed class UnitOfWorkBehavior<TRequest, TResponse>(
    IUnitOfWork? unitOfWork = null)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly bool IsCommand = typeof(TRequest)
        .GetInterfaces()
        .Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommand<>));

    public Task<TResponse> HandleAsync(
        TRequest request,
        PipelineNext<TResponse> nextStep,
        CancellationToken cancellationToken = default)
    {
        if (!IsCommand || unitOfWork is null)
        {
            return nextStep();
        }

        return unitOfWork.ExecuteInTransactionAsync(_ => nextStep(), cancellationToken);
    }
}
