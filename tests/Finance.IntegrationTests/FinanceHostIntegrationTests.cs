using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Contracts;
using BuildingBlocks.Infrastructure.Auth;
using BuildingBlocks.Infrastructure.Messaging;
using BuildingBlocks.Infrastructure.Persistence;
using Finance.Application.Features.ConfigureWorkspace;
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
        await PublishToRabbitMqAsync(createdEvent);

        using var anaClient = CreateAuthenticatedClient("user-ana", "ana@example.com", "Ana");
        var summary = await WaitForFinanceSummaryAsync(anaClient, workspaceId);
        summary.Currency.ShouldBe("EUR");
        summary.MemberBalances.Count.ShouldBe(2);

        // 1) Contribute to SHARED_POOL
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
        var contrib = (await contribResponse.Content.ReadFromJsonAsync<RecordSettlementResponse>())!;
        contrib.SharedPoolBalance.ShouldBe(2250m);
        contrib.UpdatedPaymentPlan.ShouldBeEmpty();

        // 2) Record expense paid from SHARED_POOL
        var poolExpenseResp = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/expenses",
            new RecordExpenseCommand(
                Guid.NewGuid(),
                workspaceId,
                "Mercadona",
                [new ExpensePayerInput(FinanceAccounts.SharedPool, 85m)],
                [new ExpenseLineInput("Compra común", 85m, "DEFAULT")]));

        poolExpenseResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var poolExpense = (await poolExpenseResp.Content.ReadFromJsonAsync<RecordExpenseResponse>())!;
        poolExpense.SharedPoolBalance.ShouldBe(2165m);
        poolExpense.UpdatedBalances.All(b => b.NetBalance == 0m).ShouldBeTrue();

        // 3) Personal-pocket expense + atomic void & replace
        var lightResp = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/expenses",
            new RecordExpenseCommand(
                Guid.NewGuid(),
                workspaceId,
                "Factura luz",
                [new ExpensePayerInput(FinanceAccounts.ForMember(anaId), 65m)],
                [new ExpenseLineInput("Luz mes", 65m, "EQUAL")]));

        lightResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var lightExpense = (await lightResp.Content.ReadFromJsonAsync<RecordExpenseResponse>())!;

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
        var corrected = (await correctResp.Content.ReadFromJsonAsync<VoidOrCorrectEntryResponse>())!;
        corrected.ReplacementEntryId.ShouldNotBeNull();
        corrected.UpdatedBalances.Single(b => b.MemberId == anaId).NetBalance.ShouldBe(28m);
        corrected.UpdatedBalances.Single(b => b.MemberId == luisId).NetBalance.ShouldBe(-28m);

        // 4) Recurring rule + MemberArchived auto-pause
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

        // 5) Archived member settles remaining balance
        var archivedSettle = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/settlements",
            new RecordSettlementCommand(
                Guid.NewGuid(),
                workspaceId,
                [new SettlementItemInput(FinanceAccounts.ForMember(luisId), FinanceAccounts.ForMember(anaId), 28m, "Liquidación final")]));

        archivedSettle.StatusCode.ShouldBe(HttpStatusCode.Created);
        var settled = (await archivedSettle.Content.ReadFromJsonAsync<RecordSettlementResponse>())!;
        settled.UpdatedPaymentPlan.ShouldBeEmpty();

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
        var inboxCount = await db.InboxMessages.CountAsync(x => x.EventId == createdEvent.EventId);
        inboxCount.ShouldBe(1);
    }

    [Fact]
    public async Task ConfigureWeightsMultipayerMixedTicketIdempotencyCurrencyLockAndOverpaymentWarningShouldWorkEndToEnd()
    {
        var workspaceId = Guid.NewGuid();
        var anaId = Guid.NewGuid();
        var luisId = Guid.NewGuid();
        var carlosId = Guid.NewGuid();

        await PublishToRabbitMqAsync(new WorkspaceCreatedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            workspaceId,
            "Piso Pesos",
            "Europe/Madrid",
            [ModuleNames.Core, ModuleNames.Finance],
            [
                new InitialMemberSnapshot(anaId, "Ana", "ADMIN", "LINKED", "user-ana-w"),
                new InitialMemberSnapshot(luisId, "Luis", "MEMBER", "MANAGED", null),
                new InitialMemberSnapshot(carlosId, "Carlos", "MEMBER", "MANAGED", null),
            ]));

        using var anaClient = CreateAuthenticatedClient("user-ana-w", "ana-w@example.com", "Ana");
        await WaitForFinanceSummaryAsync(anaClient, workspaceId);

        // Configure 60/40 weights between Ana and Luis (Carlos gets warning for weight 0)
        var cfgResp = await anaClient.PutAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/config",
            new ConfigureFinanceWorkspaceCommand(
                Guid.NewGuid(),
                workspaceId,
                "EUR",
                "WEIGHTS",
                [new MemberWeightItem(anaId, 60m), new MemberWeightItem(luisId, 40m)]));

        cfgResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var cfg = (await cfgResp.Content.ReadFromJsonAsync<ConfigureFinanceWorkspaceResponse>())!;
        cfg.DefaultSplitRule.ShouldBe("WEIGHTS");
        cfg.Warnings.ShouldContain(w => w.Contains("Carlos", StringComparison.Ordinal));
        cfg.Sample100Breakdown.Single(x => x.MemberId == anaId).AmountFor100.ShouldBe(60m);
        cfg.Sample100Breakdown.Single(x => x.MemberId == luisId).AmountFor100.ShouldBe(40m);

        // Multipayer mixed ticket with idempotencyKey replay
        var idemKey = Guid.NewGuid();
        var expenseCmd = new RecordExpenseCommand(
            idemKey,
            workspaceId,
            "Cena y compra mixta",
            [
                new ExpensePayerInput(FinanceAccounts.ForMember(anaId), 70m),
                new ExpensePayerInput(FinanceAccounts.ForMember(luisId), 30m),
            ],
            [
                new ExpenseLineInput("Común por pesos (60/40)", 50m, "DEFAULT"),
                new ExpenseLineInput("Solo Carlos", 20m, "EXACT", [new(carlosId, 20m)]),
                new ExpenseLineInput("Equitativo 3", 30m, "EQUAL"),
            ]);

        var exp1 = await anaClient.PostAsJsonAsync($"/api/finance/workspaces/{workspaceId}/expenses", expenseCmd);
        exp1.StatusCode.ShouldBe(HttpStatusCode.Created);
        var exp1Data = (await exp1.Content.ReadFromJsonAsync<RecordExpenseResponse>())!;

        var exp2 = await anaClient.PostAsJsonAsync($"/api/finance/workspaces/{workspaceId}/expenses", expenseCmd);
        exp2.StatusCode.ShouldBe(HttpStatusCode.Created);
        var exp2Data = (await exp2.Content.ReadFromJsonAsync<RecordExpenseResponse>())!;
        exp2Data.ExpenseId.ShouldBe(exp1Data.ExpenseId);

        // Changing currency after ledger entries exist -> 409 CURRENCY_CHANGE_FORBIDDEN
        var currencyChange = await anaClient.PutAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/config",
            new ConfigureFinanceWorkspaceCommand(Guid.NewGuid(), workspaceId, "USD", "EQUAL"));
        currencyChange.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await currencyChange.Content.ReadAsStringAsync()).ShouldContain("CURRENCY_CHANGE_FORBIDDEN");

        // Overpayment settlement by Carlos (owes 30, pays 50) -> succeeds with non-blocking warning
        var overpayResp = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/settlements",
            new RecordSettlementCommand(
                Guid.NewGuid(),
                workspaceId,
                [new SettlementItemInput(FinanceAccounts.ForMember(carlosId), FinanceAccounts.ForMember(anaId), 50m, "Adelanto")]));

        overpayResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var overpay = (await overpayResp.Content.ReadFromJsonAsync<RecordSettlementResponse>())!;
        overpay.Warnings.ShouldNotBeEmpty();
        overpay.UpdatedBalances.Single(b => b.MemberId == carlosId).NetBalance.ShouldBe(20m);
    }

    [Fact]
    public async Task RecurringRunDueModuleToggleAndShoppingTripCompletedEventShouldWorkIdempotently()
    {
        var workspaceId = Guid.NewGuid();
        var anaId = Guid.NewGuid();
        var luisId = Guid.NewGuid();

        await PublishToRabbitMqAsync(new WorkspaceCreatedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            workspaceId,
            "Piso Eventos",
            "Europe/Madrid",
            [ModuleNames.Core, ModuleNames.Finance],
            [
                new InitialMemberSnapshot(anaId, "Ana", "ADMIN", "LINKED", "user-ana-r"),
                new InitialMemberSnapshot(luisId, "Luis", "MEMBER", "MANAGED", null),
            ]));

        using var anaClient = CreateAuthenticatedClient("user-ana-r", "ana-r@example.com", "Ana");
        await WaitForFinanceSummaryAsync(anaClient, workspaceId);

        // 1) Create recurring rule due today and run RUN_DUE twice -> generates exactly 1 expense
        var dueDate = new DateOnly(2026, 12, 1);
        var createRuleResp = await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/recurring",
            new ManageRecurringExpensesCommand(
                Guid.NewGuid(),
                workspaceId,
                RecurringActions.Create,
                Title: "Internet fibra",
                Frequency: "MONTHLY",
                Interval: 1,
                NextRunDate: dueDate,
                Payers: [new ExpensePayerInput(FinanceAccounts.ForMember(anaId), 40m)],
                Lines: [new ExpenseLineInput("Fibra mensual", 40m, "EQUAL", [new(anaId), new(luisId)])]));
        createRuleResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var ruleId = (await createRuleResp.Content.ReadFromJsonAsync<ManageRecurringExpensesResponse>())!.AffectedRule!.RuleId;

        var run1 = await (await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/recurring",
            new ManageRecurringExpensesCommand(Guid.NewGuid(), workspaceId, RecurringActions.RunDue, AsOfDate: dueDate)))
            .Content.ReadFromJsonAsync<ManageRecurringExpensesResponse>();
        run1!.GeneratedExpenses.Count.ShouldBe(1);

        var run2 = await (await anaClient.PostAsJsonAsync(
            $"/api/finance/workspaces/{workspaceId}/recurring",
            new ManageRecurringExpensesCommand(Guid.NewGuid(), workspaceId, RecurringActions.RunDue, AsOfDate: dueDate)))
            .Content.ReadFromJsonAsync<ManageRecurringExpensesResponse>();
        run2!.GeneratedExpenses.ShouldBeEmpty();

        // Pause -> Resume -> Delete rule (must preserve previously generated expense)
        (await anaClient.PostAsJsonAsync($"/api/finance/workspaces/{workspaceId}/recurring",
            new ManageRecurringExpensesCommand(Guid.NewGuid(), workspaceId, RecurringActions.Pause, RuleId: ruleId))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anaClient.PostAsJsonAsync($"/api/finance/workspaces/{workspaceId}/recurring",
            new ManageRecurringExpensesCommand(Guid.NewGuid(), workspaceId, RecurringActions.Resume, RuleId: ruleId))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await anaClient.PostAsJsonAsync($"/api/finance/workspaces/{workspaceId}/recurring",
            new ManageRecurringExpensesCommand(Guid.NewGuid(), workspaceId, RecurringActions.DeleteRule, RuleId: ruleId))).StatusCode.ShouldBe(HttpStatusCode.OK);

        // 2) Publish ShoppingTripCompletedIntegrationEvent via RabbitMQ -> Finance creates expense automatically!
        var tripId = Guid.NewGuid();
        var shoppingEvt = new ShoppingTripCompletedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            workspaceId,
            tripId,
            "Compra Lidl",
            FinanceAccounts.ForMember(anaId),
            36m,
            [new ShoppingTripLineSnapshot("Despensa", 36m, "EQUAL", [anaId, luisId])]);

        await PublishToRabbitMqAsync(shoppingEvt);
        await PublishToRabbitMqAsync(shoppingEvt);

        FinanceLedgerResponse? ledgerWithShopping = null;
        for (var i = 0; i < 40; i++)
        {
            var current = await anaClient.GetFromJsonAsync<FinanceLedgerResponse>($"/api/finance/workspaces/{workspaceId}/ledger");
            if (current is not null && current.RecentExpenses.Any(e => e.SourceRef == $"shopping:{tripId:D}"))
            {
                ledgerWithShopping = current;
                break;
            }

            await Task.Delay(150);
        }

        ledgerWithShopping.ShouldNotBeNull();
        ledgerWithShopping.RecentExpenses.Count(e => e.SourceRef == $"shopping:{tripId:D}").ShouldBe(1);
        ledgerWithShopping.RecentExpenses.Count.ShouldBe(2); // 1 recurring + 1 shopping trip

        // 3) Disable FINANCE via ModuleToggledIntegrationEvent -> returns 409 MODULE_DISABLED; re-enabling preserves all 2 expenses!
        await PublishToRabbitMqAsync(new ModuleToggledIntegrationEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, workspaceId, ModuleNames.Finance, false));

        HttpStatusCode disabledStatus = HttpStatusCode.OK;
        for (var i = 0; i < 40; i++)
        {
            var probe = await anaClient.GetAsync(new Uri($"/api/finance/workspaces/{workspaceId}/summary", UriKind.Relative));
            if (probe.StatusCode == HttpStatusCode.Conflict)
            {
                disabledStatus = probe.StatusCode;
                (await probe.Content.ReadAsStringAsync()).ShouldContain("MODULE_DISABLED");
                break;
            }

            await Task.Delay(150);
        }

        disabledStatus.ShouldBe(HttpStatusCode.Conflict);

        await PublishToRabbitMqAsync(new ModuleToggledIntegrationEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, workspaceId, ModuleNames.Finance, true));

        var restored = await WaitForFinanceSummaryAsync(anaClient, workspaceId);
        restored.MemberBalances.Single(b => b.MemberId == anaId).NetBalance.ShouldBe(38m); // 20 + 18
    }

    private HttpClient CreateAuthenticatedClient(string userId, string email, string displayName)
    {
        var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            DevJwtTokenGenerator.GenerateToken(userId, email, displayName));
        return client;
    }

    private static async Task<FinanceSummaryResponse> WaitForFinanceSummaryAsync(HttpClient client, Guid workspaceId)
    {
        for (var i = 0; i < 40; i++)
        {
            var resp = await client.GetAsync(new Uri($"/api/finance/workspaces/{workspaceId}/summary", UriKind.Relative));
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                return (await resp.Content.ReadFromJsonAsync<FinanceSummaryResponse>())!;
            }

            await Task.Delay(150);
        }

        throw new TimeoutException($"Timed out waiting for Finance summary for workspace {workspaceId}.");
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
