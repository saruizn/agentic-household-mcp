using System.Diagnostics;
using System.Text.Json;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Microsoft.EntityFrameworkCore;

namespace BuildingBlocks.Infrastructure.Persistence;

public sealed class EfUnitOfWork<TDbContext>(TDbContext dbContext) : IUnitOfWork
    where TDbContext : ModuleDbContextBase
{
    public async Task<TResponse> ExecuteInTransactionAsync<TResponse>(
        Func<CancellationToken, Task<TResponse>> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (dbContext.Database.CurrentTransaction is not null)
        {
            return await action(cancellationToken);
        }

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var response = await action(cancellationToken);

                if (response is IResult result && result.IsFailure)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    dbContext.ChangeTracker.Clear();
                    return response;
                }

                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return response;
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
                throw;
            }
        });
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        dbContext.SaveChangesAsync(cancellationToken);
}

public sealed class EfIdempotencyStore<TDbContext>(TDbContext dbContext, IClock clock) : IIdempotencyStore
    where TDbContext : ModuleDbContextBase
{
    public async Task<string?> TryGetResponseJsonAsync(
        Guid idempotencyKey,
        string requestName,
        string actorUserId,
        Guid? workspaceId,
        CancellationToken cancellationToken = default)
    {
        var record = await dbContext.IdempotencyRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.ActorUserId == actorUserId &&
                     x.IdempotencyKey == idempotencyKey &&
                     x.RequestName == requestName &&
                     x.WorkspaceId == workspaceId,
                cancellationToken);

        return record?.ResponseJson;
    }

    public async Task SaveResponseJsonAsync(
        Guid idempotencyKey,
        string requestName,
        string actorUserId,
        Guid? workspaceId,
        string responseJson,
        CancellationToken cancellationToken = default)
    {
        var exists = await dbContext.IdempotencyRecords
            .AsNoTracking()
            .AnyAsync(
                x => x.ActorUserId == actorUserId && x.IdempotencyKey == idempotencyKey && x.RequestName == requestName,
                cancellationToken);

        if (exists)
        {
            return;
        }

        dbContext.IdempotencyRecords.Add(new IdempotencyRecord
        {
            Id = Guid.NewGuid(),
            IdempotencyKey = idempotencyKey,
            RequestName = requestName,
            ActorUserId = actorUserId,
            WorkspaceId = workspaceId,
            ResponseJson = responseJson,
            CreatedAtUtc = clock.UtcNow,
        });

        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

public sealed class EfOutboxWriter<TDbContext>(TDbContext dbContext) : IOutboxWriter
    where TDbContext : ModuleDbContextBase
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private DateTimeOffset? _lastOccurredAtUtc;

    public void Enqueue(IIntegrationEvent integrationEvent)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);

        var eventType = integrationEvent.GetType();
        var traceParent = integrationEvent.TraceParent ?? Activity.Current?.Id;
        var occurredAt = integrationEvent.OccurredAtUtc;
        if (_lastOccurredAtUtc.HasValue && occurredAt <= _lastOccurredAtUtc.Value)
        {
            occurredAt = _lastOccurredAtUtc.Value.AddMicroseconds(1);
        }

        _lastOccurredAtUtc = occurredAt;

        dbContext.OutboxMessages.Add(new OutboxMessage
        {
            Id = integrationEvent.EventId,
            EventType = eventType.Name,
            RoutingKey = IntegrationEventRouting.ToRoutingKey(eventType.Name),
            PayloadJson = JsonSerializer.Serialize(integrationEvent, eventType, SerializerOptions),
            TraceParent = traceParent,
            OccurredAtUtc = occurredAt,
        });
    }
}

public static class IntegrationEventRouting
{
    public static string ToRoutingKey<TEvent>()
        where TEvent : IIntegrationEvent =>
        ToRoutingKey(typeof(TEvent).Name);

    public static string ToRoutingKey(string eventTypeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventTypeName);
        const string suffix = "IntegrationEvent";
        var baseName = eventTypeName.EndsWith(suffix, StringComparison.Ordinal)
            ? eventTypeName[..^suffix.Length]
            : eventTypeName;

        return string.Concat(baseName.Select((ch, index) =>
            index > 0 && char.IsUpper(ch)
                ? "." + char.ToLowerInvariant(ch)
                : char.ToLowerInvariant(ch).ToString()));
    }
}

public static class DatabaseMigrationExtensions
{
    public static async Task MigrateWithAdvisoryLockAsync(
        this DbContext dbContext,
        string lockKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(lockKey);

        if (!dbContext.Database.IsNpgsql())
        {
            await dbContext.Database.MigrateAsync(cancellationToken);
            return;
        }

        await dbContext.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_lock(hashtext({lockKey}))",
                cancellationToken);
            try
            {
                await dbContext.Database.MigrateAsync(cancellationToken);
            }
            finally
            {
                using var unlockCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_unlock(hashtext({lockKey}))",
                    unlockCts.Token);
            }
        }
        finally
        {
            await dbContext.Database.CloseConnectionAsync();
        }
    }
}
