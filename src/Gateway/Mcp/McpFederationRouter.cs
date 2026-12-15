using System.Diagnostics;
using System.Net.Http.Headers;
using BuildingBlocks.Domain;
using BuildingBlocks.Mcp;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Gateway.Mcp;

public sealed class McpBackendTarget
{
    public string Name { get; set; } = string.Empty;
    public string BaseAddress { get; set; } = string.Empty;
    public string UriScheme { get; set; } = string.Empty;
    public string McpPath { get; set; } = "/mcp";
}

public sealed class McpFederationOptions
{
    public const string SectionName = "McpFederation";
    public CollectionOfBackends Backends { get; } = [];
}

public sealed class CollectionOfBackends : List<McpBackendTarget>;

public sealed record DevTokenRequest(string UserId, string? Email = null, string? DisplayName = null);

public sealed class McpToolRouteRegistry(TimeSpan? ttl = null, TimeSpan? missRefreshCooldown = null)
{
    private readonly TimeSpan _ttl = ttl ?? TimeSpan.FromMinutes(5);
    private readonly TimeSpan _missRefreshCooldown = missRefreshCooldown ?? TimeSpan.FromSeconds(15);
    private IReadOnlyDictionary<string, McpBackendTarget> _routes = new Dictionary<string, McpBackendTarget>(StringComparer.Ordinal);
    private long _lastRefreshTicks;

    public bool IsStale(DateTimeOffset now)
    {
        var last = Interlocked.Read(ref _lastRefreshTicks);
        return last == 0 || (now.UtcTicks - last) > _ttl.Ticks;
    }

    public bool CanRefreshOnMiss(DateTimeOffset now)
    {
        var last = Interlocked.Read(ref _lastRefreshTicks);
        return last == 0 || (now.UtcTicks - last) >= _missRefreshCooldown.Ticks;
    }

    public bool TryGetRoute(string toolName, DateTimeOffset now, out McpBackendTarget? backend)
    {
        if (IsStale(now))
        {
            backend = null;
            return false;
        }

        var snapshot = Volatile.Read(ref _routes);
        return snapshot.TryGetValue(toolName, out backend);
    }

    public void UpdateRoutes(IEnumerable<(string ToolName, McpBackendTarget Backend)> discovered, DateTimeOffset now)
    {
        var fresh = new Dictionary<string, McpBackendTarget>(StringComparer.Ordinal);
        foreach (var (toolName, backend) in discovered)
        {
            fresh[toolName] = backend;
        }

        Volatile.Write(ref _routes, fresh);
        Interlocked.Exchange(ref _lastRefreshTicks, now.UtcTicks);
    }
}

public sealed class McpFederationRouter(
    IOptions<McpFederationOptions> options,
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    McpToolRouteRegistry routeRegistry,
    ILogger<McpFederationRouter> logger)
{
    private static readonly ActivitySource ActivitySource = new("AgenticHousehold");

    public async Task<ListToolsResult> ListToolsAsync(CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("Gateway MCP tools/list", ActivityKind.Server);
        var allTools = new List<Tool>();
        var discoveredRoutes = new List<(string ToolName, McpBackendTarget Backend)>();
        var succeededBackends = 0;
        Exception? lastError = null;

        foreach (var backend in options.Value.Backends)
        {
            try
            {
                await using var client = await CreateBackendClientAsync(backend, cancellationToken);
                var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
                foreach (var tool in tools)
                {
                    discoveredRoutes.Add((tool.Name, backend));
                    allTools.Add(tool.ProtocolTool);
                }

                succeededBackends++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                LogBackendUnavailable(logger, backend.Name, "tools/list", ex);
            }
        }

        if (succeededBackends == 0 && lastError is not null)
        {
            throw lastError;
        }

        routeRegistry.UpdateRoutes(discoveredRoutes, DateTimeOffset.UtcNow);
        activity?.SetTag("mcp.tools.count", allTools.Count);
        return new ListToolsResult { Tools = allTools };
    }

    public async Task<CallToolResult> CallToolAsync(CallToolRequestParams request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var activity = ActivitySource.StartActivity($"Gateway MCP tools/call {request.Name}", ActivityKind.Server);
        activity?.SetTag("mcp.tool.name", request.Name);

        var now = DateTimeOffset.UtcNow;
        if (!routeRegistry.TryGetRoute(request.Name, now, out var backend) || backend is null)
        {
            if (routeRegistry.IsStale(now) || routeRegistry.CanRefreshOnMiss(now))
            {
                await ListToolsAsync(cancellationToken);
                routeRegistry.TryGetRoute(request.Name, DateTimeOffset.UtcNow, out backend);
            }

            if (backend is null)
            {
                return McpResponseFormatter.ToErrorCallToolResult(DomainError.NotFound(
                    "TOOL_NOT_FOUND",
                    $"La herramienta '{request.Name}' no está registrada en ningún módulo activo del Gateway.",
                    suggestedNextStep: "Invoca tools/list para ver el catálogo actualizado de herramientas disponibles."));
            }
        }

        activity?.SetTag("mcp.target.backend", backend.Name);

        await using var client = await CreateBackendClientAsync(backend, cancellationToken);
        var args = request.Arguments is not null
            ? request.Arguments.ToDictionary(kv => kv.Key, kv => (object?)kv.Value)
            : new Dictionary<string, object?>();

        return await client.CallToolAsync(request.Name, args, cancellationToken: cancellationToken);
    }

    public async Task<ListResourcesResult> ListResourcesAsync(CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("Gateway MCP resources/list", ActivityKind.Server);
        var allResources = new List<Resource>();
        var succeededBackends = 0;
        Exception? lastError = null;

        foreach (var backend in options.Value.Backends)
        {
            try
            {
                await using var client = await CreateBackendClientAsync(backend, cancellationToken);
                var resources = await client.ListResourcesAsync(cancellationToken: cancellationToken);
                allResources.AddRange(resources.Select(r => r.ProtocolResource));
                succeededBackends++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                LogBackendUnavailable(logger, backend.Name, "resources/list", ex);
            }
        }

        if (succeededBackends == 0 && lastError is not null)
        {
            throw lastError;
        }

        return new ListResourcesResult { Resources = allResources };
    }

    public async Task<ListResourceTemplatesResult> ListResourceTemplatesAsync(CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("Gateway MCP resources/templates/list", ActivityKind.Server);
        var allTemplates = new List<ResourceTemplate>();
        var succeededBackends = 0;
        Exception? lastError = null;

        foreach (var backend in options.Value.Backends)
        {
            try
            {
                await using var client = await CreateBackendClientAsync(backend, cancellationToken);
                var templates = await client.ListResourceTemplatesAsync(cancellationToken: cancellationToken);
                allTemplates.AddRange(templates.Select(t => t.ProtocolResourceTemplate));
                succeededBackends++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                LogBackendUnavailable(logger, backend.Name, "resources/templates/list", ex);
            }
        }

        if (succeededBackends == 0 && lastError is not null)
        {
            throw lastError;
        }

        return new ListResourceTemplatesResult { ResourceTemplates = allTemplates };
    }

    public async Task<ReadResourceResult> ReadResourceAsync(
        ReadResourceRequestParams request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var requestedUri = request.Uri ?? string.Empty;
        using var activity = ActivitySource.StartActivity("Gateway MCP resources/read", ActivityKind.Server);
        activity?.SetTag("mcp.resource.uri", requestedUri);

        var schemePrefix = ExtractScheme(requestedUri);
        var backend = options.Value.Backends.FirstOrDefault(b =>
            string.Equals(b.UriScheme, schemePrefix, StringComparison.OrdinalIgnoreCase));

        if (backend is null)
        {
            var errorText = DomainError.NotFound(
                "RESOURCE_SCHEME_NOT_FOUND",
                $"Ningún módulo del Gateway atiende el esquema '{schemePrefix}://'.",
                currentContext: $"RequestedUri={requestedUri}",
                suggestedNextStep: "Consulta resources/list o resources/templates/list para obtener los esquemas válidos (core://, finance://).")
                .ToFormattedAgentMessage();

            return new ReadResourceResult
            {
                Contents =
                [
                    new TextResourceContents
                    {
                        Uri = requestedUri,
                        MimeType = "text/plain",
                        Text = errorText,
                    },
                ],
            };
        }

        activity?.SetTag("mcp.target.backend", backend.Name);
        await using var client = await CreateBackendClientAsync(backend, cancellationToken);
        return await client.ReadResourceAsync(requestedUri, cancellationToken: cancellationToken);
    }

    private async Task<McpClient> CreateBackendClientAsync(
        McpBackendTarget backend,
        CancellationToken cancellationToken)
    {
        var httpClient = httpClientFactory.CreateClient("mcp-federation");
        var incomingHeaders = httpContextAccessor.HttpContext?.Request.Headers;

        if (incomingHeaders is not null &&
            incomingHeaders.TryGetValue("Authorization", out var authHeader) &&
            AuthenticationHeaderValue.TryParse(authHeader.ToString(), out var parsedAuth))
        {
            httpClient.DefaultRequestHeaders.Authorization = parsedAuth;
        }

        var endpoint = new Uri(new Uri(backend.BaseAddress), backend.McpPath);
        LogConnectingBackend(logger, backend.Name, endpoint.ToString(), null);

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = endpoint,
                Name = $"gateway-to-{backend.Name}",
            },
            httpClient,
            ownsHttpClient: true);

        return await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
    }

    private static string ExtractScheme(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return string.Empty;
        }

        var idx = uri.IndexOf("://", StringComparison.Ordinal);
        return idx > 0 ? uri[..idx] : string.Empty;
    }

    private static readonly Action<ILogger, string, string, Exception?> LogConnectingBackend =
        LoggerMessage.Define<string, string>(
            LogLevel.Debug,
            new EventId(3001, nameof(McpFederationRouter)),
            "Federating MCP request to backend {BackendName} at {Endpoint}");

    private static readonly Action<ILogger, string, string, Exception?> LogBackendUnavailable =
        LoggerMessage.Define<string, string>(
            LogLevel.Warning,
            new EventId(3002, nameof(McpFederationRouter)),
            "MCP backend {BackendName} unavailable during {Operation}; continuing with healthy backends");
}
