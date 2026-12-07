using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Contracts;
using BuildingBlocks.Infrastructure.Auth;
using BuildingBlocks.Infrastructure.Messaging;
using BuildingBlocks.Infrastructure.Persistence;
using Finance.Application.Features.ManageRecurringExpenses;
using Finance.Application.Features.ReadFinance;
using Finance.Application.Features.RecordExpense;
using Finance.Application.Features.RecordSettlement;
using Finance.Application.Features.VoidOrCorrectEntry;
using Finance.Domain;
using Finance.Infrastructure.Persistence;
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

namespace Finance.IntegrationTests;

public sealed class FinanceHostFixture : IAsyncLifetime
{
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("financedb")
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
                    ["ConnectionStrings:financedb"] = Postgres.GetConnectionString(),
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
public sealed class FinanceHostIntegrationTests(FinanceHostFixture fixture) : IClassFixture<FinanceHostFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task FinanceHostShouldConsumeCoreEventsIdempotentlyViaInboxHandleSharedPoolMixedTicketAndVoidReplace()
    {
        var workspaceId = Guid.NewGuid();
        var anaId = Guid.NewGuid();
        var luisId = Guid.NewGuid();

        // Publish real WorkspaceCreatedIntegrationEvent twice (duplicate EventId) to real RabbitMQ -> test Inbox idempotency
        var createdEvent = new WorkspaceCreatedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            workspaceId,
            "Piso Pareja",
            "Europe/Madrid",
            [ModuleNames.Core, ModuleNames.Finance],
            [
                new InitialMemberSnapshot(anaId, "Ana", "ADMIN", "LINKED", "user-ana"),
                new InitialMemberSnapshot(luisId, "Luis", "MEMBER", "MANAGED", null),
            ]);

        await PublishToRabbitMqAsync(createdEvent);
        await PublishToRabbitMqAsync(createdEvent); // duplicate delivery must be skipped by Inbox

        // Wait until Finance consumes event and materializes local projection
        using var anaClient = fixture.Factory.CreateClient();
        anaClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            DevJwtTokenGenerator.GenerateToken("user-ana", "ana@example.com", "Ana"));

        FinanceSummaryResponse? summary = null;
        for (var i = 0; i < 40; i++)
        {
            var resp = await anaClient.GetAsync(new Uri($"/api/finance/workspaces/{workspaceId}/summary", UriKind.Relative));
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                summary = await resp.Content.ReadFromJsonAsync<FinanceSummaryResponse>();
                break;
            }

            await Task.Delay(150);
        }

        summary.ShouldNotBeNull();
        summary.Currency.ShouldBe("EUR");
        summary.MemberBalances.Count.ShouldBe(2);

        // 1) Contribute to SHARED_POOL (Ana 1000 EUR, Luis 1250 EUR)
        var contribResponse = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/settlements",
            new RecordSettlementCommand(
                Guid.NewGuid(),
                workspaceId,
                [
                    new SettlementItemInput(FinanceAccounts.ForMember(anaId), FinanceAccounts.SharedPool, 1000m, "50% nómina Ana"),
                    new SettlementItemInput(FinanceAccounts.ForMember(luisId), FinanceAccounts.SharedPool, 1250m, "50% nómina Luis"),
                ]));

        contribResponse.StatusCode.ShouldBe(HttpStatusCode.Created);
        var contrib = await contribResponse.Content.ReadFromJsonAsync<RecordSettlementResponse>();
        contrib.ShouldNotBeNull();
        contrib.SharedPoolBalance.ShouldBe(2250m);
        contrib.UpdatedPaymentPlan.ShouldBeEmpty();

        // 2) Record expense paid from SHARED_POOL (85 EUR) -> reduces pool without creating debt
        var poolExpenseResp = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/expenses",
            new RecordExpenseCommand(
                Guid.NewGuid(),
                workspaceId,
                "Mercadona",
                [new ExpensePayerInput(FinanceAccounts.SharedPool, 85m)],
                [new ExpenseLineInput("Compra común", 85m, "DEFAULT")]));

        poolExpenseResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var poolExpense = await poolExpenseResp.Content.ReadFromJsonAsync<RecordExpenseResponse>();
        poolExpense.ShouldNotBeNull();
        poolExpense.SharedPoolBalance.ShouldBe(2165m);
        poolExpense.UpdatedBalances.All(b => b.NetBalance == 0m).ShouldBeTrue();

        // 3) Record personal-pocket expense (65 EUR) and atomically void+replace with 56 EUR
        var lightResp = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/expenses",
            new RecordExpenseCommand(
                Guid.NewGuid(),
                workspaceId,
                "Factura luz",
                [new ExpensePayerInput(FinanceAccounts.ForMember(anaId), 65m)],
                [new ExpenseLineInput("Luz mes", 65m, "EQUAL")]));

        lightResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var lightExpense = await lightResp.Content.ReadFromJsonAsync<RecordExpenseResponse>();
        lightExpense.ShouldNotBeNull();

        var correctResp = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/entries/{lightExpense.ExpenseId}/void",
            new VoidOrCorrectEntryCommand(
                Guid.NewGuid(),
                workspaceId,
                lightExpense.ExpenseId,
                "Eran 56€, no 65€",
                ReplacementExpense: new ReplacementExpensePayload(
                    "Factura luz (corregida)",
                    [new ExpensePayerInput(FinanceAccounts.ForMember(anaId), 56m)],
                    [new ExpenseLineInput("Luz mes", 56m, "EQUAL")])));

        correctResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var corrected = await correctResp.Content.ReadFromJsonAsync<VoidOrCorrectEntryResponse>();
        corrected.ShouldNotBeNull();
        corrected.ReplacementEntryId.ShouldNotBeNull();
        corrected.UpdatedBalances.Single(b => b.MemberId == anaId).NetBalance.ShouldBe(28m);
        corrected.UpdatedBalances.Single(b => b.MemberId == luisId).NetBalance.ShouldBe(-28m);

        // 4) Create recurring rule and then publish MemberArchivedIntegrationEvent -> rule must auto-pause!
        var recurringResp = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/recurring",
            new ManageRecurringExpensesCommand(
                Guid.NewGuid(),
                workspaceId,
                RecurringActions.Create,
                Title: "Alquiler",
                Frequency: "MONTHLY",
                Interval: 1,
                NextRunDate: new DateOnly(2027, 1, 1),
                Payers: [new ExpensePayerInput(FinanceAccounts.ForMember(anaId), 900m)],
                Lines: [new ExpenseLineInput("Alquiler piso", 900m, "EQUAL", [new(anaId), new(luisId)])]));

        recurringResp.StatusCode.ShouldBe(HttpStatusCode.OK);

        await PublishToRabbitMqAsync(new MemberArchivedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            workspaceId,
            luisId,
            "Luis",
            HardDeleted: false));

        // Poll summary until auto-pause alert and archived-balance alert appear
        FinanceSummaryResponse? afterArchive = null;
        for (var i = 0; i < 40; i++)
        {
            var current = await anaClient.GetFromJsonAsync<FinanceSummaryResponse>($"/api/finance/workspaces/{workspaceId}/summary");
            if (current is not null && current.Alerts.Any(a => a.Contains("auto-pausada", StringComparison.OrdinalIgnoreCase)))
            {
                afterArchive = current;
                break;
            }

            await Task.Delay(150);
        }

        afterArchive.ShouldNotBeNull();
        afterArchive.Alerts.ShouldContain(a => a.Contains("Luis", StringComparison.OrdinalIgnoreCase));

        // 5) Archived member Luis CAN still settle pending 28 EUR balance!
        var archivedSettle = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/settlements",
            new RecordSettlementCommand(
                Guid.NewGuid(),
                workspaceId,
                [new SettlementItemInput(FinanceAccounts.ForMember(luisId), FinanceAccounts.ForMember(anaId), 28m, "Liquidación final")]));

        archivedSettle.StatusCode.ShouldBe(HttpStatusCode.Created);
        var settled = await archivedSettle.Content.ReadFromJsonAsync<RecordSettlementResponse>();
        settled.ShouldNotBeNull();
        settled.UpdatedPaymentPlan.ShouldBeEmpty();

        // Verify Inbox recorded the WorkspaceCreated event exactly once
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
        var inboxCount = await db.InboxMessages.CountAsync(x => x.EventId == createdEvent.EventId);
        inboxCount.ShouldBe(1);
    }

    private async Task PublishToRabbitMqAsync<TEvent>(TEvent evt)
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

        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(evt, JsonOptions));
        await ch.BasicPublishAsync(
            RabbitMqOptions.DefaultExchangeName,
            IntegrationEventRouting.ToRoutingKey<TEvent>(),
            mandatory: false,
            basicProperties: props,
            body: payload);
    }
}
