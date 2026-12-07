using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using FluentValidation;

namespace BuildingBlocks.Application.Behaviors;

public sealed class ValidationBehavior<TRequest, TResponse>(
    IEnumerable<IValidator<TRequest>> validators)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(
        TRequest request,
        PipelineNext<TResponse> nextStep,
        CancellationToken cancellationToken = default)
    {
        var validatorList = validators as IValidator<TRequest>[] ?? [.. validators];
        if (validatorList.Length == 0)
        {
            return await nextStep();
        }

        var context = new ValidationContext<TRequest>(request);
        var results = await Task.WhenAll(validatorList.Select(v => v.ValidateAsync(context, cancellationToken)));
        var failures = results
            .SelectMany(r => r.Errors)
            .Where(f => f is not null)
            .ToList();

        if (failures.Count == 0)
        {
            return await nextStep();
        }

        var summary = string.Join("; ", failures.Select(f => $"{f.PropertyName}: {f.ErrorMessage}"));
        var error = DomainError.Validation(
            summary,
            currentContext: $"Request={typeof(TRequest).Name}, Errores={failures.Count}",
            suggestedNextStep: "Corrige los campos indicados en los errores de validación y vuelve a invocar la operación con una idempotencyKey válida.");

        return ResultResponseFactory.CreateFailure<TResponse>(error);
    }
}
