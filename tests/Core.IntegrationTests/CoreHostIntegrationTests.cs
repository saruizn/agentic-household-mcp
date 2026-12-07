using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Contracts;
using BuildingBlocks.Infrastructure.Auth;
using BuildingBlocks.Infrastructure.Messaging;
using BuildingBlocks.Infrastructure.Persistence;
using Core.Application.Features.CreateWorkspace;
using Core.Application.Features.ManageMemberLink;
using Core.Application.Features.ReadContext;
using Core.Application.Features.UpdateWorkspaceContext;
using Core.Application.Features.UpsertWorkspaceMembers;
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
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task CreateWorkspaceShouldPersistIdempotentlyPublishOutboxToRabbitMqAndAllowInviteClaim()
    {
        var factory = new ConnectionFactory { Uri = new Uri(fixture.RabbitMq.GetConnectionString()) };
        await using var rabbitConn = await factory.CreateConnectionAsync();
        await using var channel = await rabbitConn.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(RabbitMqOptions.DefaultExchangeName, ExchangeType.Topic, durable: true);
        var verifyQueue = (await channel.QueueDeclareAsync()).QueueName;
        await channel.QueueBindAsync(verifyQueue, RabbitMqOptions.DefaultExchangeName, "workspace.created");
        await channel.QueueBindAsync(verifyQueue, RabbitMqOptions.DefaultExchangeName, "member.linked");

        using var anaClient = CreateAuthenticatedClient("user-ana-1", "ana@example.com", "Ana");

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

        // Replay with identical IdempotencyKey -> identical WorkspaceId without duplicate row
        var replayResponse = await anaClient.PostAsJsonAsync("/api/core/workspaces", createPayload);
        replayResponse.StatusCode.ShouldBe(HttpStatusCode.Created);
        var replayed = await replayResponse.Content.ReadFromJsonAsync<CreateWorkspaceResponse>();
        replayed.ShouldNotBeNull();
        replayed.WorkspaceId.ShouldBe(created.WorkspaceId);

        // Wait for Outbox processor (FOR UPDATE SKIP LOCKED) to publish workspace.created to real RabbitMQ
        var deliveredBody = await WaitForQueueMessageContainingAsync(channel, verifyQueue, created.WorkspaceId.ToString());
        deliveredBody.ShouldContain(created.WorkspaceId.ToString());

        // Generate invite for MANAGED member Luis and claim as User B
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

        using var luisClient = CreateAuthenticatedClient("user-luis-1", "luis@example.com", "Luis");
        var claimResponse = await luisClient.PostAsJsonAsync("/api/core/member-links", new ManageMemberLinkCommand(
            Guid.NewGuid(),
            MemberLinkActions.ClaimInvite,
            InviteCode: invite.InviteCode));

        claimResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        var claimed = await claimResponse.Content.ReadFromJsonAsync<ManageMemberLinkResponse>();
        claimed.ShouldNotBeNull();
        claimed.MemberStatus.ShouldBe("LINKED");

        var luisContext = await luisClient.GetFromJsonAsync<MyContextResponse>("/api/core/context/me");
        luisContext.ShouldNotBeNull();
        luisContext.Workspaces.ShouldContain(w => w.WorkspaceId == created.WorkspaceId && w.MyMemberId == luis.MemberId);

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var processedOutbox = await db.OutboxMessages.CountAsync(x => x.ProcessedAtUtc != null);
        processedOutbox.ShouldBeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task UpsertMembersBatchShouldSupportIdempotentAddRoleGovernanceUnlinkHardDeleteAndActivityAwareSoftArchive()
    {
        using var anaClient = CreateAuthenticatedClient("user-ana-2", "ana2@example.com", "Ana");
        var createdResp = await anaClient.PostAsJsonAsync("/api/core/workspaces", new CreateWorkspaceCommand(
            Guid.NewGuid(),
            "Piso Gobernanza",
            "Europe/Madrid",
            "Ana",
            ["CORE", "FINANCE"],
            ["Luis", "Carlos"]));
        createdResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var ws = (await createdResp.Content.ReadFromJsonAsync<CreateWorkspaceResponse>())!;
        var luis = ws.Members.Single(m => m.Alias == "Luis");
        var carlos = ws.Members.Single(m => m.Alias == "Carlos");

        // Link Luis so we can test CHANGE_ROLE and UNLINK_USER
        var inv = await (await anaClient.PostAsJsonAsync("/api/core/member-links", new ManageMemberLinkCommand(
            Guid.NewGuid(), MemberLinkActions.GenerateInvite, ws.WorkspaceId, luis.MemberId)))
            .Content.ReadFromJsonAsync<ManageMemberLinkResponse>();

        using var luisClient = CreateAuthenticatedClient("user-luis-2", "luis2@example.com", "Luis");
        (await luisClient.PostAsJsonAsync("/api/core/member-links", new ManageMemberLinkCommand(
            Guid.NewGuid(), MemberLinkActions.ClaimInvite, InviteCode: inv!.InviteCode))).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Batch: idempotent ADD_OR_UPDATE ('Marta' new + 'carlos' existing) + promote Luis to ADMIN + hard-delete Carlos (no history yet)
        var batch1 = await anaClient.PostAsJsonAsync($"/api/core/workspaces/{ws.WorkspaceId}/members/batch", new UpsertWorkspaceMembersCommand(
            Guid.NewGuid(),
            ws.WorkspaceId,
            [
                new MemberOperationItem(MemberOperationActions.AddOrUpdate, Alias: "Marta"),
                new MemberOperationItem(MemberOperationActions.AddOrUpdate, Alias: "  cárlos  "),
                new MemberOperationItem(MemberOperationActions.ChangeRole, MemberId: luis.MemberId, Role: "ADMIN"),
                new MemberOperationItem(MemberOperationActions.Archive, MemberId: carlos.MemberId),
            ]));

        batch1.StatusCode.ShouldBe(HttpStatusCode.OK);
        var batch1Result = (await batch1.Content.ReadFromJsonAsync<UpsertWorkspaceMembersResponse>())!;
        batch1Result.Results.ShouldContain(r => r.Alias == "Marta" && r.Outcome == "CREATED_MANAGED");
        batch1Result.Results.ShouldContain(r => r.MemberId == carlos.MemberId && r.Outcome == "HARD_DELETED_NO_HISTORY");

        // Unlink Luis (LINKED -> MANAGED) while Ana remains linked ADMIN
        var unlinkResp = await anaClient.PostAsJsonAsync($"/api/core/workspaces/{ws.WorkspaceId}/members/batch", new UpsertWorkspaceMembersCommand(
            Guid.NewGuid(),
            ws.WorkspaceId,
            [new MemberOperationItem(MemberOperationActions.UnlinkUser, MemberId: luis.MemberId)]));
        unlinkResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var unlinkData = (await unlinkResp.Content.ReadFromJsonAsync<UpsertWorkspaceMembersResponse>())!;
        unlinkData.Results.Single().Status.ShouldBe("MANAGED");

        // Publish ExpenseRecordedIntegrationEvent via RabbitMQ -> Core Inbox marks workspace as having external activity
        await PublishEventAsync(new ExpenseRecordedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            ws.WorkspaceId,
            Guid.NewGuid(),
            "Luz",
            60m,
            "EUR",
            null));

        // Wait for Core Inbox to record workspace activity
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var hasActivity = false;
            for (var i = 0; i < 40 && !hasActivity; i++)
            {
                hasActivity = await db.WorkspaceActivityProjections.AsNoTracking().AnyAsync(x => x.WorkspaceId == ws.WorkspaceId);
                if (!hasActivity)
                {
                    await Task.Delay(150);
                }
            }

            hasActivity.ShouldBeTrue();
        }

        // Now archiving Marta MUST soft-archive (ARCHIVED) with warning instead of hard-deleting!
        var martaId = batch1Result.Results.Single(r => r.Alias == "Marta").MemberId;
        var softArchiveResp = await anaClient.PostAsJsonAsync($"/api/core/workspaces/{ws.WorkspaceId}/members/batch", new UpsertWorkspaceMembersCommand(
            Guid.NewGuid(),
            ws.WorkspaceId,
            [new MemberOperationItem(MemberOperationActions.Archive, MemberId: martaId)]));
        softArchiveResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var softArchive = (await softArchiveResp.Content.ReadFromJsonAsync<UpsertWorkspaceMembersResponse>())!;
        softArchive.Results.Single().Outcome.ShouldBe("ARCHIVED_WITH_HISTORY");
        softArchive.Warnings.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task UpdateWorkspaceContextShouldToggleModulesManageNotesPublishOutboxAndEnforceAdminRbac()
    {
        var factory = new ConnectionFactory { Uri = new Uri(fixture.RabbitMq.GetConnectionString()) };
        await using var rabbitConn = await factory.CreateConnectionAsync();
        await using var channel = await rabbitConn.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(RabbitMqOptions.DefaultExchangeName, ExchangeType.Topic, durable: true);
        var verifyQueue = (await channel.QueueDeclareAsync()).QueueName;
        await channel.QueueBindAsync(verifyQueue, RabbitMqOptions.DefaultExchangeName, "module.toggled");

        using var anaClient = CreateAuthenticatedClient("user-ana-3", "ana3@example.com", "Ana");
        var createdResp = await anaClient.PostAsJsonAsync("/api/core/workspaces", new CreateWorkspaceCommand(
            Guid.NewGuid(),
            "Piso Contexto",
            "Europe/Madrid",
            "Ana",
            ["CORE", "FINANCE"],
            ["Luis"]));
        var ws = (await createdResp.Content.ReadFromJsonAsync<CreateWorkspaceResponse>())!;
        var luis = ws.Members.Single(m => m.Alias == "Luis");

        // Link Luis as regular MEMBER
        var inv = await (await anaClient.PostAsJsonAsync("/api/core/member-links", new ManageMemberLinkCommand(
            Guid.NewGuid(), MemberLinkActions.GenerateInvite, ws.WorkspaceId, luis.MemberId)))
            .Content.ReadFromJsonAsync<ManageMemberLinkResponse>();
        using var luisClient = CreateAuthenticatedClient("user-luis-3", "luis3@example.com", "Luis");
        (await luisClient.PostAsJsonAsync("/api/core/member-links", new ManageMemberLinkCommand(
            Guid.NewGuid(), MemberLinkActions.ClaimInvite, InviteCode: inv!.InviteCode))).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Non-admin Luis tries to disable FINANCE -> 403 Forbidden
        var forbiddenResp = await luisClient.PutAsJsonAsync($"/api/core/workspaces/{ws.WorkspaceId}/context", new UpdateWorkspaceContextCommand(
            Guid.NewGuid(),
            ws.WorkspaceId,
            ModuleToggles: [new ModuleToggleItem("FINANCE", false)]));
        forbiddenResp.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Admin Ana disables FINANCE and adds workspace + member notes
        var updateResp = await anaClient.PutAsJsonAsync($"/api/core/workspaces/{ws.WorkspaceId}/context", new UpdateWorkspaceContextCommand(
            Guid.NewGuid(),
            ws.WorkspaceId,
            ModuleToggles: [new ModuleToggleItem("FINANCE", false)],
            NotesToAdd:
            [
                new NoteAddItem("Silencio a partir de las 23:00"),
                new NoteAddItem("Luis es alérgico a los frutos secos", luis.MemberId),
            ]));

        updateResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var updated = (await updateResp.Content.ReadFromJsonAsync<UpdateWorkspaceContextResponse>())!;
        updated.EnabledModules.ShouldNotContain("FINANCE");
        updated.CurrentNotes.Count.ShouldBe(2);

        // Verify ModuleToggledIntegrationEvent published to real RabbitMQ
        var toggledMsg = await WaitForQueueMessageContainingAsync(channel, verifyQueue, ws.WorkspaceId.ToString());
        toggledMsg.ShouldContain("FINANCE");

        // Remove workspace note and verify detail resource reflects remaining member note
        var wsNoteId = updated.CurrentNotes.Single(n => n.MemberId is null).NoteId;
        var removeResp = await anaClient.PutAsJsonAsync($"/api/core/workspaces/{ws.WorkspaceId}/context", new UpdateWorkspaceContextCommand(
            Guid.NewGuid(),
            ws.WorkspaceId,
            NoteIdsToRemove: [wsNoteId]));
        removeResp.StatusCode.ShouldBe(HttpStatusCode.OK);

        var detail = await anaClient.GetFromJsonAsync<WorkspaceDetailResponse>($"/api/core/workspaces/{ws.WorkspaceId}");
        detail.ShouldNotBeNull();
        detail.WorkspaceNotes.ShouldBeEmpty();
        detail.Members.Single(m => m.MemberId == luis.MemberId).Notes.Count.ShouldBe(1);
    }

    private HttpClient CreateAuthenticatedClient(string userId, string email, string displayName)
    {
        var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            DevJwtTokenGenerator.GenerateToken(userId, email, displayName));
        return client;
    }

    private async Task PublishEventAsync<TEvent>(TEvent evt)
        where TEvent : IIntegrationEvent
    {
        var factory = new ConnectionFactory { Uri = new Uri(fixture.RabbitMq.GetConnectionString()) };
        await using var conn = await factory.CreateConnectionAsync();
        await using var ch = await conn.CreateChannelAsync();
        await ch.ExchangeDeclareAsync(RabbitMqOptions.DefaultExchangeName, ExchangeType.Topic, durable: true);

        var props = new BasicProperties
        {
            MessageId = evt.EventId.ToString(),
            Type = typeof(TEvent).Name,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
        };

        await ch.BasicPublishAsync(
            RabbitMqOptions.DefaultExchangeName,
            IntegrationEventRouting.ToRoutingKey<TEvent>(),
            mandatory: false,
            basicProperties: props,
            body: Encoding.UTF8.GetBytes(JsonSerializer.Serialize(evt, JsonOptions)));
    }

    private static async Task<string> WaitForQueueMessageContainingAsync(IChannel channel, string queueName, string needle)
    {
        for (var i = 0; i < 40; i++)
        {
            var delivered = await channel.BasicGetAsync(queueName, autoAck: true);
            if (delivered is not null)
            {
                var body = Encoding.UTF8.GetString(delivered.Body.Span);
                if (body.Contains(needle, StringComparison.Ordinal))
                {
                    return body;
                }
            }

            await Task.Delay(150);
        }

        throw new TimeoutException($"Timed out waiting for RabbitMQ message containing '{needle}'.");
    }
}
