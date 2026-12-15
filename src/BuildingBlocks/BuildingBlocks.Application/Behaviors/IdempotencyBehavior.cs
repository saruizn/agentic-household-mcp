using System.Text.Json;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Application.Behaviors;

public sealed class IdempotencyBehavior<TRequest, TResponse>(
    ILogger<IdempotencyBehavior<TRequest, TResponse>> logger,
    IIdempotencyStore? idempotencyStore = null,
    ICurrentUser? currentUser = null,
    IUnitOfWork? unitOfWork = null)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public async Task<TResponse> HandleAsync(
        TRequest request,
        PipelineNext<TResponse> nextStep,
        CancellationToken cancellationToken = default)
    {
        if (request is not IIdempotentCommand idempotent)
        {
            return await nextStep();
        }

        if (idempotent.IdempotencyKey == Guid.Empty)
        {
            var error = DomainError.Validation(
                "El campo idempotencyKey debe ser un UUID no vacío.",
                currentContext: $"Request={typeof(TRequest).Name}",
                suggestedNextStep: "Genera un UUID v4 único por intención de escritura y reintenta la operación.");

            return ResultResponseFactory.CreateFailure<TResponse>(error);
        }

        if (idempotencyStore is null)
        {
            return await nextStep();
        }

        var requestName = typeof(TRequest).Name;
        var actorUserId = currentUser?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(currentUser.UserId)
            ? currentUser.UserId
            : "anonymous";

        var cachedJson = await idempotencyStore.TryGetResponseJsonAsync(
            idempotent.IdempotencyKey,
            requestName,
            actorUserId,
            idempotent.WorkspaceId,
            cancellationToken);

        if (cachedJson is not null)
        {
            LogIdempotencyHit(logger, requestName, idempotent.IdempotencyKey, null);
            return DeserializeSuccessResponse(cachedJson);
        }

        async Task<TResponse> ExecuteAndPersistAsync(CancellationToken ct)
        {
            var response = await nextStep();

            if (response is IResult result && result.IsSuccess)
            {
                var payloadJson = SerializeSuccessResponse(response);
                await idempotencyStore.SaveResponseJsonAsync(
                    idempotent.IdempotencyKey,
                    requestName,
                    actorUserId,
                    idempotent.WorkspaceId,
                    payloadJson,
                    ct);
            }

            return response;
        }

        try
        {
            return unitOfWork is not null
                ? await unitOfWork.ExecuteInTransactionAsync(ExecuteAndPersistAsync, cancellationToken)
                : await ExecuteAndPersistAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // If a concurrent request with the same (ActorUserId, IdempotencyKey, RequestName) won the
            // unique constraint, our transaction rolled back cleanly; replay the winning cached response.
            string? winningJson;
            try
            {
                winningJson = await idempotencyStore.TryGetResponseJsonAsync(
                    idempotent.IdempotencyKey,
                    requestName,
                    actorUserId,
                    idempotent.WorkspaceId,
                    cancellationToken);
            }
            catch
            {
                winningJson = null;
            }

            if (winningJson is not null)
            {
                LogIdempotencyHit(logger, requestName, idempotent.IdempotencyKey, null);
                return DeserializeSuccessResponse(winningJson);
            }

            throw;
        }
    }

    private static string SerializeSuccessResponse(TResponse response)
    {
        var responseType = typeof(TResponse);
        if (responseType.IsGenericType && responseType.GetGenericTypeDefinition() == typeof(Result<>))
        {
            var valueProp = responseType.GetProperty(nameof(Result<object>.Value))!;
            var value = valueProp.GetValue(response);
            return JsonSerializer.Serialize(value, valueProp.PropertyType, SerializerOptions);
        }

        return "{}";
    }

    private static TResponse DeserializeSuccessResponse(string json)
    {
        var responseType = typeof(TResponse);
        if (responseType == typeof(Result))
        {
            return (TResponse)(object)Result.Success();
        }

        if (responseType.IsGenericType && responseType.GetGenericTypeDefinition() == typeof(Result<>))
        {
            var valueType = responseType.GetGenericArguments()[0];
            var value = JsonSerializer.Deserialize(json, valueType, SerializerOptions);
            return ResultResponseFactory.CreateSuccess<TResponse>(value);
        }

        return JsonSerializer.Deserialize<TResponse>(json, SerializerOptions)!;
    }

    private static readonly Action<ILogger, string, Guid, Exception?> LogIdempotencyHit =
        LoggerMessage.Define<string, Guid>(
            LogLevel.Information,
            new EventId(1101, nameof(IdempotencyBehavior<,>)),
            "Idempotency cache hit for {RequestName} with key {IdempotencyKey}");
}
