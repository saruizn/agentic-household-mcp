using System.Reflection;
using BuildingBlocks.Domain;

namespace BuildingBlocks.Application.Behaviors;

internal static class ResultResponseFactory
{
    public static TResponse CreateFailure<TResponse>(DomainError error)
    {
        var responseType = typeof(TResponse);
        if (responseType == typeof(Result))
        {
            return (TResponse)(object)Result.Failure(error);
        }

        if (responseType.IsGenericType && responseType.GetGenericTypeDefinition() == typeof(Result<>))
        {
            var valueType = responseType.GetGenericArguments()[0];
            var failureMethod = typeof(Result)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == nameof(Result.Failure) && m.IsGenericMethodDefinition)
                .MakeGenericMethod(valueType);

            return (TResponse)failureMethod.Invoke(null, [error])!;
        }

        throw new InvalidOperationException($"El tipo de respuesta '{responseType.Name}' no hereda de Result.");
    }

    public static TResponse CreateSuccess<TResponse>(object? value)
    {
        var responseType = typeof(TResponse);
        if (responseType == typeof(Result))
        {
            return (TResponse)(object)Result.Success();
        }

        if (responseType.IsGenericType && responseType.GetGenericTypeDefinition() == typeof(Result<>))
        {
            var valueType = responseType.GetGenericArguments()[0];
            var successMethod = typeof(Result)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == nameof(Result.Success) && m.IsGenericMethodDefinition)
                .MakeGenericMethod(valueType);

            return (TResponse)successMethod.Invoke(null, [value])!;
        }

        return (TResponse)value!;
    }
}
