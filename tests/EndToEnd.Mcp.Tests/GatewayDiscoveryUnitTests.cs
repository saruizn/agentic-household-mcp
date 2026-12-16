using Gateway.Mcp;
using Shouldly;
using Xunit;

namespace EndToEnd.Mcp.Tests;

[Trait("Category", "Unit")]
public sealed class GatewayDiscoveryUnitTests
{
    [Theory]
    [InlineData(null, false, null)]
    [InlineData("", false, null)]
    [InlineData("/mcp", false, null)]
    [InlineData("/mcp/", false, null)]
    [InlineData("/mcp/finance", true, "FINANCE")]
    [InlineData("/mcp/CORE/", true, "CORE")]
    [InlineData("/mcp/pantry", true, "PANTRY")]
    public void McpRouteScopeShouldParseUnifiedAndSegmentedRoutes(
        string? requestPath,
        bool expectedSegmented,
        string? expectedModule)
    {
        var scope = McpRouteScope.Parse(requestPath);

        scope.IsSegmented.ShouldBe(expectedSegmented);
        scope.TargetModuleName.ShouldBe(expectedModule);
    }

    [Fact]
    public void McpSessionStateStoreShouldIsolateSessionsByUserAndPruneDisabledModules()
    {
        var store = new McpSessionStateStore(TimeSpan.FromMinutes(30));

        // CORE is always visible and never counts as newly unlocked
        store.TryUnlockModule("sess-1", "user-ana", "CORE").ShouldBeFalse();

        // Unlock FINANCE for sess-1 / user-ana -> true first time, false on repeat
        store.TryUnlockModule("sess-1", "user-ana", "finance").ShouldBeTrue();
        store.TryUnlockModule("sess-1", "user-ana", "FINANCE").ShouldBeFalse();

        // Another user cannot access or hijack sess-1
        store.TryUnlockModule("sess-1", "user-luis", "PANTRY").ShouldBeFalse();
        store.GetUnlockedModules("sess-1", "user-luis").ShouldBeEmpty();

        // A second fresh session for user-ana starts empty
        store.GetUnlockedModules("sess-2", "user-ana").ShouldBeEmpty();
        store.GetUnlockedModules("sess-1", "user-ana").ShouldContain("FINANCE");

        // Null/stateless session ID never throws or tracks state
        store.TryUnlockModule(null, "user-ana", "FINANCE").ShouldBeFalse();
        store.GetUnlockedModules(null, "user-ana").ShouldBeEmpty();

        // Pruning when FINANCE is disabled removes it from sess-1
        var coreOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CORE" };
        store.PruneDisabledModules("sess-1", "user-ana", coreOnly).ShouldBeTrue();
        store.GetUnlockedModules("sess-1", "user-ana").ShouldBeEmpty();
    }

    [Fact]
    public void McpToolRouteRegistryShouldUpdateBackendsIndependentlyWithoutClobberingOthers()
    {
        var registry = new McpToolRouteRegistry(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(15));
        var now = DateTimeOffset.UtcNow;

        var coreBackend = new McpBackendTarget
        {
            Name = "core",
            ModuleName = "CORE",
            BaseAddress = "http://core-host",
            UriScheme = "core",
        };
        var financeBackend = new McpBackendTarget
        {
            Name = "finance",
            ModuleName = "FINANCE",
            BaseAddress = "http://finance-host",
            UriScheme = "finance",
        };

        registry.UpdateBackendRoutes(financeBackend, ["record_expense", "record_settlement"], now);
        registry.UpdateBackendRoutes(coreBackend, ["create_workspace", "update_workspace_context"], now);

        registry.TryGetRoute("record_expense", now, out var resolvedFinance).ShouldBeTrue();
        resolvedFinance!.Name.ShouldBe("finance");

        registry.TryGetRoute("create_workspace", now, out var resolvedCore).ShouldBeTrue();
        resolvedCore!.Name.ShouldBe("core");

        registry.IsBackendStale("pantry", now).ShouldBeTrue();
        registry.IsBackendStale("finance", now).ShouldBeFalse();
        registry.HasAnyStaleOrMissingBackend([coreBackend, financeBackend], now).ShouldBeFalse();
        registry.HasAnyStaleOrMissingBackend([coreBackend, financeBackend], now.AddMinutes(6)).ShouldBeTrue();
    }
}
