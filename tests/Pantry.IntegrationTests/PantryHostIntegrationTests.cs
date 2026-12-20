using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Contracts;
using BuildingBlocks.Infrastructure.Auth;
using BuildingBlocks.Infrastructure.Messaging;
using BuildingBlocks.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pantry.Application.Features.ManageShoppingList;
using Pantry.Application.Features.ManageShoppingTrip;
using Pantry.Application.Features.ReadPantry;
using Pantry.Application.Features.UpsertPantryItems;
using Pantry.Infrastructure.Persistence;
using RabbitMQ.Client;
using Shouldly;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;

namespace Pantry.IntegrationTests;

public sealed class PantryHostFixture : IAsyncLifetime
{
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("pantrydb")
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
                    ["ConnectionStrings:pantrydb"] = Postgres.GetConnectionString(),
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
public sealed class PantryHostIntegrationTests(PantryHostFixture fixture) : IClassFixture<PantryHostFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task PantryHostShouldConsumeCoreEventsIdempotentlyAndPersistItemsWithIdempotencyReplay()
    {
        var workspaceId = Guid.NewGuid();
        var anaId = Guid.NewGuid();
        const string anaUserId = "pantry-int-ana-1";

        var createdEvt = new WorkspaceCreatedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            workspaceId,
            "Casa Despensa",
            "Europe/Madrid",
            [ModuleNames.Core, ModuleNames.Finance, ModuleNames.Pantry],
            [new InitialMemberSnapshot(anaId, "Ana", "ADMIN", "LINKED", anaUserId)]);

        // Publish twice to confirm Inbox deduplication
        await PublishEventAsync(createdEvt);
        await PublishEventAsync(createdEvt);
        await WaitForWorkspaceProjectionAsync(workspaceId, expectedPantryEnabled: true);

        using var client = CreateAuthenticatedClient(anaUserId);

        // Empty pantry returns OnboardingHint
        var initialInv = await client.GetFromJsonAsync<PantryInventoryResponse>(
            new Uri($"/api/pantry/workspaces/{workspaceId}/inventory", UriKind.Relative), JsonOptions);
        initialInv.ShouldNotBeNull();
        initialInv.Items.ShouldBeEmpty();
        initialInv.OnboardingHint.ShouldNotBeNullOrWhiteSpace();
        initialInv.IsFinanceEnabled.ShouldBeTrue();

        // Batch upsert with idempotency replay
        var idemKey = Guid.NewGuid();
        var cmd = new UpsertPantryItemsCommand(
            idemKey,
            workspaceId,
            [
                new PantryItemOperationInput("UPSERT", null, "Leche", "LOW", IsEssential: true, ExpiresOn: "2027-01-15", OnShoppingList: true, ShoppingListNote: "Entera"),
                new PantryItemOperationInput("UPSERT", null, "Arroz", "HIGH", IsEssential: true, ExpiresOn: null),
            ]);

        var firstResp = await client.PostAsJsonAsync(new Uri($"/api/pantry/workspaces/{workspaceId}/items", UriKind.Relative), cmd);
        firstResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var firstBody = await firstResp.Content.ReadFromJsonAsync<UpsertPantryItemsResponse>(JsonOptions);
        firstBody.ShouldNotBeNull();
        firstBody.CreatedCount.ShouldBe(2);

        var replayResp = await client.PostAsJsonAsync(new Uri($"/api/pantry/workspaces/{workspaceId}/items", UriKind.Relative), cmd);
        replayResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var replayBody = await replayResp.Content.ReadFromJsonAsync<UpsertPantryItemsResponse>(JsonOptions);
        replayBody.ShouldNotBeNull();
        replayBody.CreatedCount.ShouldBe(2);

        // Verify persisted state & Inbox deduplication
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PantryDbContext>();
        (await db.HouseholdItems.CountAsync(i => i.WorkspaceId == workspaceId)).ShouldBe(2);
        (await db.InboxMessages.CountAsync(m => m.EventId == createdEvt.EventId)).ShouldBe(1);
    }

    [Fact]
    public async Task ShoppingTripCompleteShouldUpdateInventoryShoppingListAndPublishOutboxEventToRabbitMq()
    {
        var workspaceId = Guid.NewGuid();
        var anaId = Guid.NewGuid();
        var luisId = Guid.NewGuid();
        const string anaUserId = "pantry-int-ana-2";

        await PublishEventAsync(new WorkspaceCreatedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            workspaceId,
            "Piso Compras",
            "Europe/Madrid",
            [ModuleNames.Core, ModuleNames.Finance, ModuleNames.Pantry],
            [
                new InitialMemberSnapshot(anaId, "Ana", "ADMIN", "LINKED", anaUserId),
                new InitialMemberSnapshot(luisId, "Luis", "MEMBER", "LINKED", "pantry-int-luis-2"),
            ]));
        await WaitForWorkspaceProjectionAsync(workspaceId, expectedPantryEnabled: true);

        using var client = CreateAuthenticatedClient(anaUserId);

        // 1) Add item to shopping list
        var listResp = await client.PostAsJsonAsync(
            new Uri($"/api/pantry/workspaces/{workspaceId}/shopping-list", UriKind.Relative),
            new ManageShoppingListCommand(Guid.NewGuid(), workspaceId, "ADD", [new ShoppingListItemInput(null, "Café", "Molido natural")]));
        listResp.StatusCode.ShouldBe(HttpStatusCode.OK);

        // 2) Start in-progress trip + add bought item
        var startResp = await client.PostAsJsonAsync(
            new Uri($"/api/pantry/workspaces/{workspaceId}/shopping-trips", UriKind.Relative),
            new ManageShoppingTripCommand(
                Guid.NewGuid(),
                workspaceId,
                "START",
                Title: "Compra Mercadona",
                StoreName: "Mercadona",
                Items: [new ShoppingTripItemInput(null, "Café", 6.50m)]));
        startResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var started = await startResp.Content.ReadFromJsonAsync<ManageShoppingTripResponse>(JsonOptions);
        started.ShouldNotBeNull();
        started.Trip.Status.ShouldBe("IN_PROGRESS");

        // Verify Café is now HIGH and removed from shopping list while trip is still IN_PROGRESS
        var midShopping = await client.GetFromJsonAsync<ShoppingStateResponse>(
            new Uri($"/api/pantry/workspaces/{workspaceId}/shopping", UriKind.Relative), JsonOptions);
        midShopping.ShouldNotBeNull();
        midShopping.ShoppingList.ShouldBeEmpty();
        midShopping.InProgressTrips.Count.ShouldBe(1);

        // 3) Complete trip with explicit payerAccount -> Outbox publishes ShoppingTripCompletedIntegrationEvent
        var completeResp = await client.PostAsJsonAsync(
            new Uri($"/api/pantry/workspaces/{workspaceId}/shopping-trips", UriKind.Relative),
            new ManageShoppingTripCommand(
                Guid.NewGuid(),
                workspaceId,
                "COMPLETE",
                TripId: started.Trip.TripId,
                TotalAmount: 42.30m,
                PayerAccount: anaId.ToString("D")));
        completeResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var completed = await completeResp.Content.ReadFromJsonAsync<ManageShoppingTripResponse>(JsonOptions);
        completed.ShouldNotBeNull();
        completed.FinanceEventPublished.ShouldBeTrue();
        completed.Trip.Status.ShouldBe("COMPLETED");

        // Wait for OutboxProcessor to mark ShoppingTripCompletedIntegrationEvent as processed
        await WaitForOutboxProcessedAsync(nameof(ShoppingTripCompletedIntegrationEvent), started.Trip.TripId.ToString("D"));
    }

    [Fact]
    public async Task ModuleToggleShouldGatePantryAccessAndAllowCompletingTripWithoutFinanceWhenFinanceDisabled()
    {
        var workspaceId = Guid.NewGuid();
        var anaId = Guid.NewGuid();
        const string anaUserId = "pantry-int-ana-3";

        await PublishEventAsync(new WorkspaceCreatedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            workspaceId,
            "Solo Despensa",
            "Europe/Madrid",
            [ModuleNames.Core, ModuleNames.Pantry],
            [new InitialMemberSnapshot(anaId, "Ana", "ADMIN", "LINKED", anaUserId)]));
        await WaitForWorkspaceProjectionAsync(workspaceId, expectedPantryEnabled: true);

        using var client = CreateAuthenticatedClient(anaUserId);

        // Finance is disabled -> completing trip needs no amount/payer
        var startResp = await client.PostAsJsonAsync(
            new Uri($"/api/pantry/workspaces/{workspaceId}/shopping-trips", UriKind.Relative),
            new ManageShoppingTripCommand(Guid.NewGuid(), workspaceId, "START", StoreName: "Panadería"));
        var started = await startResp.Content.ReadFromJsonAsync<ManageShoppingTripResponse>(JsonOptions);
        started.ShouldNotBeNull();

        var completeResp = await client.PostAsJsonAsync(
            new Uri($"/api/pantry/workspaces/{workspaceId}/shopping-trips", UriKind.Relative),
            new ManageShoppingTripCommand(Guid.NewGuid(), workspaceId, "COMPLETE", TripId: started.Trip.TripId));
        completeResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var completed = await completeResp.Content.ReadFromJsonAsync<ManageShoppingTripResponse>(JsonOptions);
        completed.ShouldNotBeNull();
        completed.FinanceEventPublished.ShouldBeFalse();

        // Disable PANTRY via ModuleToggled -> returns 403 MODULE_DISABLED
        await PublishEventAsync(new ModuleToggledIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow.AddSeconds(5),
            workspaceId,
            ModuleNames.Pantry,
            IsEnabled: false));
        await WaitForWorkspaceProjectionAsync(workspaceId, expectedPantryEnabled: false);

        var denied = await client.GetAsync(new Uri($"/api/pantry/workspaces/{workspaceId}/inventory", UriKind.Relative));
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var deniedText = await denied.Content.ReadAsStringAsync();
        deniedText.ShouldContain("MODULE_DISABLED");
    }

    private HttpClient CreateAuthenticatedClient(string userId)
    {
        var client = fixture.Factory.CreateClient();
        var jwt = DevJwtTokenGenerator.GenerateToken(userId, $"{userId}@example.com", userId);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    private async Task PublishEventAsync<TEvent>(TEvent integrationEvent)
        where TEvent : IIntegrationEvent
    {
        var factory = new ConnectionFactory { Uri = new Uri(fixture.RabbitMq.GetConnectionString()) };
        await using var conn = await factory.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(RabbitMqOptions.DefaultExchangeName, ExchangeType.Topic, durable: true, autoDelete: false);

        var routingKey = IntegrationEventRouting.ToRoutingKey<TEvent>();
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(integrationEvent, JsonOptions));
        var props = new BasicProperties
        {
            MessageId = integrationEvent.EventId.ToString("D"),
            Type = typeof(TEvent).Name,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
        };

        await channel.BasicPublishAsync(RabbitMqOptions.DefaultExchangeName, routingKey, mandatory: false, props, payload);
    }

    private async Task WaitForWorkspaceProjectionAsync(Guid workspaceId, bool expectedPantryEnabled)
    {
        for (var i = 0; i < 40; i++)
        {
            await using var scope = fixture.Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PantryDbContext>();
            var ws = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId);
            if (ws is not null && ws.IsPantryEnabled == expectedPantryEnabled)
            {
                return;
            }

            await Task.Delay(150);
        }

        throw new TimeoutException($"Workspace projection {workspaceId} did not reach IsPantryEnabled={expectedPantryEnabled}.");
    }

    private async Task WaitForOutboxProcessedAsync(string eventType, string payloadSubstring)
    {
        for (var i = 0; i < 40; i++)
        {
            await using var scope = fixture.Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PantryDbContext>();
            var processedMessages = await db.OutboxMessages.AsNoTracking()
                .Where(m => m.EventType == eventType && m.ProcessedAtUtc != null)
                .ToListAsync();
            if (processedMessages.Any(m => m.PayloadJson.Contains(payloadSubstring, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            await Task.Delay(150);
        }

        throw new TimeoutException($"Outbox event {eventType} containing '{payloadSubstring}' was not processed in time.");
    }
}
