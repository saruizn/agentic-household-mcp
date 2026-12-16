using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using BuildingBlocks.Contracts;
using Microsoft.Extensions.Options;

namespace Gateway.Mcp;

public enum McpDiscoveryMode
{
    Progressive = 0,
    ActiveModulesOnly = 1,
}

public sealed class McpBackendTarget
{
    public string Name { get; set; } = string.Empty;
    public string ModuleName { get; set; } = string.Empty;
    public string BaseAddress { get; set; } = string.Empty;
    public string UriScheme { get; set; } = string.Empty;
    public string McpPath { get; set; } = "/mcp";
    public string? EntryResourceUriTemplate { get; set; }

    public string EffectiveModuleName =>
        string.IsNullOrWhiteSpace(ModuleName)
            ? Name.Trim().ToUpperInvariant()
            : ModuleNames.Normalize(ModuleName);
}

public sealed class CollectionOfBackends : List<McpBackendTarget>;

public sealed class McpFederationOptions
{
    public const string SectionName = "McpFederation";

    public CollectionOfBackends Backends { get; } = [];
    public McpDiscoveryMode DiscoveryMode { get; set; } = McpDiscoveryMode.Progressive;
    public TimeSpan UserModulesCacheTtl { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromMinutes(30);
}

public sealed record DevTokenRequest(string UserId, string? Email = null, string? DisplayName = null);

public sealed record McpRouteScope(bool IsSegmented, string? TargetModuleName)
{
    public static McpRouteScope Parse(string? requestPath)
    {
        if (string.IsNullOrWhiteSpace(requestPath))
        {
            return new McpRouteScope(false, null);
        }

        var trimmed = requestPath.Trim().Trim('/');
        if (string.Equals(trimmed, "mcp", StringComparison.OrdinalIgnoreCase))
        {
            return new McpRouteScope(false, null);
        }

        if (trimmed.StartsWith("mcp/", StringComparison.OrdinalIgnoreCase))
        {
            var segment = trimmed["mcp/".Length..].Trim('/');
            if (!string.IsNullOrWhiteSpace(segment))
            {
                var slashIdx = segment.IndexOf('/', StringComparison.Ordinal);
                if (slashIdx > 0)
                {
                    segment = segment[..slashIdx];
                }

                return new McpRouteScope(true, ModuleNames.Normalize(segment));
            }
        }

        return new McpRouteScope(false, null);
    }
}

public sealed class McpSessionStateStore(TimeSpan? idleTimeout = null)
{
    private static readonly IReadOnlySet<string> EmptySet =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private readonly TimeSpan _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);

    private sealed class SessionEntry(string userId, long lastTouchedTicks)
    {
        public string UserId { get; } = userId;
        public ConcurrentDictionary<string, byte> UnlockedModules { get; } = new(StringComparer.OrdinalIgnoreCase);
        public long LastTouchedTicks = lastTouchedTicks;
    }

    public IReadOnlySet<string> GetUnlockedModules(string? sessionId, string? userId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(userId))
        {
            return EmptySet;
        }

        if (!_sessions.TryGetValue(sessionId, out var entry))
        {
            return EmptySet;
        }

        if (!string.Equals(entry.UserId, userId, StringComparison.Ordinal))
        {
            return EmptySet;
        }

        Interlocked.Exchange(ref entry.LastTouchedTicks, DateTimeOffset.UtcNow.UtcTicks);
        return new HashSet<string>(entry.UnlockedModules.Keys, StringComparer.OrdinalIgnoreCase);
    }

    public bool TryUnlockModule(string? sessionId, string? userId, string moduleName)
    {
        if (string.IsNullOrWhiteSpace(sessionId) ||
            string.IsNullOrWhiteSpace(userId) ||
            string.IsNullOrWhiteSpace(moduleName))
        {
            return false;
        }

        var normalized = ModuleNames.Normalize(moduleName);
        if (string.Equals(normalized, ModuleNames.Core, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        if (_sessions.Count > 256)
        {
            PruneExpiredSessions(nowTicks);
        }

        var entry = _sessions.GetOrAdd(sessionId, _ => new SessionEntry(userId, nowTicks));
        if (!string.Equals(entry.UserId, userId, StringComparison.Ordinal))
        {
            return false;
        }

        Interlocked.Exchange(ref entry.LastTouchedTicks, nowTicks);
        return entry.UnlockedModules.TryAdd(normalized, 0);
    }

    public bool PruneDisabledModules(string? sessionId, string? userId, IReadOnlySet<string> enabledModules)
    {
        ArgumentNullException.ThrowIfNull(enabledModules);

        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        if (!_sessions.TryGetValue(sessionId, out var entry) ||
            !string.Equals(entry.UserId, userId, StringComparison.Ordinal))
        {
            return false;
        }

        var removedAny = false;
        foreach (var module in entry.UnlockedModules.Keys.ToArray())
        {
            if (!enabledModules.Contains(module) && entry.UnlockedModules.TryRemove(module, out _))
            {
                removedAny = true;
            }
        }

        return removedAny;
    }

    private void PruneExpiredSessions(long nowTicks)
    {
        var cutoff = nowTicks - _idleTimeout.Ticks;
        foreach (var kv in _sessions)
        {
            if (Interlocked.Read(ref kv.Value.LastTouchedTicks) < cutoff)
            {
                _sessions.TryRemove(kv.Key, out _);
            }
        }
    }
}

public sealed class McpToolRouteRegistry(TimeSpan? ttl = null, TimeSpan? missRefreshCooldown = null)
{
    private readonly TimeSpan _ttl = ttl ?? TimeSpan.FromMinutes(5);
    private readonly TimeSpan _missRefreshCooldown = missRefreshCooldown ?? TimeSpan.FromSeconds(15);
    private readonly ConcurrentDictionary<string, BackendToolsEntry> _backends = new(StringComparer.OrdinalIgnoreCase);
    private long _lastGlobalRefreshTicks;

    private sealed record BackendToolsEntry(
        McpBackendTarget Backend,
        IReadOnlySet<string> ToolNames,
        long RefreshedTicks);

    public bool IsBackendStale(string backendName, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(backendName) ||
            !_backends.TryGetValue(backendName, out var entry))
        {
            return true;
        }

        return (now.UtcTicks - entry.RefreshedTicks) > _ttl.Ticks;
    }

    public bool HasAnyStaleOrMissingBackend(IEnumerable<McpBackendTarget> backends, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(backends);
        return backends.Any(b => IsBackendStale(b.Name, now));
    }

    public bool CanRefreshOnMiss(DateTimeOffset now)
    {
        var last = Interlocked.Read(ref _lastGlobalRefreshTicks);
        return last == 0 || (now.UtcTicks - last) >= _missRefreshCooldown.Ticks;
    }

    public bool TryGetRoute(string toolName, DateTimeOffset now, out McpBackendTarget? backend)
    {
        foreach (var entry in _backends.Values)
        {
            if ((now.UtcTicks - entry.RefreshedTicks) > _ttl.Ticks)
            {
                continue;
            }

            if (entry.ToolNames.Contains(toolName))
            {
                backend = entry.Backend;
                return true;
            }
        }

        backend = null;
        return false;
    }

    public void UpdateBackendRoutes(McpBackendTarget backend, IEnumerable<string> toolNames, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(toolNames);

        var set = new HashSet<string>(toolNames, StringComparer.Ordinal);
        _backends[backend.Name] = new BackendToolsEntry(backend, set, now.UtcTicks);
    }

    public void MarkRefreshAttempted(DateTimeOffset now) =>
        Interlocked.Exchange(ref _lastGlobalRefreshTicks, now.UtcTicks);
}

public sealed record UserModuleSnapshot(
    IReadOnlySet<string> EnabledModules,
    IReadOnlyDictionary<Guid, IReadOnlySet<string>> WorkspaceModules);

public sealed class UserModuleAccessService(
    IOptions<McpFederationOptions> options,
    IHttpClientFactory httpClientFactory,
    ILogger<UserModuleAccessService> logger)
{
    private readonly ConcurrentDictionary<string, CachedUserModules> _cache = new(StringComparer.Ordinal);

    private sealed record CachedUserModules(UserModuleSnapshot Snapshot, long ExpiresAtTicks);

    public async Task<UserModuleSnapshot> GetUserContextAsync(
        string? userId,
        AuthenticationHeaderValue? authHeader,
        CancellationToken cancellationToken)
    {
        var fallback = CreateCoreOnlySnapshot();
        if (string.IsNullOrWhiteSpace(userId) || authHeader is null)
        {
            return fallback;
        }

        var now = DateTimeOffset.UtcNow;
        if (_cache.TryGetValue(userId, out var cached) && cached.ExpiresAtTicks > now.UtcTicks)
        {
            return cached.Snapshot;
        }

        var coreBackend = options.Value.Backends.FirstOrDefault(b =>
            string.Equals(b.EffectiveModuleName, ModuleNames.Core, StringComparison.OrdinalIgnoreCase));
        if (coreBackend is null)
        {
            return fallback;
        }

        try
        {
            using var httpClient = httpClientFactory.CreateClient("mcp-federation");
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(new Uri(coreBackend.BaseAddress), "/api/core/context/me"));
            request.Headers.Authorization = authHeader;

            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LogContextFetchStatus(logger, userId, (int)response.StatusCode, null);
                return fallback;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            var enabledSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ModuleNames.Core };
            var perWorkspace = new Dictionary<Guid, IReadOnlySet<string>>();

            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                TryGetPropertyIgnoreCase(doc.RootElement, "workspaces", out var workspacesProp) &&
                workspacesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var ws in workspacesProp.EnumerateArray())
                {
                    if (ws.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var wsId = Guid.Empty;
                    if (TryGetPropertyIgnoreCase(ws, "workspaceId", out var wsIdProp) &&
                        wsIdProp.ValueKind == JsonValueKind.String &&
                        !Guid.TryParse(wsIdProp.GetString(), out wsId))
                    {
                        wsId = Guid.Empty;
                    }

                    var wsModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ModuleNames.Core };
                    if (TryGetPropertyIgnoreCase(ws, "enabledModules", out var modsProp) &&
                        modsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var mod in modsProp.EnumerateArray())
                        {
                            if (mod.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(mod.GetString()))
                            {
                                var normalized = ModuleNames.Normalize(mod.GetString()!);
                                enabledSet.Add(normalized);
                                wsModules.Add(normalized);
                            }
                        }
                    }

                    if (wsId != Guid.Empty)
                    {
                        perWorkspace[wsId] = wsModules;
                    }
                }
            }

            var snapshot = new UserModuleSnapshot(enabledSet, perWorkspace);
            if (_cache.Count > 512)
            {
                PruneExpiredCache(now.UtcTicks);
            }

            _cache[userId] = new CachedUserModules(snapshot, now.Add(options.Value.UserModulesCacheTtl).UtcTicks);
            return snapshot;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogContextFetchError(logger, userId, ex);
            return fallback;
        }
    }

    public void InvalidateUser(string? userId)
    {
        if (!string.IsNullOrWhiteSpace(userId))
        {
            _cache.TryRemove(userId, out _);
        }
    }

    public void InvalidateAll() => _cache.Clear();

    private void PruneExpiredCache(long nowTicks)
    {
        foreach (var kv in _cache)
        {
            if (kv.Value.ExpiresAtTicks <= nowTicks)
            {
                _cache.TryRemove(kv.Key, out _);
            }
        }
    }

    private static UserModuleSnapshot CreateCoreOnlySnapshot() =>
        new(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ModuleNames.Core },
            new Dictionary<Guid, IReadOnlySet<string>>());

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static readonly Action<ILogger, string, int, Exception?> LogContextFetchStatus =
        LoggerMessage.Define<string, int>(
            LogLevel.Warning,
            new EventId(3101, nameof(UserModuleAccessService)),
            "Core context lookup for user {UserId} returned HTTP {StatusCode}; falling back to CORE-only visibility.");

    private static readonly Action<ILogger, string, Exception?> LogContextFetchError =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(3102, nameof(UserModuleAccessService)),
            "Failed to query Core context for user {UserId}; falling back to CORE-only visibility.");
}
