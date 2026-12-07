using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using BuildingBlocks.Infrastructure.Auth;
using BuildingBlocks.Infrastructure.Messaging;
using Core.Application.Features.CreateWorkspace;
using Core.Application.Features.ManageMemberLink;
using Core.Application.Features.ReadContext;
using Core.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using Shouldly;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;

namespace Core.IntegrationTests;

public sealed class CoreHostFixture : IAsyncLifetime
{
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("coredb")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public RabbitMqContainer RabbitMq { get; } = new RabbitMqBuilder("rabbitmq:3.13-management-alpine")
        .WithUsername("guest")
        .WithPassword("guest")
        .Build();

    public WebApplicationFactory<Program> Factory { get; private set; } = default!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(Postgres.StartAsync(), RabbitMq.StartAsync());

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:coredb"] = Postgres.GetConnectionString(),
                    ["ConnectionStrings:messaging"] = RabbitMq.GetConnectionString(),
                    ["Database:AutoMigrate"] = "true",
                    ["Messaging:EnableWorkers"] = "true",
                    ["RabbitMq:OutboxPollInterval"] = "00:00:00.200",
                });
            });
        });

        // Trigger host startup and migration
        using var client = Factory.CreateClient();
        var health = await client.GetAsync(new Uri("/alive", UriKind.Relative));
        health.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await Task.WhenAll(Postgres.DisposeAsync().AsTask(), RabbitMq.DisposeAsync().AsTask());
    }
}

[Trait("Category", "Integration")]
public sealed class CoreHostIntegrationTests(CoreHostFixture fixture) : IClassFixture<CoreHostFixture>
{
    [Fact]
    public async Task CreateWorkspaceShouldPersistIdempotentlyPublishOutboxToRabbitMqAndAllowInviteClaim()
    {
        // Bind a verification queue to the real RabbitMQ exchange before calling Core
        var factory = new ConnectionFactory { Uri = new Uri(fixture.RabbitMq.GetConnectionString()) };
        await using var rabbitConn = await factory.CreateConnectionAsync();
        await using var channel = await rabbitConn.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(RabbitMqOptions.DefaultExchangeName, ExchangeType.Topic, durable: true);
        var verifyQueue = (await channel.QueueDeclareAsync()).QueueName;
        await channel.QueueBindAsync(verifyQueue, RabbitMqOptions.DefaultExchangeName, "workspace.created");
        await channel.QueueBindAsync(verifyQueue, RabbitMqOptions.DefaultExchangeName, "member.linked");

        using var anaClient = fixture.Factory.CreateClient();
        anaClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            DevJwtTokenGenerator.GenerateToken("user-ana", "ana@example.com", "Ana"));

        var idempotencyKey = Guid.NewGuid();
        var createPayload = new CreateWorkspaceCommand(
            idempotencyKey,
            "Piso Testcontainers",
            "Europe/Madrid",
            "Ana",
            ["CORE", "FINANCE"],
            ["Luis"]);

        var firstResponse = await anaClient.PostAsJsonAsync("/api/core/workspaces", createPayload);
        firstResponse.StatusCode.ShouldBe(HttpStatusCode.Created);
        var created = await firstResponse.Content.ReadFromJsonAsync<CreateWorkspaceResponse>();
        created.ShouldNotBeNull();
        created.Members.Count.ShouldBe(2);

        // Replay with identical IdempotencyKey -> must return identical WorkspaceId without creating a duplicate
        var replayResponse = await anaClient.PostAsJsonAsync("/api/core/workspaces", createPayload);
        replayResponse.StatusCode.ShouldBe(HttpStatusCode.Created);
        var replayed = await replayResponse.Content.ReadFromJsonAsync<CreateWorkspaceResponse>();
        replayed.ShouldNotBeNull();
        replayed.WorkspaceId.ShouldBe(created.WorkspaceId);

        // Wait for Outbox processor to publish workspace.created to real RabbitMQ
        BasicGetResult? delivered = null;
        for (var i = 0; i < 30 && delivered is null; i++)
        {
            delivered = await channel.BasicGetAsync(verifyQueue, autoAck: true);
            if (delivered is null)
            {
                await Task.Delay(150);
            }
        }

        delivered.ShouldNotBeNull();
        Encoding.UTF8.GetString(delivered.Body.Span).ShouldContain(created.WorkspaceId.ToString());

        // Generate invite for MANAGED member Luis and claim as User B (user-luis)
        var luis = created.Members.Single(m => m.Alias == "Luis");
        var inviteResponse = await anaClient.PostAsJsonAsync("/api/core/member-links", new ManageMemberLinkCommand(
            Guid.NewGuid(),
            MemberLinkActions.GenerateInvite,
            WorkspaceId: created.WorkspaceId,
            MemberId: luis.MemberId));

        inviteResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        var invite = await inviteResponse.Content.ReadFromJsonAsync<ManageMemberLinkResponse>();
        invite.ShouldNotBeNull();
        invite.InviteCode.ShouldNotBeNullOrWhiteSpace();

        using var luisClient = fixture.Factory.CreateClient();
        luisClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            DevJwtTokenGenerator.GenerateToken("user-luis", "luis@example.com", "Luis"));

        var claimResponse = await luisClient.PostAsJsonAsync("/api/core/member-links", new ManageMemberLinkCommand(
            Guid.NewGuid(),
            MemberLinkActions.ClaimInvite,
            InviteCode: invite.InviteCode));

        claimResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        var claimed = await claimResponse.Content.ReadFromJsonAsync<ManageMemberLinkResponse>();
        claimed.ShouldNotBeNull();
        claimed.MemberStatus.ShouldBe("LINKED");

        // Verify Luis sees the workspace in core://context/me
        var luisContext = await luisClient.GetFromJsonAsync<MyContextResponse>("/api/core/context/me");
        luisContext.ShouldNotBeNull();
        luisContext.Workspaces.ShouldContain(w => w.WorkspaceId == created.WorkspaceId && w.MyMemberId == luis.MemberId);

        // Verify Outbox record marked processed in PostgreSQL
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var pendingOutbox = await db.OutboxMessages
            .Where(x => x.ProcessedAtUtc != null)
            .CountAsync();
        pendingOutbox.ShouldBeGreaterThanOrEqualTo(1);
    }
}
