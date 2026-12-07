using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using BuildingBlocks.Application;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using BuildingBlocks.Infrastructure.Auth;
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
    private sealed record SampleCommand(Guid IdempotencyKey, Guid? WorkspaceId, string Name)
        : ICommand<Result<SampleResponse>>, IIdempotentCommand;

    private sealed record SampleResponse(string Echo, int ExecutionCount);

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
            var count = counter.Increment();
            return Task.FromResult(DomainResult.Success(new SampleResponse(request.Name.ToUpperInvariant(), count)));
        }
    }

    private sealed class ExecutionCounter
    {
        private int _count;
        public int Count => _count;
        public int Increment() => Interlocked.Increment(ref _count);
    }

    private sealed class FakeCurrentUser : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public string UserId => "user-test-1";
        public string? Email => "test@example.com";
        public string? DisplayName => "Test User";
    }

    private sealed class InMemoryIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<(Guid, string), string> _store = [];

        public Task<string?> TryGetResponseJsonAsync(
            Guid idempotencyKey,
            string requestName,
            Guid? workspaceId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_store.TryGetValue((idempotencyKey, requestName), out var json) ? json : null);

        public Task SaveResponseJsonAsync(
            Guid idempotencyKey,
            string requestName,
            Guid? workspaceId,
            string responseJson,
            CancellationToken cancellationToken = default)
        {
            _store[(idempotencyKey, requestName)] = responseJson;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeUnitOfWork : IUnitOfWork
    {
        public int TransactionCount { get; private set; }

        public Task<TResponse> ExecuteInTransactionAsync<TResponse>(
            Func<CancellationToken, Task<TResponse>> action,
            CancellationToken cancellationToken = default)
        {
            TransactionCount++;
            return action(cancellationToken);
        }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    [Fact]
    public async Task MediatorShouldValidateRunTransactionAndCacheIdempotentResponses()
    {
        var services = new ServiceCollection();
        var counter = new ExecutionCounter();
        var uow = new FakeUnitOfWork();

        services.AddLogging();
        services.AddSingleton(counter);
        services.AddSingleton<ICurrentUser>(new FakeCurrentUser());
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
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

        second.IsSuccess.ShouldBeTrue();
        second.Value.ExecutionCount.ShouldBe(1);
        counter.Count.ShouldBe(1);
        uow.TransactionCount.ShouldBe(1);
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
    public void DevJwtTokenGeneratorShouldGenerateValidJwtWithSubClaim()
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
    }
}
