using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using BuildingBlocks.Application;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using BuildingBlocks.Infrastructure.Auth;
using BuildingBlocks.Infrastructure.Persistence;
using BuildingBlocks.Mcp;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Protocol;
using Shouldly;
using Xunit;

using DomainResult = BuildingBlocks.Domain.Result;

namespace BuildingBlocks.UnitTests;

[Trait("Category", "Unit")]
public sealed class MediatorAndContractsTests
{
    private sealed record SampleCommand(Guid IdempotencyKey, Guid? WorkspaceId, string Name, bool ShouldFail = false)
        : ICommand<Result<SampleResponse>>, IIdempotentCommand;

    private sealed record SampleResponse(string Echo, int ExecutionCount);

    private sealed record SampleQuery(string Input) : IQuery<Result<string>>;

    private sealed class SampleCommandValidator : AbstractValidator<SampleCommand>
    {
        public SampleCommandValidator()
        {
            RuleFor(x => x.Name).NotEmpty().WithMessage("Name es obligatorio.");
        }
    }

    private sealed class SampleCommandHandler(ExecutionCounter counter)
        : IRequestHandler<SampleCommand, Result<SampleResponse>>
    {
        public Task<Result<SampleResponse>> HandleAsync(SampleCommand request, CancellationToken cancellationToken = default)
        {
            if (request.ShouldFail)
            {
                return Task.FromResult(DomainResult.Failure<SampleResponse>(
                    DomainError.Conflict("SAMPLE_CONFLICT", "Fallo deliberado de dominio.")));
            }

            var count = counter.Increment();
            return Task.FromResult(DomainResult.Success(new SampleResponse(request.Name.ToUpperInvariant(), count)));
        }
    }

    private sealed class SampleQueryHandler : IRequestHandler<SampleQuery, Result<string>>
    {
        public Task<Result<string>> HandleAsync(SampleQuery request, CancellationToken cancellationToken = default) =>
            Task.FromResult(DomainResult.Success(request.Input.Trim()));
    }

    private sealed class ExecutionCounter
    {
        private int _count;
        public int Count => _count;
        public int Increment() => Interlocked.Increment(ref _count);
    }

    private sealed class FakeCurrentUser(string userId = "user-test-1") : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public string UserId { get; set; } = userId;
        public string? Email => $"{UserId}@example.com";
        public string? DisplayName => UserId;
    }

    private sealed class InMemoryIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<(string, Guid, string), string> _store = [];
        public int SaveCount { get; private set; }

        public Task<string?> TryGetResponseJsonAsync(
            Guid idempotencyKey,
            string requestName,
            string actorUserId,
            Guid? workspaceId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_store.TryGetValue((actorUserId, idempotencyKey, requestName), out var json) ? json : null);

        public Task SaveResponseJsonAsync(
            Guid idempotencyKey,
            string requestName,
            string actorUserId,
            Guid? workspaceId,
            string responseJson,
            CancellationToken cancellationToken = default)
        {
            SaveCount++;
            _store[(actorUserId, idempotencyKey, requestName)] = responseJson;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeUnitOfWork : IUnitOfWork
    {
        public int TransactionCount { get; private set; }
        public bool IsInTransaction { get; private set; }

        public async Task<TResponse> ExecuteInTransactionAsync<TResponse>(
            Func<CancellationToken, Task<TResponse>> action,
            CancellationToken cancellationToken = default)
        {
            if (IsInTransaction)
            {
                return await action(cancellationToken);
            }

            TransactionCount++;
            IsInTransaction = true;
            try
            {
                return await action(cancellationToken);
            }
            finally
            {
                IsInTransaction = false;
            }
        }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    private sealed class TransactionAssertingIdempotencyStore(FakeUnitOfWork uow) : IIdempotencyStore
    {
        private readonly Dictionary<(string, Guid, string), string> _store = [];
        public bool SavedInsideTransaction { get; private set; }

        public Task<string?> TryGetResponseJsonAsync(
            Guid idempotencyKey,
            string requestName,
            string actorUserId,
            Guid? workspaceId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_store.TryGetValue((actorUserId, idempotencyKey, requestName), out var json) ? json : null);

        public Task SaveResponseJsonAsync(
            Guid idempotencyKey,
            string requestName,
            string actorUserId,
            Guid? workspaceId,
            string responseJson,
            CancellationToken cancellationToken = default)
        {
            SavedInsideTransaction = uow.IsInTransaction;
            _store[(actorUserId, idempotencyKey, requestName)] = responseJson;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task MediatorShouldValidateRunTransactionAndCacheIdempotentResponses()
    {
        var services = new ServiceCollection();
        var counter = new ExecutionCounter();
        var uow = new FakeUnitOfWork();
        var store = new TransactionAssertingIdempotencyStore(uow);

        services.AddLogging();
        services.AddSingleton(counter);
        services.AddSingleton<ICurrentUser>(new FakeCurrentUser());
        services.AddSingleton<IIdempotencyStore>(store);
        services.AddSingleton<IUnitOfWork>(uow);
        services.AddBuildingBlocksApplication(typeof(MediatorAndContractsTests).Assembly);

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var key = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();

        var first = await sender.SendAsync(new SampleCommand(key, workspaceId, "hogar"));
        var second = await sender.SendAsync(new SampleCommand(key, workspaceId, "hogar"));

        first.IsSuccess.ShouldBeTrue();
        first.Value.Echo.ShouldBe("HOGAR");
        first.Value.ExecutionCount.ShouldBe(1);
        store.SavedInsideTransaction.ShouldBeTrue();

        second.IsSuccess.ShouldBeTrue();
        second.Value.ExecutionCount.ShouldBe(1);
        counter.Count.ShouldBe(1);
        uow.TransactionCount.ShouldBe(1);
    }

    [Fact]
    public async Task IdempotencyBehaviorShouldIsolateCachedResponsesAcrossDifferentActorsWithSameKey()
    {
        var services = new ServiceCollection();
        var counter = new ExecutionCounter();
        var uow = new FakeUnitOfWork();
        var currentUser = new FakeCurrentUser("user-ana-1");

        services.AddLogging();
        services.AddSingleton(counter);
        services.AddSingleton<ICurrentUser>(currentUser);
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddSingleton<IUnitOfWork>(uow);
        services.AddBuildingBlocksApplication(typeof(MediatorAndContractsTests).Assembly);

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var sharedPredictableKey = Guid.Parse("11111111-1111-1111-1111-111111111111");

        var actorAResult = await sender.SendAsync(new SampleCommand(sharedPredictableKey, null, "casa-pareja"));
        actorAResult.IsSuccess.ShouldBeTrue();
        actorAResult.Value.Echo.ShouldBe("CASA-PAREJA");
        actorAResult.Value.ExecutionCount.ShouldBe(1);

        // Different authenticated actor reusing the exact same predictable LLM-generated UUID
        currentUser.UserId = "user-marta-2";
        var actorBResult = await sender.SendAsync(new SampleCommand(sharedPredictableKey, null, "piso-compartido"));
        actorBResult.IsSuccess.ShouldBeTrue();
        actorBResult.Value.Echo.ShouldBe("PISO-COMPARTIDO");
        actorBResult.Value.ExecutionCount.ShouldBe(2);
        counter.Count.ShouldBe(2);
        uow.TransactionCount.ShouldBe(2);

        // Actor A retrying still hits Actor A's own cached response without re-executing
        currentUser.UserId = "user-ana-1";
        var actorARetry = await sender.SendAsync(new SampleCommand(sharedPredictableKey, null, "casa-pareja"));
        actorARetry.IsSuccess.ShouldBeTrue();
        actorARetry.Value.Echo.ShouldBe("CASA-PAREJA");
        actorARetry.Value.ExecutionCount.ShouldBe(1);
        counter.Count.ShouldBe(2);
    }

    [Fact]
    public async Task MediatorShouldRejectEmptyIdempotencyKeyAndNotCacheFailedDomainResults()
    {
        var services = new ServiceCollection();
        var store = new InMemoryIdempotencyStore();
        var uow = new FakeUnitOfWork();

        services.AddLogging();
        services.AddSingleton(new ExecutionCounter());
        services.AddSingleton<ICurrentUser>(new FakeCurrentUser());
        services.AddSingleton<IIdempotencyStore>(store);
        services.AddSingleton<IUnitOfWork>(uow);
        services.AddBuildingBlocksApplication(typeof(MediatorAndContractsTests).Assembly);

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var emptyKeyResult = await sender.SendAsync(new SampleCommand(Guid.Empty, Guid.NewGuid(), "hogar"));
        emptyKeyResult.IsFailure.ShouldBeTrue();
        emptyKeyResult.Error.Code.ShouldBe("VALIDATION_ERROR");
        uow.TransactionCount.ShouldBe(0);

        var failedResult = await sender.SendAsync(new SampleCommand(Guid.NewGuid(), Guid.NewGuid(), "hogar", ShouldFail: true));
        failedResult.IsFailure.ShouldBeTrue();
        failedResult.Error.Code.ShouldBe("SAMPLE_CONFLICT");
        store.SaveCount.ShouldBe(0);
    }

    [Fact]
    public async Task MediatorShouldBypassUnitOfWorkForQueries()
    {
        var services = new ServiceCollection();
        var uow = new FakeUnitOfWork();

        services.AddLogging();
        services.AddSingleton<ICurrentUser>(new FakeCurrentUser());
        services.AddSingleton<IUnitOfWork>(uow);
        services.AddBuildingBlocksApplication(typeof(MediatorAndContractsTests).Assembly);

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var result = await sender.SendAsync(new SampleQuery("  hola  "));
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe("hola");
        uow.TransactionCount.ShouldBe(0);
    }

    [Fact]
    public async Task MediatorValidationBehaviorShouldReturnFormattedValidationError()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new ExecutionCounter());
        services.AddSingleton<ICurrentUser>(new FakeCurrentUser());
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddSingleton<IUnitOfWork>(new FakeUnitOfWork());
        services.AddBuildingBlocksApplication(typeof(MediatorAndContractsTests).Assembly);

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var result = await sender.SendAsync(new SampleCommand(Guid.NewGuid(), Guid.NewGuid(), ""));

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("VALIDATION_ERROR");
        result.Error.ToFormattedAgentMessage().ShouldContain("[VALIDATION_ERROR]");
        result.Error.ToFormattedAgentMessage().ShouldContain("Siguiente paso sugerido:");
    }

    [Fact]
    public void McpResponseFormatterShouldFormatThreePartSuccessAndSelfCorrectingError()
    {
        var success = McpResponseFormatter.ToSuccessCallToolResult(new McpToolResponsePayload(
            ConfirmationAndDiff: "+ Creado espacio 'Piso Centro'",
            DomainBreakdown: "- Miembros: Ana (ADMIN, LINKED)",
            WarningsAndSummary: "Total miembros activos: 1",
            Warnings: ["Falta configurar pesos en Finanzas"]));

        success.IsError.ShouldBe(false);
        var successText = success.Content.OfType<TextContentBlock>().Single().Text;
        successText.ShouldContain("### 1. Confirmación y Diff");
        successText.ShouldContain("### 2. Desglose del Dominio");
        successText.ShouldContain("### 3. Advertencias y Estado Resumido");
        successText.ShouldContain("[ADVERTENCIA] Falta configurar pesos en Finanzas");

        var error = McpResponseFormatter.ToErrorCallToolResult(new DomainError(
            "EXPENSE_AMOUNT_MISMATCH",
            "La suma de pagadores (80) no coincide con la suma de líneas (95).",
            CurrentContext: "Payers=80 EUR, Lines=95 EUR",
            SuggestedNextStep: "Ajusta los importes para que sumen exactamente 95 EUR."));

        error.IsError.ShouldBe(true);
        var errorText = error.Content.OfType<TextContentBlock>().Single().Text;
        errorText.ShouldContain("[EXPENSE_AMOUNT_MISMATCH]");
        errorText.ShouldContain("Contexto actual:");
        errorText.ShouldContain("Siguiente paso sugerido:");
    }

    [Fact]
    public void IntegrationEventRoutingShouldConvertEventNamesToDotDelimitedRoutingKeys()
    {
        IntegrationEventRouting.ToRoutingKey<WorkspaceCreatedIntegrationEvent>().ShouldBe("workspace.created");
        IntegrationEventRouting.ToRoutingKey<MemberArchivedIntegrationEvent>().ShouldBe("member.archived");
        IntegrationEventRouting.ToRoutingKey<ShoppingTripCompletedIntegrationEvent>().ShouldBe("shopping.trip.completed");
    }

    [Fact]
    public void DevJwtTokenGeneratorShouldGenerateValidJwtWithSubClaimAndRejectWrongKey()
    {
        var options = new JwtAuthOptions();
        var token = DevJwtTokenGenerator.GenerateToken("user-ana", "ana@example.com", "Ana", options);

        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var principal = handler.ValidateToken(token, new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = options.Issuer,
            ValidateAudience = true,
            ValidAudience = options.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.SigningKey)),
            ValidateLifetime = true,
        }, out _);

        principal.FindFirstValue(JwtRegisteredClaimNames.Sub).ShouldBe("user-ana");
        principal.FindFirstValue(JwtRegisteredClaimNames.Email).ShouldBe("ana@example.com");

        Should.Throw<SecurityTokenInvalidSignatureException>(() =>
            handler.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = options.Issuer,
                ValidateAudience = true,
                ValidAudience = options.Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("wrong-signing-key-that-must-fail-validation-32bytes!")),
                ValidateLifetime = true,
            }, out _));
    }

    [Fact]
    public void JwtSecurityGuardShouldFailFastInProductionWithDefaultOrWeakKey()
    {
        var prod = new FakeHostEnvironment("Production");
        var dev = new FakeHostEnvironment("Development");

        Should.Throw<InvalidOperationException>(() =>
            AuthenticationExtensions.ValidateSecurityConfiguration(new JwtAuthOptions(), prod));

        Should.Throw<InvalidOperationException>(() =>
            AuthenticationExtensions.ValidateSecurityConfiguration(new JwtAuthOptions { SigningKey = "too-short" }, prod));

        Should.NotThrow(() =>
            AuthenticationExtensions.ValidateSecurityConfiguration(new JwtAuthOptions(), dev));

        Should.NotThrow(() =>
            AuthenticationExtensions.ValidateSecurityConfiguration(
                new JwtAuthOptions { SigningKey = "production-secret-signing-key-at-least-32-chars-long!" },
                prod));
    }

    [Fact]
    public async Task IdempotencyBehaviorShouldReplayWinnerAfterConcurrentSaveCollision()
    {
        var services = new ServiceCollection();
        var counter = new ExecutionCounter();
        var uow = new FakeUnitOfWork();
        var store = new RacingCollisionIdempotencyStore("""{"echo":"WINNER","executionCount":1}""");

        services.AddLogging();
        services.AddSingleton(counter);
        services.AddSingleton<ICurrentUser>(new FakeCurrentUser());
        services.AddSingleton<IIdempotencyStore>(store);
        services.AddSingleton<IUnitOfWork>(uow);
        services.AddBuildingBlocksApplication(typeof(MediatorAndContractsTests).Assembly);

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var result = await sender.SendAsync(new SampleCommand(Guid.NewGuid(), Guid.NewGuid(), "concurrent"));

        result.IsSuccess.ShouldBeTrue();
        result.Value.Echo.ShouldBe("WINNER");
        result.Value.ExecutionCount.ShouldBe(1);
        uow.TransactionCount.ShouldBe(1);
    }

    [Fact]
    public void ModuleCatalogShouldExposeAllModulesWithSchemesAndEntryResourceTemplates()
    {
        ModuleCatalog.All.Select(m => m.Name).ShouldBe([ModuleNames.Core, ModuleNames.Finance, ModuleNames.Pantry]);

        var core = ModuleCatalog.FindByName("core");
        core.ShouldNotBeNull();
        core.IsAlwaysEnabled.ShouldBeTrue();
        core.UriScheme.ShouldBe("core");

        var finance = ModuleCatalog.FindByScheme("FINANCE");
        finance.ShouldNotBeNull();
        finance.Name.ShouldBe(ModuleNames.Finance);
        finance.IsAlwaysEnabled.ShouldBeFalse();
        finance.EntryResourceUriTemplate.ShouldBe("finance://workspaces/{workspaceId}/summary");

        var pantry = ModuleCatalog.FindByName("pantry");
        pantry.ShouldNotBeNull();
        pantry.UriScheme.ShouldBe("pantry");
        pantry.EntryResourceUriTemplate.ShouldBe("pantry://workspaces/{workspaceId}/inventory");

        ModuleCatalog.FindByName("unknown").ShouldBeNull();
    }

    private sealed class RacingCollisionIdempotencyStore(string winnerJson) : IIdempotencyStore
    {
        private bool _collisionOccurred;

        public Task<string?> TryGetResponseJsonAsync(
            Guid idempotencyKey,
            string requestName,
            string actorUserId,
            Guid? workspaceId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(_collisionOccurred ? winnerJson : null);

        public Task SaveResponseJsonAsync(
            Guid idempotencyKey,
            string requestName,
            string actorUserId,
            Guid? workspaceId,
            string responseJson,
            CancellationToken cancellationToken = default)
        {
            _collisionOccurred = true;
            throw new InvalidOperationException("Simulated 23505 unique constraint violation");
        }
    }

    private sealed class FakeHostEnvironment(string environmentName) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "TestApp";
        public string ContentRootPath { get; set; } = string.Empty;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
