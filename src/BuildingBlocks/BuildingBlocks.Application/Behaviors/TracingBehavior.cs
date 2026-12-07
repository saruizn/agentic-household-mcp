using System.Diagnostics;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Application.Behaviors;

public sealed class TracingBehavior<TRequest, TResponse>(
    ICurrentUser currentUser,
    ILogger<TracingBehavior<TRequest, TResponse>> logger)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public const string ActivitySourceName = "AgenticHousehold";
    private static readonly ActivitySource ActivitySource = new(ActivitySourceName);

    public async Task<TResponse> HandleAsync(
        TRequest request,
        PipelineNext<TResponse> nextStep,
        CancellationToken cancellationToken = default)
    {
        var requestName = typeof(TRequest).Name;
        using var activity = ActivitySource.StartActivity($"Mediator {requestName}", ActivityKind.Internal);

        activity?.SetTag("request.name", requestName);
        if (currentUser.IsAuthenticated)
        {
            activity?.SetTag("actor.user_id", currentUser.UserId);
        }

        if (request is IIdempotentCommand idempotent)
        {
            activity?.SetTag("idempotency.key", idempotent.IdempotencyKey.ToString());
            if (idempotent.WorkspaceId.HasValue)
            {
                activity?.SetTag("workspace.id", idempotent.WorkspaceId.Value.ToString());
            }
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var response = await nextStep();
            stopwatch.Stop();

            if (response is IResult result && result.IsFailure)
            {
                activity?.SetTag("domain.error.code", result.DomainError.Code);
                activity?.SetStatus(ActivityStatusCode.Error, result.DomainError.Code);
                LogRequestFailed(logger, requestName, result.DomainError.Code, stopwatch.ElapsedMilliseconds, null);
            }
            else
            {
                activity?.SetStatus(ActivityStatusCode.Ok);
                LogRequestSucceeded(logger, requestName, stopwatch.ElapsedMilliseconds, null);
            }

            return response;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.SetTag("exception.type", ex.GetType().FullName);
            LogRequestException(logger, requestName, stopwatch.ElapsedMilliseconds, ex);
            throw;
        }
    }

    private static readonly Action<ILogger, string, long, Exception?> LogRequestSucceeded =
        LoggerMessage.Define<string, long>(
            LogLevel.Information,
            new EventId(1001, nameof(TracingBehavior<,>)),
            "Handled {RequestName} in {ElapsedMs}ms");

    private static readonly Action<ILogger, string, string, long, Exception?> LogRequestFailed =
        LoggerMessage.Define<string, string, long>(
            LogLevel.Warning,
            new EventId(1002, nameof(TracingBehavior<,>)),
            "Request {RequestName} returned domain failure [{ErrorCode}] in {ElapsedMs}ms");

    private static readonly Action<ILogger, string, long, Exception?> LogRequestException =
        LoggerMessage.Define<string, long>(
            LogLevel.Error,
            new EventId(1003, nameof(TracingBehavior<,>)),
            "Unhandled exception in {RequestName} after {ElapsedMs}ms");
}
