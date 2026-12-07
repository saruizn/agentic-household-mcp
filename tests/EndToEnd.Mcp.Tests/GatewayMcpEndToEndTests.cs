using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using BuildingBlocks.Infrastructure.Auth;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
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

        // Create isolated databases coredb and financedb in real PostgreSQL
        await using (var conn = new NpgsqlConnection(Postgres.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var cmdCore = new NpgsqlCommand("CREATE DATABASE coredb;", conn);
            await cmdCore.ExecuteNonQueryAsync();
            await using var cmdFinance = new NpgsqlCommand("CREATE DATABASE financedb;", conn);
            await cmdFinance.ExecuteNonQueryAsync();
        }

        var pgBuilder = new NpgsqlConnectionStringBuilder(Postgres.GetConnectionString());
        pgBuilder.Database = "coredb";
        var coreConnString = pgBuilder.ConnectionString;
        pgBuilder.Database = "financedb";
        var financeConnString = pgBuilder.ConnectionString;
        var rabbitConnString = RabbitMq.GetConnectionString();

        var corePort = GetFreeTcpPort();
        var financePort = GetFreeTcpPort();
        var gatewayPort = GetFreeTcpPort();

        var coreUrl = $"http://127.0.0.1:{corePort}";
        var financeUrl = $"http://127.0.0.1:{financePort}";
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
            Path.Combine(outputDir, "Gateway.dll"),
            gatewayUrl,
            new Dictionary<string, string>
            {
                ["Playground__EnableDevTokens"] = "true",
                ["Services__core-host__http__0"] = coreUrl,
                ["Services__finance-host__http__0"] = financeUrl,
                ["ReverseProxy__Routes__coreApi__ClusterId"] = "coreCluster",
                ["ReverseProxy__Routes__coreApi__Match__Path"] = "/api/core/{**catch-all}",
                ["ReverseProxy__Routes__financeApi__ClusterId"] = "financeCluster",
                ["ReverseProxy__Routes__financeApi__Match__Path"] = "/api/finance/{**catch-all}",
                ["ReverseProxy__Clusters__coreCluster__Destinations__coreHost__Address"] = coreUrl,
                ["ReverseProxy__Clusters__financeCluster__Destinations__financeHost__Address"] = financeUrl,
            });

        await Task.WhenAll(
            WaitForHealthyAsync(new Uri($"{coreUrl}/health")),
            WaitForHealthyAsync(new Uri($"{financeUrl}/health")),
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
    private static readonly string[] InitialModules = ["CORE", "FINANCE"];
    private static readonly string[] InitialAliases = ["Luis"];

    [Fact]
    public async Task GatewayMcpShouldFederateCoreAndFinanceEnforceJwtPropagateEventsAndReturnAgentFirstContracts()
    {
        // 1) Unauthenticated access to /mcp must be rejected (401)
        using var anonHttp = new HttpClient { BaseAddress = fixture.GatewayBaseUri };
        using var unauthReq = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        };
        unauthReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        unauthReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var unauthResp = await anonHttp.SendAsync(unauthReq);
        unauthResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // 2) Playground Web UI is served at /
        var playgroundHtml = await anonHttp.GetStringAsync(new Uri("/", UriKind.Relative));
        playgroundHtml.ShouldContain("Agentic Household MCP");

        // 3) Connect official McpClient to Gateway /mcp with Ana's real JWT Bearer
        var anaJwt = DevJwtTokenGenerator.GenerateToken("user-ana", "ana@example.com", "Ana");
        var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", anaJwt);

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(fixture.GatewayBaseUri, "/mcp"),
                Name = "e2e-test-client",
            },
            httpClient,
            ownsHttpClient: true);

        await using var mcpClient = await McpClient.CreateAsync(transport);

        // 4) Federated tools/list must aggregate Core (4) + Finance (5) = 9 tools (< 15 budget!)
        var tools = await mcpClient.ListToolsAsync();
        tools.Count.ShouldBe(9);
        tools.Count.ShouldBeLessThan(15);
        var toolNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        toolNames.ShouldContain("create_workspace");
        toolNames.ShouldContain("upsert_workspace_members");
        toolNames.ShouldContain("manage_member_link");
        toolNames.ShouldContain("update_workspace_context");
        toolNames.ShouldContain("configure_finance_workspace");
        toolNames.ShouldContain("record_expense");
        toolNames.ShouldContain("void_or_correct_entry");
        toolNames.ShouldContain("record_settlement");
        toolNames.ShouldContain("manage_recurring_expenses");

        // 5) Create workspace via Gateway /mcp -> routed to Core.Host
        var createResult = await mcpClient.CallToolAsync(
            "create_workspace",
            new Dictionary<string, object?>
            {
                ["idempotencyKey"] = Guid.NewGuid().ToString(),
                ["name"] = "Piso E2E",
                ["timeZone"] = "Europe/Madrid",
                ["creatorAlias"] = "Ana",
                ["initialModules"] = InitialModules,
                ["initialMemberAliases"] = InitialAliases,
            });

        createResult.IsError.ShouldNotBe(true);
        var createText = createResult.Content.OfType<TextContentBlock>().Single().Text;
        createText.ShouldContain("### 1. Confirmación y Diff");
        createText.ShouldContain("### 2. Desglose del Dominio");
        createText.ShouldContain("### 3. Advertencias y Estado Resumido");

        // 6) Read core://context/me via Gateway /mcp to obtain workspaceId & memberIds
        var meResource = await mcpClient.ReadResourceAsync("core://context/me");
        var meJson = meResource.Contents.OfType<TextResourceContents>().Single().Text;
        using var meDoc = JsonDocument.Parse(meJson);
        var firstWs = meDoc.RootElement.GetProperty("workspaces")[0];
        var workspaceId = firstWs.GetProperty("workspaceId").GetGuid();
        var anaMemberId = firstWs.GetProperty("myMemberId").GetGuid();

        var wsResource = await mcpClient.ReadResourceAsync($"core://workspaces/{workspaceId}");
        var wsJson = wsResource.Contents.OfType<TextResourceContents>().Single().Text;
        using var wsDoc = JsonDocument.Parse(wsJson);
        var luisMemberId = wsDoc.RootElement.GetProperty("members")
            .EnumerateArray()
            .Single(m => m.GetProperty("alias").GetString() == "Luis")
            .GetProperty("memberId").GetGuid();

        // 7) Wait for Core Outbox -> RabbitMQ -> Finance Inbox to project the workspace into Finance.Host!
        JsonDocument? summaryDoc = null;
        for (var i = 0; i < 40; i++)
        {
            var finRes = await mcpClient.ReadResourceAsync($"finance://workspaces/{workspaceId}/summary");
            var finText = finRes.Contents.OfType<TextResourceContents>().Single().Text;
            var doc = JsonDocument.Parse(finText);
            if (!doc.RootElement.TryGetProperty("error", out _))
            {
                summaryDoc = doc;
                break;
            }

            doc.Dispose();
            await Task.Delay(200);
        }

        summaryDoc.ShouldNotBeNull();
        summaryDoc.Dispose();

        // 8) Contribute to SHARED_POOL + pay common grocery from SHARED_POOL via Gateway /mcp -> Finance.Host
        var contribResult = await mcpClient.CallToolAsync(
            "record_settlement",
            new Dictionary<string, object?>
            {
                ["idempotencyKey"] = Guid.NewGuid().ToString(),
                ["workspaceId"] = workspaceId.ToString(),
                ["settlements"] = new[]
                {
                    new { fromAccount = anaMemberId.ToString(), toAccount = "SHARED_POOL", amount = 1000m, note = "50% nómina Ana" },
                    new { fromAccount = luisMemberId.ToString(), toAccount = "SHARED_POOL", amount = 1200m, note = "50% nómina Luis" },
                },
            });

        contribResult.IsError.ShouldNotBe(true);

        var poolExpenseResult = await mcpClient.CallToolAsync(
            "record_expense",
            new Dictionary<string, object?>
            {
                ["idempotencyKey"] = Guid.NewGuid().ToString(),
                ["workspaceId"] = workspaceId.ToString(),
                ["title"] = "Súper semanal",
                ["payers"] = new[] { new { account = "SHARED_POOL", amount = 85m } },
                ["lines"] = new[] { new { description = "Compra común", amount = 85m, splitMode = "DEFAULT" } },
            });

        poolExpenseResult.IsError.ShouldNotBe(true);

        // 9) Deliberate business error: payers != lines -> must return isError=true with [EXPENSE_AMOUNT_MISMATCH]
        var errorResult = await mcpClient.CallToolAsync(
            "record_expense",
            new Dictionary<string, object?>
            {
                ["idempotencyKey"] = Guid.NewGuid().ToString(),
                ["workspaceId"] = workspaceId.ToString(),
                ["title"] = "Ticket descuadrado",
                ["payers"] = new[] { new { account = anaMemberId.ToString(), amount = 50m } },
                ["lines"] = new[] { new { description = "Cena", amount = 60m, splitMode = "EQUAL" } },
            });

        errorResult.IsError.ShouldBe(true);
        var errorText = errorResult.Content.OfType<TextContentBlock>().Single().Text;
        errorText.ShouldContain("[EXPENSE_AMOUNT_MISMATCH]");
        errorText.ShouldContain("Siguiente paso sugerido:");

        // 10) Verify finance://workspaces/{id}/summary reflects 2115.00 EUR in SHARED_POOL and zero personal debts
        var finalSummaryRes = await mcpClient.ReadResourceAsync($"finance://workspaces/{workspaceId}/summary");
        using var finalDoc = JsonDocument.Parse(finalSummaryRes.Contents.OfType<TextResourceContents>().Single().Text);
        finalDoc.RootElement.GetProperty("sharedPoolBalance").GetDecimal().ShouldBe(2115m);
        finalDoc.RootElement.GetProperty("suggestedPaymentPlan").GetArrayLength().ShouldBe(0);

        // 11) Verify YARP reverse proxy routes /api/core/* and /api/finance/* with JWT
        using var authHttp = new HttpClient { BaseAddress = fixture.GatewayBaseUri };
        authHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", anaJwt);
        var yarpCore = await authHttp.GetAsync(new Uri("/api/core/context/me", UriKind.Relative));
        var yarpFinance = await authHttp.GetAsync(new Uri($"/api/finance/workspaces/{workspaceId}/summary", UriKind.Relative));
        yarpCore.StatusCode.ShouldBe(HttpStatusCode.OK);
        yarpFinance.StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
