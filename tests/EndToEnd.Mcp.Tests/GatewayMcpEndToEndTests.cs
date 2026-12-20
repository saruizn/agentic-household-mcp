using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BuildingBlocks.Contracts;
using BuildingBlocks.Infrastructure.Auth;
using BuildingBlocks.Infrastructure.Messaging;
using BuildingBlocks.Infrastructure.Persistence;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using RabbitMQ.Client;
using Shouldly;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;

namespace EndToEnd.Mcp.Tests;

public sealed class FullStackMcpFixture : IAsyncLifetime
{
    private readonly List<Process> _processes = [];

    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("postgres")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public RabbitMqContainer RabbitMq { get; } = new RabbitMqBuilder("rabbitmq:3.13-management-alpine")
        .WithUsername("guest")
        .WithPassword("guest")
        .Build();

    public Uri GatewayBaseUri { get; private set; } = default!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(Postgres.StartAsync(), RabbitMq.StartAsync());

        await using (var conn = new NpgsqlConnection(Postgres.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var cmdCore = new NpgsqlCommand("CREATE DATABASE coredb;", conn);
            await cmdCore.ExecuteNonQueryAsync();
            await using var cmdFinance = new NpgsqlCommand("CREATE DATABASE financedb;", conn);
            await cmdFinance.ExecuteNonQueryAsync();
            await using var cmdPantry = new NpgsqlCommand("CREATE DATABASE pantrydb;", conn);
            await cmdPantry.ExecuteNonQueryAsync();
        }

        var pgBuilder = new NpgsqlConnectionStringBuilder(Postgres.GetConnectionString());
        pgBuilder.Database = "coredb";
        var coreConnString = pgBuilder.ConnectionString;
        pgBuilder.Database = "financedb";
        var financeConnString = pgBuilder.ConnectionString;
        pgBuilder.Database = "pantrydb";
        var pantryConnString = pgBuilder.ConnectionString;
        var rabbitConnString = RabbitMq.GetConnectionString();

        var corePort = GetFreeTcpPort();
        var financePort = GetFreeTcpPort();
        var pantryPort = GetFreeTcpPort();
        var gatewayPort = GetFreeTcpPort();

        var coreUrl = $"http://127.0.0.1:{corePort}";
        var financeUrl = $"http://127.0.0.1:{financePort}";
        var pantryUrl = $"http://127.0.0.1:{pantryPort}";
        var gatewayUrl = $"http://127.0.0.1:{gatewayPort}";
        GatewayBaseUri = new Uri(gatewayUrl);

        var outputDir = AppContext.BaseDirectory;

        StartHostProcess(
            Path.Combine(outputDir, "Core.Host.dll"),
            coreUrl,
            new Dictionary<string, string>
            {
                ["ConnectionStrings__coredb"] = coreConnString,
                ["ConnectionStrings__messaging"] = rabbitConnString,
                ["Database__AutoMigrate"] = "true",
                ["Messaging__EnableWorkers"] = "true",
                ["RabbitMq__OutboxPollInterval"] = "00:00:00.200",
            });

        StartHostProcess(
            Path.Combine(outputDir, "Finance.Host.dll"),
            financeUrl,
            new Dictionary<string, string>
            {
                ["ConnectionStrings__financedb"] = financeConnString,
                ["ConnectionStrings__messaging"] = rabbitConnString,
                ["Database__AutoMigrate"] = "true",
                ["Messaging__EnableWorkers"] = "true",
                ["RabbitMq__OutboxPollInterval"] = "00:00:00.200",
            });

        StartHostProcess(
            Path.Combine(outputDir, "Pantry.Host.dll"),
            pantryUrl,
            new Dictionary<string, string>
            {
                ["ConnectionStrings__pantrydb"] = pantryConnString,
                ["ConnectionStrings__messaging"] = rabbitConnString,
                ["Database__AutoMigrate"] = "true",
                ["Messaging__EnableWorkers"] = "true",
                ["RabbitMq__OutboxPollInterval"] = "00:00:00.200",
            });

        StartHostProcess(
            Path.Combine(outputDir, "Gateway.dll"),
            gatewayUrl,
            new Dictionary<string, string>
            {
                ["Playground__EnableDevTokens"] = "true",
                ["Services__core-host__http__0"] = coreUrl,
                ["Services__finance-host__http__0"] = financeUrl,
                ["Services__pantry-host__http__0"] = pantryUrl,
                ["ReverseProxy__Routes__coreApi__ClusterId"] = "coreCluster",
                ["ReverseProxy__Routes__coreApi__Match__Path"] = "/api/core/{**catch-all}",
                ["ReverseProxy__Routes__financeApi__ClusterId"] = "financeCluster",
                ["ReverseProxy__Routes__financeApi__Match__Path"] = "/api/finance/{**catch-all}",
                ["ReverseProxy__Routes__pantryApi__ClusterId"] = "pantryCluster",
                ["ReverseProxy__Routes__pantryApi__Match__Path"] = "/api/pantry/{**catch-all}",
                ["ReverseProxy__Clusters__coreCluster__Destinations__coreHost__Address"] = coreUrl,
                ["ReverseProxy__Clusters__financeCluster__Destinations__financeHost__Address"] = financeUrl,
                ["ReverseProxy__Clusters__pantryCluster__Destinations__pantryHost__Address"] = pantryUrl,
            });

        await Task.WhenAll(
            WaitForHealthyAsync(new Uri($"{coreUrl}/health")),
            WaitForHealthyAsync(new Uri($"{financeUrl}/health")),
            WaitForHealthyAsync(new Uri($"{pantryUrl}/health")),
            WaitForHealthyAsync(new Uri($"{gatewayUrl}/health")));
    }

    public async Task DisposeAsync()
    {
        foreach (var proc in _processes)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync();
                }
            }
            catch
            {
                // Ignore cleanup races
            }
            finally
            {
                proc.Dispose();
            }
        }

        await Task.WhenAll(Postgres.DisposeAsync().AsTask(), RabbitMq.DisposeAsync().AsTask());
    }

    private void StartHostProcess(string dllPath, string url, Dictionary<string, string> envVars)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\" --urls \"{url}\"")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
        foreach (var kv in envVars)
        {
            psi.Environment[kv.Key] = kv.Value;
        }

        var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {dllPath}");
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _processes.Add(proc);
    }

    private static async Task WaitForHealthyAsync(Uri healthUri)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (var i = 0; i < 60; i++)
        {
            try
            {
                var resp = await http.GetAsync(healthUri);
                if (resp.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
            }
            catch
            {
                // Host still booting
            }

            await Task.Delay(250);
        }

        throw new TimeoutException($"Host did not become healthy at {healthUri}");
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

[Trait("Category", "E2E")]
public sealed class GatewayMcpEndToEndTests(FullStackMcpFixture fixture) : IClassFixture<FullStackMcpFixture>
{
    private static readonly string[] CoreOnlyModules = ["CORE"];
    private static readonly string[] CoreAndFinanceModules = ["CORE", "FINANCE"];
    private static readonly string[] LuisOnlyAlias = ["Luis"];
    private static readonly string[] LuisAndCarlosAliases = ["Luis", "Carlos"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Scenario1GatewayAuthPlaygroundCatalogSharedPoolErrorContractAndYarpShouldWorkEndToEnd()
    {
        // 1) Unauthenticated /mcp rejected with 401
        using var anonHttp = new HttpClient { BaseAddress = fixture.GatewayBaseUri };
        using var unauthReq = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        unauthReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        unauthReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var unauthResp = await anonHttp.SendAsync(unauthReq);
        unauthResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // 2) Playground UI served at /
        var playgroundHtml = await anonHttp.GetStringAsync(new Uri("/", UriKind.Relative));
        playgroundHtml.ShouldContain("Agentic Household MCP");

        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s1-ana", "ana@example.com", "Ana");
        await using var mcpClient = await CreateMcpClientAsync(anaJwt);

        // 3) Brand-new user with 0 workspaces starts lightweight with Core (4) tools (< 15)
        var initialTools = await mcpClient.ListToolsAsync();
        initialTools.Count.ShouldBe(4);
        initialTools.Count.ShouldBeLessThan(15);

        // 4) Create workspace + wait for Outbox -> RabbitMQ -> Finance Inbox sync (implicit unlock of FINANCE)
        var (workspaceId, anaMemberId, members) = await CreateSyncedWorkspaceAsync(mcpClient, "Piso E2E SharedPool", "Ana", LuisOnlyAlias);
        var luisMemberId = members["Luis"];

        var tools = await mcpClient.ListToolsAsync();
        tools.Count.ShouldBe(9);
        tools.Count.ShouldBeLessThan(15);

        // 5) Couple SHARED_POOL contributions + common grocery expense -> 0 personal debt
        var contrib = await mcpClient.CallToolAsync("record_settlement", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["settlements"] = new[]
            {
                new { fromAccount = anaMemberId.ToString(), toAccount = "SHARED_POOL", amount = 1000m, note = "50% nómina Ana" },
                new { fromAccount = luisMemberId.ToString(), toAccount = "SHARED_POOL", amount = 1200m, note = "50% nómina Luis" },
            },
        });
        contrib.IsError.ShouldNotBe(true);

        var grocery = await mcpClient.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Súper semanal",
            ["payers"] = new[] { new { account = "SHARED_POOL", amount = 85m } },
            ["lines"] = new[] { new { description = "Compra común", amount = 85m, splitMode = "DEFAULT" } },
        });
        grocery.IsError.ShouldNotBe(true);

        // 6) Deliberate mismatch error contract
        var errorResult = await mcpClient.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Ticket descuadrado",
            ["payers"] = new[] { new { account = anaMemberId.ToString(), amount = 50m } },
            ["lines"] = new[] { new { description = "Cena", amount = 60m, splitMode = "EQUAL" } },
        });
        errorResult.IsError.ShouldBe(true);
        var errText = errorResult.Content.OfType<TextContentBlock>().Single().Text;
        errText.ShouldContain("[EXPENSE_AMOUNT_MISMATCH]");
        errText.ShouldContain("Siguiente paso sugerido:");

        // 7) Verify final Finance summary + YARP reverse proxy
        using var summaryDoc = await ReadJsonResourceAsync(mcpClient, $"finance://workspaces/{workspaceId}/summary");
        summaryDoc.RootElement.GetProperty("sharedPoolBalance").GetDecimal().ShouldBe(2115m);
        summaryDoc.RootElement.GetProperty("suggestedPaymentPlan").GetArrayLength().ShouldBe(0);

        using var authHttp = new HttpClient { BaseAddress = fixture.GatewayBaseUri };
        authHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", anaJwt);
        (await authHttp.GetAsync(new Uri("/api/core/context/me", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await authHttp.GetAsync(new Uri($"/api/finance/workspaces/{workspaceId}/summary", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Scenario2MultiUserInviteClaimRoleGovernanceUnlinkAndIdempotencyReplayOverMcp()
    {
        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s2-ana", "ana2@example.com", "Ana");
        var luisJwt = DevJwtTokenGenerator.GenerateToken("e2e-s2-luis", "luis2@example.com", "Luis");
        await using var anaMcp = await CreateMcpClientAsync(anaJwt);
        await using var luisMcp = await CreateMcpClientAsync(luisJwt);

        // Idempotent create_workspace replay with identical key returns identical workspaceId
        var idemKey = Guid.NewGuid().ToString();
        var createArgs = new Dictionary<string, object?>
        {
            ["idempotencyKey"] = idemKey,
            ["name"] = "Piso MultiUser",
            ["timeZone"] = "Europe/Madrid",
            ["creatorAlias"] = "Ana",
            ["initialModules"] = CoreAndFinanceModules,
            ["initialMemberAliases"] = LuisOnlyAlias,
        };
        var first = await anaMcp.CallToolAsync("create_workspace", createArgs);
        var replay = await anaMcp.CallToolAsync("create_workspace", createArgs);
        first.IsError.ShouldNotBe(true);
        replay.IsError.ShouldNotBe(true);

        using var meDoc = await ReadJsonResourceAsync(anaMcp, "core://context/me");
        meDoc.RootElement.GetProperty("workspaces").GetArrayLength().ShouldBe(1);
        var workspaceId = meDoc.RootElement.GetProperty("workspaces")[0].GetProperty("workspaceId").GetGuid();

        using var wsDoc = await ReadJsonResourceAsync(anaMcp, $"core://workspaces/{workspaceId}");
        var luisMemberId = wsDoc.RootElement.GetProperty("members").EnumerateArray()
            .Single(m => m.GetProperty("alias").GetString() == "Luis")
            .GetProperty("memberId").GetGuid();

        // Ana generates invite for MANAGED Luis
        var genRes = await anaMcp.CallToolAsync("manage_member_link", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["action"] = "GENERATE_INVITE",
            ["workspaceId"] = workspaceId.ToString(),
            ["memberId"] = luisMemberId.ToString(),
        });
        genRes.IsError.ShouldNotBe(true);
        var inviteCode = ExtractStructuredProperty(genRes, "inviteCode");
        inviteCode.ShouldNotBeNullOrWhiteSpace();

        // Luis claims invite from his own McpClient -> MANAGED -> LINKED
        var claimRes = await luisMcp.CallToolAsync("manage_member_link", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["action"] = "CLAIM_INVITE",
            ["inviteCode"] = inviteCode,
        });
        claimRes.IsError.ShouldNotBe(true);
        claimRes.Content.OfType<TextContentBlock>().Single().Text.ShouldContain("LINKED");

        // Wait for MemberLinkedIntegrationEvent to propagate to Finance so Luis can read Finance summary directly!
        await WaitForFinanceResourceSuccessAsync(luisMcp, $"finance://workspaces/{workspaceId}/summary");

        // Promote Luis to ADMIN and then unlink Luis back to MANAGED
        var roleRes = await anaMcp.CallToolAsync("upsert_workspace_members", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["operations"] = new object[]
            {
                new { action = "CHANGE_ROLE", memberId = luisMemberId.ToString(), role = "ADMIN" },
                new { action = "UNLINK_USER", memberId = luisMemberId.ToString() },
            },
        });
        roleRes.IsError.ShouldNotBe(true);
        roleRes.Content.OfType<TextContentBlock>().Single().Text.ShouldContain("UNLINKED_TO_MANAGED");
    }

    [Fact]
    public async Task Scenario3ConfigureWeightsMultipayerMixedTicketAndAtomicVoidReplaceWithLedgerAudit()
    {
        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s3-ana", "ana3@example.com", "Ana");
        await using var anaMcp = await CreateMcpClientAsync(anaJwt);

        var (workspaceId, anaId, members) = await CreateSyncedWorkspaceAsync(anaMcp, "Piso Ticket Mixto", "Ana", LuisAndCarlosAliases);
        var luisId = members["Luis"];
        var carlosId = members["Carlos"];

        // Configure 60/40 weights between Ana & Luis
        var cfgRes = await anaMcp.CallToolAsync("configure_finance_workspace", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["currency"] = "EUR",
            ["defaultSplitRule"] = "WEIGHTS",
            ["defaultWeights"] = new[]
            {
                new { memberId = anaId.ToString(), weight = 60m },
                new { memberId = luisId.ToString(), weight = 40m },
            },
        });
        cfgRes.IsError.ShouldNotBe(true);

        // Record multipayer mixed ticket (95 EUR: Ana paid 65, Luis paid 30)
        var expRes = await anaMcp.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Súper mixto",
            ["payers"] = new[]
            {
                new { account = anaId.ToString(), amount = 65m },
                new { account = luisId.ToString(), amount = 30m },
            },
            ["lines"] = new object[]
            {
                new { description = "Comida común (pesos)", amount = 50m, splitMode = "DEFAULT" },
                new { description = "Capricho Carlos", amount = 15m, splitMode = "EXACT", participants = new[] { new { memberId = carlosId.ToString(), weightOrAmount = 15m } } },
                new { description = "Bebidas 3", amount = 30m, splitMode = "EQUAL" },
            },
        });
        expRes.IsError.ShouldNotBe(true);
        var originalExpenseId = ExtractStructuredProperty(expRes, "expenseId");

        // Atomic void + replacement correction via void_or_correct_entry (correcting total to 80 EUR equal)
        var voidRes = await anaMcp.CallToolAsync("void_or_correct_entry", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["entryId"] = originalExpenseId,
            ["reason"] = "Ticket corregido tras devolución",
            ["replacementExpense"] = new
            {
                title = "Súper corregido",
                payers = new[] { new { account = anaId.ToString(), amount = 90m } },
                lines = new[] { new { description = "Compra corregida", amount = 90m, splitMode = "EQUAL" } },
            },
        });
        voidRes.IsError.ShouldNotBe(true);

        // Verify append-only ledger shows BOTH VOIDED original and ACTIVE replacement linked together
        using var ledgerDoc = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/ledger");
        var expenses = ledgerDoc.RootElement.GetProperty("recentExpenses").EnumerateArray().ToList();
        expenses.Count.ShouldBe(2);
        expenses.ShouldContain(e => e.GetProperty("status").GetString() == "VOIDED" && e.GetProperty("replacedByEntryId").GetString() != null);
        expenses.ShouldContain(e => e.GetProperty("status").GetString() == "ACTIVE" && e.GetProperty("replacesEntryId").GetString() == originalExpenseId);

        using var summaryDoc = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");
        var anaBalance = summaryDoc.RootElement.GetProperty("memberBalances").EnumerateArray()
            .Single(m => m.GetProperty("alias").GetString() == "Ana")
            .GetProperty("netBalance").GetDecimal();
        anaBalance.ShouldBe(60m); // paid 90, share 30 -> +60
    }

    [Fact]
    public async Task Scenario4RecurringExpenseRunDueCoreArchiveAutoPauseAndArchivedMemberSettlement()
    {
        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s4-ana", "ana4@example.com", "Ana");
        await using var anaMcp = await CreateMcpClientAsync(anaJwt);

        var (workspaceId, anaId, members) = await CreateSyncedWorkspaceAsync(anaMcp, "Piso Recurrentes", "Ana", LuisOnlyAlias);
        var luisId = members["Luis"];

        // Create monthly rent recurring rule & run RUN_DUE
        var createRec = await anaMcp.CallToolAsync("manage_recurring_expenses", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["action"] = "CREATE",
            ["title"] = "Alquiler mensual",
            ["frequency"] = "MONTHLY",
            ["interval"] = 1,
            ["nextRunDate"] = "2026-12-01",
            ["payers"] = new[] { new { account = anaId.ToString(), amount = 800m } },
            ["lines"] = new[] { new { description = "Alquiler", amount = 800m, splitMode = "EQUAL", participants = new[] { new { memberId = anaId.ToString() }, new { memberId = luisId.ToString() } } } },
        });
        createRec.IsError.ShouldNotBe(true);

        var runDue = await anaMcp.CallToolAsync("manage_recurring_expenses", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["action"] = "RUN_DUE",
            ["asOfDate"] = "2026-12-01",
        });
        runDue.IsError.ShouldNotBe(true);
        runDue.Content.OfType<TextContentBlock>().Single().Text.ShouldContain("Alquiler mensual");

        // Archive Luis in Core (with forceArchive=true to guarantee soft ARCHIVED) -> RabbitMQ auto-pauses rule in Finance!
        var archiveRes = await anaMcp.CallToolAsync("upsert_workspace_members", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["operations"] = new[] { new { action = "ARCHIVE", memberId = luisId.ToString(), forceArchive = true } },
        });
        archiveRes.IsError.ShouldNotBe(true);
        archiveRes.Content.OfType<TextContentBlock>().Single().Text.ShouldContain("[ADVERTENCIA]");

        // Wait until Finance summary surfaces auto-pause & archived member pending debt alerts
        JsonDocument? alertedSummary = null;
        for (var i = 0; i < 40; i++)
        {
            var doc = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");
            var alerts = doc.RootElement.GetProperty("alerts").EnumerateArray().Select(a => a.GetString() ?? "").ToList();
            if (alerts.Any(a => a.Contains("auto-pausada", StringComparison.OrdinalIgnoreCase)))
            {
                alertedSummary = doc;
                break;
            }

            doc.Dispose();
            await Task.Delay(200);
        }

        alertedSummary.ShouldNotBeNull();
        alertedSummary.Dispose();

        // Archived Luis CAN settle his 400 EUR pending rent balance!
        var settleRes = await anaMcp.CallToolAsync("record_settlement", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["settlements"] = new[] { new { fromAccount = luisId.ToString(), toAccount = anaId.ToString(), amount = 400m, note = "Alquiler final" } },
        });
        settleRes.IsError.ShouldNotBe(true);

        using var finalSummary = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");
        finalSummary.RootElement.GetProperty("suggestedPaymentPlan").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Scenario5ModuleToggleDisablesAndRestoresFinanceWithSharedNotesViaCore()
    {
        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s5-ana", "ana5@example.com", "Ana");
        await using var anaMcp = await CreateMcpClientAsync(anaJwt);

        var (workspaceId, anaId, members) = await CreateSyncedWorkspaceAsync(anaMcp, "Piso Modulos", "Ana", LuisOnlyAlias);
        var luisId = members["Luis"];

        // Record an expense before disabling FINANCE
        var expRes = await anaMcp.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Wifi",
            ["payers"] = new[] { new { account = anaId.ToString(), amount = 30m } },
            ["lines"] = new[] { new { description = "Fibra", amount = 30m, splitMode = "EQUAL" } },
        });
        expRes.IsError.ShouldNotBe(true);

        // Disable FINANCE and add shared workspace + member notes via update_workspace_context
        var disableRes = await anaMcp.CallToolAsync("update_workspace_context", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["moduleToggles"] = new[] { new { moduleName = "FINANCE", isEnabled = false } },
            ["notesToAdd"] = new object[]
            {
                new { content = "Reciclaje separado por colores" },
                new { content = "Luis es vegetariano", memberId = luisId.ToString() },
            },
        });
        disableRes.IsError.ShouldNotBe(true);

        // Wait until Finance reflects MODULE_DISABLED (polling read-only resource first so no stray write lands before RabbitMQ sync)
        var summaryDisabled = false;
        for (var i = 0; i < 40; i++)
        {
            using var doc = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");
            if (doc.RootElement.TryGetProperty("error", out var errProp) &&
                (errProp.GetString()?.Contains("[MODULE_DISABLED]", StringComparison.Ordinal) ?? false))
            {
                summaryDisabled = true;
                break;
            }

            await Task.Delay(150);
        }

        summaryDisabled.ShouldBeTrue();

        var writeWhileDisabled = await anaMcp.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Debe fallar",
            ["payers"] = new[] { new { account = anaId.ToString(), amount = 10m } },
            ["lines"] = new[] { new { description = "Test", amount = 10m, splitMode = "EQUAL" } },
        });
        writeWhileDisabled.IsError.ShouldBe(true);
        writeWhileDisabled.Content.OfType<TextContentBlock>().Single().Text.ShouldContain("[MODULE_DISABLED]");

        // Re-enable FINANCE -> historical Wifi expense (15 EUR net) is preserved intact!
        var enableRes = await anaMcp.CallToolAsync("update_workspace_context", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["moduleToggles"] = new[] { new { moduleName = "FINANCE", isEnabled = true } },
        });
        enableRes.IsError.ShouldNotBe(true);

        using var restoredDoc = await WaitForFinanceResourceSuccessAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");
        var anaNet = restoredDoc.RootElement.GetProperty("memberBalances").EnumerateArray()
            .Single(m => m.GetProperty("alias").GetString() == "Ana")
            .GetProperty("netBalance").GetDecimal();
        anaNet.ShouldBe(15m);

        using var coreWs = await ReadJsonResourceAsync(anaMcp, $"core://workspaces/{workspaceId}");
        coreWs.RootElement.GetProperty("workspaceNotes").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task Scenario6CrossModuleShoppingTripCompletedAndPersonalExpenseOnSharedPoolCardRepayment()
    {
        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s6-ana", "ana6@example.com", "Ana");
        await using var anaMcp = await CreateMcpClientAsync(anaJwt);

        var (workspaceId, anaId, members) = await CreateSyncedWorkspaceAsync(anaMcp, "Piso Compras", "Ana", LuisOnlyAlias);
        var luisId = members["Luis"];

        // 1) Simulate future Pantry module publishing ShoppingTripCompletedIntegrationEvent onto live RabbitMQ
        var tripId = Guid.NewGuid();
        await PublishRabbitMqEventAsync(new ShoppingTripCompletedIntegrationEvent(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            workspaceId,
            tripId,
            "Compra Mercadona (Pantry)",
            anaId.ToString("D"),
            50m,
            [new ShoppingTripLineSnapshot("Despensa común", 50m, "EQUAL", [anaId, luisId])]));

        // Wait for Finance to materialize the automatic expense and inspect via Gateway /mcp ledger
        JsonDocument? ledgerDoc = null;
        for (var i = 0; i < 40; i++)
        {
            var doc = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/ledger");
            if (doc.RootElement.GetProperty("recentExpenses").EnumerateArray()
                .Any(e => e.GetProperty("sourceRef").GetString() == $"shopping:{tripId:D}"))
            {
                ledgerDoc = doc;
                break;
            }

            doc.Dispose();
            await Task.Delay(200);
        }

        ledgerDoc.ShouldNotBeNull();
        ledgerDoc.Dispose();

        // 2) Personal expense paid with SHARED_POOL card -> creates Ana -> SHARED_POOL repayment suggestion, then repaid!
        var personalPool = await anaMcp.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Farmacia personal Ana (tarjeta común)",
            ["payers"] = new[] { new { account = "SHARED_POOL", amount = 20m } },
            ["lines"] = new[] { new { description = "Solo Ana", amount = 20m, splitMode = "EXACT", participants = new[] { new { memberId = anaId.ToString(), weightOrAmount = 20m } } } },
        });
        personalPool.IsError.ShouldNotBe(true);

        using var midSummary = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");
        midSummary.RootElement.GetProperty("suggestedPaymentPlan").EnumerateArray()
            .ShouldContain(t => t.GetProperty("fromAccount").GetString() == anaId.ToString("D") &&
                                t.GetProperty("toAccount").GetString() == "SHARED_POOL" &&
                                t.GetProperty("amount").GetDecimal() == 20m);

        var repayRes = await anaMcp.CallToolAsync("record_settlement", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["settlements"] = new[] { new { fromAccount = anaId.ToString(), toAccount = "SHARED_POOL", amount = 20m, note = "Reposición farmacia" } },
        });
        repayRes.IsError.ShouldNotBe(true);

        using var afterRepay = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");
        afterRepay.RootElement.GetProperty("sharedPoolBalance").GetDecimal().ShouldBe(0m);
        afterRepay.RootElement.GetProperty("suggestedPaymentPlan").EnumerateArray()
            .Any(t => t.GetProperty("toAccount").GetString() == "SHARED_POOL")
            .ShouldBeFalse();
    }

    [Fact]
    public async Task Scenario7CoreAddOrUpdateNoteRemovalAndAllNegativeRbacAndGovernanceErrorContracts()
    {
        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s7-ana", "ana7@example.com", "Ana");
        var luisJwt = DevJwtTokenGenerator.GenerateToken("e2e-s7-luis", "luis7@example.com", "Luis");
        var strangerJwt = DevJwtTokenGenerator.GenerateToken("e2e-s7-stranger", "stranger@example.com", "Stranger");

        await using var anaMcp = await CreateMcpClientAsync(anaJwt);
        await using var luisMcp = await CreateMcpClientAsync(luisJwt);
        await using var strangerMcp = await CreateMcpClientAsync(strangerJwt);

        // 1) Validation errors: empty idempotencyKey & empty workspace name
        var emptyKey = await anaMcp.CallToolAsync("create_workspace", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.Empty.ToString(),
            ["name"] = "Invalido",
        });
        AssertMcpErrorCode(emptyKey, "VALIDATION_ERROR");

        var emptyName = await anaMcp.CallToolAsync("create_workspace", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["name"] = "   ",
        });
        AssertMcpErrorCode(emptyName, "VALIDATION_ERROR");

        // Create workspace with Ana + Luis
        var (workspaceId, anaId, members) = await CreateSyncedWorkspaceAsync(anaMcp, "Piso Negative Core", "Ana", LuisOnlyAlias);
        var luisId = members["Luis"];

        // 2) CU-CORE-02: Idempotent ADD_OR_UPDATE post-creation ("Marta" new, then "  márta  " updates existing without duplicating)
        var addMarta = await anaMcp.CallToolAsync("upsert_workspace_members", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["operations"] = new object[]
            {
                new { action = "ADD_OR_UPDATE", alias = "Marta" },
                new { action = "ADD_OR_UPDATE", alias = "  márta  " },
            },
        });
        addMarta.IsError.ShouldNotBe(true);
        var addMartaText = addMarta.Content.OfType<TextContentBlock>().Single().Text;
        addMartaText.ShouldContain("CREATED_MANAGED");
        addMartaText.ShouldContain("UPDATED_EXISTING");

        // Verify MemberAddedIntegrationEvent propagated Marta into Finance projection
        var martaSyncedInFinance = false;
        for (var i = 0; i < 40; i++)
        {
            using var finDoc = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");
            if (finDoc.RootElement.GetProperty("memberBalances").EnumerateArray()
                .Any(m => m.GetProperty("alias").GetString()!.Equals("márta", StringComparison.OrdinalIgnoreCase)))
            {
                martaSyncedInFinance = true;
                break;
            }

            await Task.Delay(150);
        }

        martaSyncedInFinance.ShouldBeTrue();

        // 3) Invite negative paths: invalid code, already linked target, and double claim
        var badCode = await luisMcp.CallToolAsync("manage_member_link", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["action"] = "CLAIM_INVITE",
            ["inviteCode"] = "XXXX-9999",
        });
        AssertMcpErrorCode(badCode, "INVITE_NOT_FOUND");

        var inviteLinkedTarget = await anaMcp.CallToolAsync("manage_member_link", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["action"] = "GENERATE_INVITE",
            ["workspaceId"] = workspaceId.ToString(),
            ["memberId"] = anaId.ToString(),
        });
        AssertMcpErrorCode(inviteLinkedTarget, "MEMBER_ALREADY_LINKED");

        var genLuis = await anaMcp.CallToolAsync("manage_member_link", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["action"] = "GENERATE_INVITE",
            ["workspaceId"] = workspaceId.ToString(),
            ["memberId"] = luisId.ToString(),
        });
        var luisCode = ExtractStructuredProperty(genLuis, "inviteCode");

        var claimLuis = await luisMcp.CallToolAsync("manage_member_link", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["action"] = "CLAIM_INVITE",
            ["inviteCode"] = luisCode,
        });
        claimLuis.IsError.ShouldNotBe(true);

        var doubleClaim = await strangerMcp.CallToolAsync("manage_member_link", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["action"] = "CLAIM_INVITE",
            ["inviteCode"] = luisCode,
        });
        AssertMcpErrorCode(doubleClaim, "INVITE_ALREADY_CLAIMED");

        // 4) RBAC & Outsider isolation: stranger and non-admin Luis rejected with [FORBIDDEN]
        using var strangerWs = await ReadJsonResourceAsync(strangerMcp, $"core://workspaces/{workspaceId}");
        strangerWs.RootElement.GetProperty("error").GetString()!.ShouldContain("[FORBIDDEN]");

        var luisToggleForbidden = await luisMcp.CallToolAsync("update_workspace_context", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["moduleToggles"] = new[] { new { moduleName = "FINANCE", isEnabled = false } },
        });
        AssertMcpErrorCode(luisToggleForbidden, "FORBIDDEN");

        var luisArchiveForbidden = await luisMcp.CallToolAsync("upsert_workspace_members", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["operations"] = new[] { new { action = "ARCHIVE", memberId = anaId.ToString() } },
        });
        AssertMcpErrorCode(luisArchiveForbidden, "FORBIDDEN");

        // 5) Governance & Context negative paths: disable CORE, missing note, last admin, last linked admin, archived alias conflict
        var disableCore = await anaMcp.CallToolAsync("update_workspace_context", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["moduleToggles"] = new[] { new { moduleName = "CORE", isEnabled = false } },
        });
        AssertMcpErrorCode(disableCore, "CORE_MODULE_CANNOT_BE_DISABLED");

        var removeMissingNote = await anaMcp.CallToolAsync("update_workspace_context", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["noteIdsToRemove"] = new[] { Guid.NewGuid().ToString() },
        });
        AssertMcpErrorCode(removeMissingNote, "NOTE_NOT_FOUND");

        // Add note and then delete it via noteIdsToRemove (completes CU-CORE-04 E2E)
        var addNote = await anaMcp.CallToolAsync("update_workspace_context", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["notesToAdd"] = new[] { new { content = "Nota temporal a borrar" } },
        });
        addNote.IsError.ShouldNotBe(true);
        using var wsWithNote = await ReadJsonResourceAsync(anaMcp, $"core://workspaces/{workspaceId}");
        var noteId = wsWithNote.RootElement.GetProperty("workspaceNotes")[0].GetProperty("noteId").GetGuid();

        var deleteNote = await anaMcp.CallToolAsync("update_workspace_context", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["noteIdsToRemove"] = new[] { noteId.ToString() },
        });
        deleteNote.IsError.ShouldNotBe(true);

        var demoteLastAdmin = await anaMcp.CallToolAsync("upsert_workspace_members", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["operations"] = new[] { new { action = "CHANGE_ROLE", memberId = anaId.ToString(), role = "MEMBER" } },
        });
        AssertMcpErrorCode(demoteLastAdmin, "LAST_ADMIN_PROTECTED");

        var unlinkLastLinkedAdmin = await anaMcp.CallToolAsync("upsert_workspace_members", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["operations"] = new[] { new { action = "UNLINK_USER", memberId = anaId.ToString() } },
        });
        AssertMcpErrorCode(unlinkLastLinkedAdmin, "LAST_LINKED_ADMIN_PROTECTED");

        // Archive Marta (forceArchive=true) and then try ADD_OR_UPDATE with her alias -> [MEMBER_ARCHIVED]
        using var wsNow = await ReadJsonResourceAsync(anaMcp, $"core://workspaces/{workspaceId}");
        var martaId = wsNow.RootElement.GetProperty("members").EnumerateArray()
            .Single(m => m.GetProperty("alias").GetString()!.Equals("márta", StringComparison.OrdinalIgnoreCase))
            .GetProperty("memberId").GetGuid();

        (await anaMcp.CallToolAsync("upsert_workspace_members", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["operations"] = new[] { new { action = "ARCHIVE", memberId = martaId.ToString(), forceArchive = true } },
        })).IsError.ShouldNotBe(true);

        var upsertArchived = await anaMcp.CallToolAsync("upsert_workspace_members", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["operations"] = new[] { new { action = "ADD_OR_UPDATE", alias = "Marta" } },
        });
        AssertMcpErrorCode(upsertArchived, "MEMBER_ARCHIVED");
    }

    [Fact]
    public async Task Scenario8FinanceAndGatewayNegativePathsReimbursementOverpaymentAndArchivedMemberBlocks()
    {
        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s8-ana", "ana8@example.com", "Ana");
        var strangerJwt = DevJwtTokenGenerator.GenerateToken("e2e-s8-stranger", "stranger8@example.com", "Stranger");
        await using var anaMcp = await CreateMcpClientAsync(anaJwt);
        await using var strangerMcp = await CreateMcpClientAsync(strangerJwt);

        // 1) Gateway negative contracts: unknown tool & unknown resource URI scheme
        var unknownTool = await anaMcp.CallToolAsync("nonexistent_tool", new Dictionary<string, object?>());
        AssertMcpErrorCode(unknownTool, "TOOL_NOT_FOUND");

        var unknownSchemeRes = await anaMcp.ReadResourceAsync("unknownmodule://workspaces/test");
        unknownSchemeRes.Contents.OfType<TextResourceContents>().Single().Text.ShouldContain("[RESOURCE_SCHEME_NOT_FOUND]");

        var (workspaceId, anaId, members) = await CreateSyncedWorkspaceAsync(anaMcp, "Piso Negative Finance", "Ana", LuisOnlyAlias);
        var luisId = members["Luis"];

        // 2) Outsider cannot access Finance summary or record expense -> [FORBIDDEN]
        using var strangerFin = await ReadJsonResourceAsync(strangerMcp, $"finance://workspaces/{workspaceId}/summary");
        strangerFin.RootElement.GetProperty("error").GetString()!.ShouldContain("[FORBIDDEN]");

        var strangerExp = await strangerMcp.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Intruso",
            ["payers"] = new[] { new { account = anaId.ToString(), amount = 10m } },
            ["lines"] = new[] { new { description = "Test", amount = 10m, splitMode = "EQUAL" } },
        });
        AssertMcpErrorCode(strangerExp, "FORBIDDEN");

        // 3) Record expense, then test CURRENCY_CHANGE_FORBIDDEN, ENTRY_NOT_FOUND, and ENTRY_ALREADY_VOIDED
        var expRes = await anaMcp.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Agua",
            ["payers"] = new[] { new { account = anaId.ToString(), amount = 40m } },
            ["lines"] = new[] { new { description = "Factura agua", amount = 40m, splitMode = "EQUAL" } },
        });
        expRes.IsError.ShouldNotBe(true);
        var expId = ExtractStructuredProperty(expRes, "expenseId");

        var currencyLock = await anaMcp.CallToolAsync("configure_finance_workspace", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["currency"] = "USD",
            ["defaultSplitRule"] = "EQUAL",
        });
        AssertMcpErrorCode(currencyLock, "CURRENCY_CHANGE_FORBIDDEN");

        var missingEntry = await anaMcp.CallToolAsync("void_or_correct_entry", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["entryId"] = Guid.NewGuid().ToString(),
            ["reason"] = "No existe",
        });
        AssertMcpErrorCode(missingEntry, "ENTRY_NOT_FOUND");

        var firstVoid = await anaMcp.CallToolAsync("void_or_correct_entry", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["entryId"] = expId,
            ["reason"] = "Anulación de prueba",
        });
        firstVoid.IsError.ShouldNotBe(true);

        var doubleVoid = await anaMcp.CallToolAsync("void_or_correct_entry", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["entryId"] = expId,
            ["reason"] = "Segundo intento",
        });
        AssertMcpErrorCode(doubleVoid, "ENTRY_ALREADY_VOIDED");

        // 4) Settlement negative + edge paths: SELF_SETTLEMENT_NOT_ALLOWED, SHARED_POOL -> Member reimbursement, and Overpayment warning
        var selfSettle = await anaMcp.CallToolAsync("record_settlement", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["settlements"] = new[] { new { fromAccount = anaId.ToString(), toAccount = anaId.ToString(), amount = 25m } },
        });
        AssertMcpErrorCode(selfSettle, "SELF_SETTLEMENT_NOT_ALLOWED");

        // Fund SHARED_POOL with 200 EUR, then reimburse 60 EUR from SHARED_POOL -> Ana (CU-FIN-06)
        (await anaMcp.CallToolAsync("record_settlement", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["settlements"] = new[]
            {
                new { fromAccount = anaId.ToString(), toAccount = "SHARED_POOL", amount = 200m, note = "Aporte" },
                new { fromAccount = "SHARED_POOL", toAccount = anaId.ToString(), amount = 60m, note = "Reembolso súper" },
            },
        })).IsError.ShouldNotBe(true);

        using var afterReimb = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");
        afterReimb.RootElement.GetProperty("sharedPoolBalance").GetDecimal().ShouldBe(140m);

        // Overpayment settlement (Luis owes 0, pays Ana 35 EUR) -> succeeds with non-blocking [ADVERTENCIA]
        var overpay = await anaMcp.CallToolAsync("record_settlement", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["settlements"] = new[] { new { fromAccount = luisId.ToString(), toAccount = anaId.ToString(), amount = 35m, note = "Adelanto" } },
        });
        overpay.IsError.ShouldNotBe(true);
        overpay.Content.OfType<TextContentBlock>().Single().Text.ShouldContain("[ADVERTENCIA]");

        // 5) Recurring rule + Archive Luis -> new expense with archived Luis & RESUME auto-paused rule both fail with [ARCHIVED_MEMBER_NOT_ALLOWED]
        var recCreate = await anaMcp.CallToolAsync("manage_recurring_expenses", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["action"] = "CREATE",
            ["title"] = "Streaming",
            ["frequency"] = "MONTHLY",
            ["interval"] = 1,
            ["nextRunDate"] = "2027-02-01",
            ["payers"] = new[] { new { account = anaId.ToString(), amount = 16m } },
            ["lines"] = new[] { new { description = "Suscripción", amount = 16m, splitMode = "EQUAL", participants = new[] { new { memberId = anaId.ToString() }, new { memberId = luisId.ToString() } } } },
        });
        recCreate.IsError.ShouldNotBe(true);

        using var recLedger = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/ledger");
        var ruleId = recLedger.RootElement.GetProperty("recurringRules")[0].GetProperty("ruleId").GetGuid();

        (await anaMcp.CallToolAsync("upsert_workspace_members", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["operations"] = new[] { new { action = "ARCHIVE", memberId = luisId.ToString(), forceArchive = true } },
        })).IsError.ShouldNotBe(true);

        // Wait until Finance reflects Luis ARCHIVED & auto-paused rule
        var ruleAutoPaused = false;
        for (var i = 0; i < 40; i++)
        {
            using var doc = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");
            if (doc.RootElement.GetProperty("alerts").EnumerateArray()
                .Any(a => a.GetString()!.Contains("auto-pausada", StringComparison.OrdinalIgnoreCase)))
            {
                ruleAutoPaused = true;
                break;
            }

            await Task.Delay(150);
        }

        ruleAutoPaused.ShouldBeTrue();

        var expenseWithArchived = await anaMcp.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Con archivado",
            ["payers"] = new[] { new { account = luisId.ToString(), amount = 20m } },
            ["lines"] = new[] { new { description = "No permitido", amount = 20m, splitMode = "EQUAL" } },
        });
        AssertMcpErrorCode(expenseWithArchived, "ARCHIVED_MEMBER_NOT_ALLOWED");

        var resumeWithArchived = await anaMcp.CallToolAsync("manage_recurring_expenses", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["action"] = "RESUME",
            ["ruleId"] = ruleId.ToString(),
        });
        AssertMcpErrorCode(resumeWithArchived, "ARCHIVED_MEMBER_NOT_ALLOWED");

        // Deleting the rule succeeds cleanly
        var deleteRule = await anaMcp.CallToolAsync("manage_recurring_expenses", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["action"] = "DELETE_RULE",
            ["ruleId"] = ruleId.ToString(),
        });
        deleteRule.IsError.ShouldNotBe(true);
    }

    [Fact]
    public async Task Scenario9DynamicVisibilityProgressiveDisclosureAndListChangedNotifications()
    {
        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s9-ana", "ana9@example.com", "Ana");
        await using var anaMcp = await CreateMcpClientAsync(anaJwt);

        var toolChangedCount = 0;
        var resourceChangedCount = 0;
        var toolChangedSignal = new SemaphoreSlim(0);
        var resourceChangedSignal = new SemaphoreSlim(0);

        await using var toolSub = anaMcp.RegisterNotificationHandler(
            NotificationMethods.ToolListChangedNotification,
            (_, _) =>
            {
                Interlocked.Increment(ref toolChangedCount);
                toolChangedSignal.Release();
                return ValueTask.CompletedTask;
            });

        await using var resourceSub = anaMcp.RegisterNotificationHandler(
            NotificationMethods.ResourceListChangedNotification,
            (_, _) =>
            {
                Interlocked.Increment(ref resourceChangedCount);
                resourceChangedSignal.Release();
                return ValueTask.CompletedTask;
            });

        // 1) User with 0 workspaces sees ONLY Core tools & Core resources, plus availableModules in core://context/me
        var initialTools = await anaMcp.ListToolsAsync();
        initialTools.Count.ShouldBe(4);
        initialTools.ShouldNotContain(t => t.Name == "record_expense");
        initialTools.ShouldNotContain(t => t.Name == "open_module_context");

        var initialTemplates = await anaMcp.ListResourceTemplatesAsync();
        initialTemplates.ShouldNotContain(t => t.UriTemplate.StartsWith("finance://", StringComparison.OrdinalIgnoreCase));

        using (var myCtx = await ReadJsonResourceAsync(anaMcp, "core://context/me"))
        {
            var available = myCtx.RootElement.GetProperty("availableModules")
                .EnumerateArray()
                .Select(m => m.GetProperty("name").GetString()!)
                .ToArray();
            available.ShouldContain("CORE");
            available.ShouldContain("FINANCE");
            available.ShouldContain("PANTRY");
        }

        // 2) Create workspace with CORE only -> Finance remains invisible
        var createCoreOnly = await anaMcp.CallToolAsync("create_workspace", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["name"] = "Solo Core E2E",
            ["timeZone"] = "Europe/Madrid",
            ["creatorAlias"] = "Ana",
            ["initialModules"] = CoreOnlyModules,
            ["initialMemberAliases"] = LuisOnlyAlias,
        });
        createCoreOnly.IsError.ShouldNotBe(true);
        var workspaceId = Guid.Parse(ExtractStructuredProperty(createCoreOnly, "workspaceId"));

        (await anaMcp.ListToolsAsync()).Count.ShouldBe(4);
        (await anaMcp.ListResourceTemplatesAsync()).ShouldNotContain(t => t.UriTemplate.StartsWith("finance://", StringComparison.OrdinalIgnoreCase));

        // 3) Enable FINANCE -> list_changed notifications fire, finance:// resources appear, and open_module_context unlocks in progressive mode
        while (toolChangedSignal.CurrentCount > 0)
        {
            await toolChangedSignal.WaitAsync();
        }
        while (resourceChangedSignal.CurrentCount > 0)
        {
            await resourceChangedSignal.WaitAsync();
        }

        var enableFinance = await anaMcp.CallToolAsync("update_workspace_context", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["moduleToggles"] = new[] { new { moduleName = "FINANCE", isEnabled = true } },
        });
        enableFinance.IsError.ShouldNotBe(true);

        (await toolChangedSignal.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
        (await resourceChangedSignal.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();

        var enabledTemplates = await anaMcp.ListResourceTemplatesAsync();
        enabledTemplates.ShouldContain(t => t.UriTemplate.StartsWith("finance://", StringComparison.OrdinalIgnoreCase));

        var dormantTools = await anaMcp.ListToolsAsync();
        dormantTools.Count.ShouldBe(5);
        dormantTools.ShouldContain(t => t.Name == "open_module_context");
        dormantTools.ShouldNotContain(t => t.Name == "record_expense");

        // Wait for RabbitMQ Outbox -> Finance Inbox projection sync before opening Finance summary
        using var _ = await WaitForFinanceResourceSuccessAsync(anaMcp, $"finance://workspaces/{workspaceId}/summary");

        // 4) Open a second fresh session for the same user -> verify per-session progressive disclosure starts light (5 tools)
        await using var session2 = await CreateMcpClientAsync(anaJwt);
        var session2ToolSignal = new SemaphoreSlim(0);
        await using var session2Sub = session2.RegisterNotificationHandler(
            NotificationMethods.ToolListChangedNotification,
            (_, _) =>
            {
                session2ToolSignal.Release();
                return ValueTask.CompletedTask;
            });

        var s2Initial = await session2.ListToolsAsync();
        s2Initial.Count.ShouldBe(5);
        s2Initial.ShouldContain(t => t.Name == "open_module_context");
        s2Initial.ShouldNotContain(t => t.Name == "record_expense");

        // Explicit unlock via open_module_context in session 2 returns summary + triggers list_changed -> 9 tools!
        var openRes = await session2.CallToolAsync("open_module_context", new Dictionary<string, object?>
        {
            ["module"] = "FINANCE",
            ["workspaceId"] = workspaceId.ToString(),
        });
        openRes.IsError.ShouldNotBe(true);
        (await session2ToolSignal.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();

        var s2Unlocked = await session2.ListToolsAsync();
        s2Unlocked.Count.ShouldBe(9);
        s2Unlocked.ShouldContain(t => t.Name == "record_expense");
        s2Unlocked.ShouldNotContain(t => t.Name == "open_module_context");

        // 5) Open a third fresh session -> verify implicit unlock by reading finance:// resource directly!
        await using var session3 = await CreateMcpClientAsync(anaJwt);
        var session3ToolSignal = new SemaphoreSlim(0);
        await using var session3Sub = session3.RegisterNotificationHandler(
            NotificationMethods.ToolListChangedNotification,
            (_, _) =>
            {
                session3ToolSignal.Release();
                return ValueTask.CompletedTask;
            });

        (await session3.ListToolsAsync()).Count.ShouldBe(5);
        using var readSummary = await ReadJsonResourceAsync(session3, $"finance://workspaces/{workspaceId}/summary");
        readSummary.RootElement.GetProperty("currency").GetString().ShouldBe("EUR");
        (await session3ToolSignal.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();

        var s3Unlocked = await session3.ListToolsAsync();
        s3Unlocked.Count.ShouldBe(9);
        s3Unlocked.ShouldContain(t => t.Name == "record_expense");

        // 6) Disabling FINANCE removes Finance tools and templates again
        var disableFinance = await session3.CallToolAsync("update_workspace_context", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["moduleToggles"] = new[] { new { moduleName = "FINANCE", isEnabled = false } },
        });
        disableFinance.IsError.ShouldNotBe(true);

        (await session3.ListToolsAsync()).Count.ShouldBe(4);
        (await session3.ListResourceTemplatesAsync()).ShouldNotContain(t => t.UriTemplate.StartsWith("finance://", StringComparison.OrdinalIgnoreCase));
        Volatile.Read(ref toolChangedCount).ShouldBeGreaterThan(0);
        Volatile.Read(ref resourceChangedCount).ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Scenario10SegmentedSubAgentMcpRoutes()
    {
        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s10-ana", "ana10@example.com", "Ana");
        await using var mainMcp = await CreateMcpClientAsync(anaJwt);
        var (workspaceId, anaId, _) = await CreateSyncedWorkspaceAsync(mainMcp, "Subagentes E2E", "Ana", LuisOnlyAlias);

        // 1) /mcp/core exposes ONLY Core tools and Core resources
        await using var coreAgent = await CreateMcpClientAsync(anaJwt, "/mcp/core");
        var coreTools = await coreAgent.ListToolsAsync();
        coreTools.Count.ShouldBe(4);
        coreTools.ShouldContain(t => t.Name == "create_workspace");
        coreTools.ShouldNotContain(t => t.Name == "record_expense");
        coreTools.ShouldNotContain(t => t.Name == "open_module_context");

        var coreResources = await coreAgent.ListResourcesAsync();
        coreResources.ShouldContain(r => r.Uri == "core://context/me");
        coreResources.ShouldNotContain(r => r.Uri.StartsWith("finance://", StringComparison.OrdinalIgnoreCase));

        // 2) /mcp/finance exposes Finance tools immediately (no Core write tools, no open_module_context) + read-only core:// resources
        await using var financeAgent = await CreateMcpClientAsync(anaJwt, "/mcp/finance");
        var financeTools = await financeAgent.ListToolsAsync();
        financeTools.Count.ShouldBe(5);
        financeTools.ShouldContain(t => t.Name == "record_expense");
        financeTools.ShouldNotContain(t => t.Name == "create_workspace");
        financeTools.ShouldNotContain(t => t.Name == "open_module_context");

        var finTemplates = await financeAgent.ListResourceTemplatesAsync();
        finTemplates.ShouldContain(t => t.UriTemplate.StartsWith("finance://", StringComparison.OrdinalIgnoreCase));
        finTemplates.ShouldContain(t => t.UriTemplate.StartsWith("core://", StringComparison.OrdinalIgnoreCase));

        using (var coreWs = await ReadJsonResourceAsync(financeAgent, $"core://workspaces/{workspaceId}"))
        {
            coreWs.RootElement.GetProperty("name").GetString().ShouldBe("Subagentes E2E");
        }

        // Calling a Core write tool from /mcp/finance is rejected cleanly
        var blockedCoreWrite = await financeAgent.CallToolAsync("create_workspace", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["name"] = "No permitido en /mcp/finance",
        });
        AssertMcpErrorCode(blockedCoreWrite, "TOOL_NOT_AVAILABLE_IN_ROUTE");

        // Calling a Finance write tool from /mcp/finance works end-to-end
        var expenseRes = await financeAgent.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Gasto desde subagente finanzas",
            ["payers"] = new[] { new { account = anaId.ToString(), amount = 40m } },
            ["lines"] = new[] { new { description = "Compra", amount = 40m, splitMode = "EQUAL" } },
        });
        expenseRes.IsError.ShouldNotBe(true);
    }

    [Fact]
    public async Task Scenario11PantryEndToEndProgressiveDisclosureSegmentedRouteAndCrossModuleFinanceBooking()
    {
        var anaJwt = DevJwtTokenGenerator.GenerateToken("e2e-s11-ana", "ana11@example.com", "Ana");
        await using var anaMcp = await CreateMcpClientAsync(anaJwt);

        var (workspaceId, anaId, _) = await CreateSyncedWorkspaceAsync(anaMcp, "Hogar Despensa E2E", "Ana", LuisOnlyAlias);

        // 1) Enable PANTRY module in Core via update_workspace_context
        var enablePantry = await anaMcp.CallToolAsync("update_workspace_context", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["moduleToggles"] = new[] { new { moduleName = ModuleNames.Pantry, isEnabled = true } },
        });
        enablePantry.IsError.ShouldNotBe(true);

        // Wait for Pantry projection to sync via RabbitMQ before unlocking
        var toolListChanged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sub = anaMcp.RegisterNotificationHandler(
            NotificationMethods.ToolListChangedNotification,
            (_, _) =>
            {
                toolListChanged.TrySetResult(true);
                return ValueTask.CompletedTask;
            });

        // 2) Unlock PANTRY progressively on /mcp via open_module_context
        var openPantry = await anaMcp.CallToolAsync("open_module_context", new Dictionary<string, object?>
        {
            ["module"] = ModuleNames.Pantry,
            ["workspaceId"] = workspaceId.ToString(),
        });
        openPantry.IsError.ShouldNotBe(true);
        (await Task.WhenAny(toolListChanged.Task, Task.Delay(5000))).ShouldBe(toolListChanged.Task);

        var toolsAfterUnlock = await anaMcp.ListToolsAsync();
        toolsAfterUnlock.ShouldContain(t => t.Name == "upsert_pantry_items");
        toolsAfterUnlock.ShouldContain(t => t.Name == "manage_shopping_list");
        toolsAfterUnlock.ShouldContain(t => t.Name == "manage_shopping_trip");

        // 3) Verify segmented route /mcp/pantry exposes only Pantry tools + read-only core:// resources
        await using var pantryAgent = await CreateMcpClientAsync(anaJwt, "/mcp/pantry");
        var pantryTools = await pantryAgent.ListToolsAsync();
        pantryTools.Count.ShouldBe(3);
        pantryTools.ShouldContain(t => t.Name == "upsert_pantry_items");
        pantryTools.ShouldNotContain(t => t.Name == "record_expense");
        pantryTools.ShouldNotContain(t => t.Name == "create_workspace");

        var blockedFinanceCall = await pantryAgent.CallToolAsync("record_expense", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["title"] = "Bloqueado",
        });
        AssertMcpErrorCode(blockedFinanceCall, "TOOL_NOT_AVAILABLE_IN_ROUTE");

        // 4) Empty pantry inventory returns onboardingHint (wait briefly if Core->Pantry RabbitMQ sync still in flight)
        JsonDocument? invDoc = null;
        for (var i = 0; i < 40; i++)
        {
            var doc = await ReadJsonResourceAsync(pantryAgent, $"pantry://workspaces/{workspaceId}/inventory");
            if (!doc.RootElement.TryGetProperty("error", out _))
            {
                invDoc = doc;
                break;
            }

            doc.Dispose();
            await Task.Delay(150);
        }

        invDoc.ShouldNotBeNull();
        invDoc.RootElement.GetProperty("onboardingHint").GetString().ShouldNotBeNullOrWhiteSpace();
        invDoc.RootElement.GetProperty("isFinanceEnabled").GetBoolean().ShouldBeTrue();
        invDoc.Dispose();

        // 5) Upsert pantry items + add to shopping list
        var upsert = await pantryAgent.CallToolAsync("upsert_pantry_items", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["operations"] = new object[]
            {
                new { action = "UPSERT", name = "Leche", stockLevel = "LOW", isEssential = true, onShoppingList = true, shoppingListNote = "Pack de 6" },
                new { action = "UPSERT", name = "Aceite de oliva", stockLevel = "HIGH", isEssential = true },
            },
        });
        upsert.IsError.ShouldNotBe(true);

        // 6) Start an in-progress shopping trip, buy Leche + Pan -> removes Leche from shopping list & sets HIGH atomically
        var startTrip = await pantryAgent.CallToolAsync("manage_shopping_trip", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["action"] = "START",
            ["title"] = "Compra Mercadona E2E",
            ["storeName"] = "Mercadona",
            ["items"] = new object[]
            {
                new { name = "Leche", lineAmount = 6.00m, expiresOn = "2027-02-01" },
                new { name = "Pan", lineAmount = 1.50m },
            },
        });
        startTrip.IsError.ShouldNotBe(true);
        var startJson = ExtractStructuredJson(startTrip);
        var tripId = startJson.RootElement.GetProperty("trip").GetProperty("tripId").GetString()!;
        startJson.Dispose();

        using (var shoppingMid = await ReadJsonResourceAsync(pantryAgent, $"pantry://workspaces/{workspaceId}/shopping"))
        {
            shoppingMid.RootElement.GetProperty("shoppingList").GetArrayLength().ShouldBe(0);
            shoppingMid.RootElement.GetProperty("inProgressTrips").GetArrayLength().ShouldBe(1);
        }

        // 7) Completing without payerAccount on 2-member workspace returns [PAYER_ACCOUNT_REQUIRED]
        var missingPayer = await pantryAgent.CallToolAsync("manage_shopping_trip", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["action"] = "COMPLETE",
            ["tripId"] = tripId,
            ["totalAmount"] = 64.50m,
        });
        AssertMcpErrorCode(missingPayer, "PAYER_ACCOUNT_REQUIRED");

        // 8) Complete with payerAccount=anaId -> real Pantry Outbox -> RabbitMQ -> Finance Inbox creates Expense!
        var completed = await pantryAgent.CallToolAsync("manage_shopping_trip", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["workspaceId"] = workspaceId.ToString(),
            ["action"] = "COMPLETE",
            ["tripId"] = tripId,
            ["totalAmount"] = 64.50m,
            ["payerAccount"] = anaId.ToString("D"),
        });
        completed.IsError.ShouldNotBe(true);

        JsonDocument? ledgerDoc = null;
        for (var i = 0; i < 40; i++)
        {
            var doc = await ReadJsonResourceAsync(anaMcp, $"finance://workspaces/{workspaceId}/ledger");
            if (doc.RootElement.GetProperty("recentExpenses").EnumerateArray()
                .Any(e => e.GetProperty("sourceRef").GetString() == $"shopping:{tripId}"))
            {
                ledgerDoc = doc;
                break;
            }

            doc.Dispose();
            await Task.Delay(200);
        }

        ledgerDoc.ShouldNotBeNull();
        ledgerDoc.Dispose();
    }

    private static JsonDocument ExtractStructuredJson(CallToolResult result)
    {
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        var start = text.IndexOf("```json", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var jsonStart = text.IndexOf('\n', start) + 1;
        var jsonEnd = text.IndexOf("```", jsonStart, StringComparison.Ordinal);
        var json = text[jsonStart..jsonEnd].Trim();
        return JsonDocument.Parse(json);
    }

    private static void AssertMcpErrorCode(CallToolResult result, string expectedCode)
    {
        result.IsError.ShouldBe(true);
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        text.ShouldContain($"[{expectedCode}]");
        text.ShouldContain("Siguiente paso sugerido:");
    }

    private async Task<McpClient> CreateMcpClientAsync(string jwt, string path = "/mcp")
    {
        var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(fixture.GatewayBaseUri, path),
                Name = $"e2e-test-client-{path.Trim('/')}",
            },
            httpClient,
            ownsHttpClient: true);

        return await McpClient.CreateAsync(transport);
    }

    private static async Task<(Guid WorkspaceId, Guid CreatorMemberId, Dictionary<string, Guid> MembersByAlias)> CreateSyncedWorkspaceAsync(
        McpClient mcpClient,
        string name,
        string creatorAlias,
        string[] managedAliases)
    {
        var createResult = await mcpClient.CallToolAsync("create_workspace", new Dictionary<string, object?>
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["name"] = name,
            ["timeZone"] = "Europe/Madrid",
            ["creatorAlias"] = creatorAlias,
            ["initialModules"] = CoreAndFinanceModules,
            ["initialMemberAliases"] = managedAliases,
        });

        createResult.IsError.ShouldNotBe(true);
        var text = createResult.Content.OfType<TextContentBlock>().Single().Text;
        text.ShouldContain("### 1. Confirmación y Diff");
        text.ShouldContain("### 2. Desglose del Dominio");
        text.ShouldContain("### 3. Advertencias y Estado Resumido");

        var workspaceId = Guid.Parse(ExtractStructuredProperty(createResult, "workspaceId"));
        using var wsDoc = await ReadJsonResourceAsync(mcpClient, $"core://workspaces/{workspaceId}");
        var membersByAlias = wsDoc.RootElement.GetProperty("members").EnumerateArray()
            .ToDictionary(
                m => m.GetProperty("alias").GetString()!,
                m => m.GetProperty("memberId").GetGuid(),
                StringComparer.OrdinalIgnoreCase);

        using var synced = await WaitForFinanceResourceSuccessAsync(mcpClient, $"finance://workspaces/{workspaceId}/summary");
        return (workspaceId, membersByAlias[creatorAlias], membersByAlias);
    }

    private static async Task<JsonDocument> ReadJsonResourceAsync(McpClient mcpClient, string uri)
    {
        var res = await mcpClient.ReadResourceAsync(uri);
        var text = res.Contents.OfType<TextResourceContents>().Single().Text;
        return JsonDocument.Parse(text);
    }

    private static async Task<JsonDocument> WaitForFinanceResourceSuccessAsync(McpClient mcpClient, string uri)
    {
        for (var i = 0; i < 40; i++)
        {
            var doc = await ReadJsonResourceAsync(mcpClient, uri);
            if (!doc.RootElement.TryGetProperty("error", out _))
            {
                return doc;
            }

            doc.Dispose();
            await Task.Delay(200);
        }

        throw new TimeoutException($"Timed out waiting for Finance resource '{uri}' to become available.");
    }

    private static string ExtractStructuredProperty(CallToolResult result, string propertyName)
    {
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        var start = text.IndexOf("```json", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var jsonStart = text.IndexOf('\n', start) + 1;
        var jsonEnd = text.IndexOf("```", jsonStart, StringComparison.Ordinal);
        var json = text[jsonStart..jsonEnd].Trim();

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty(propertyName).GetString()!;
    }

    private async Task PublishRabbitMqEventAsync<TEvent>(TEvent evt)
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
}
