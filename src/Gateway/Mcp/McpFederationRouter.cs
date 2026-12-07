using System.Collections.Concurrent;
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

public sealed class McpFederationRouter(
    IOptions<McpFederationOptions> options,
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<McpFederationRouter> logger)
{
    private static readonly ActivitySource ActivitySource = new("AgenticHousehold");
    private readonly ConcurrentDictionary<string, McpBackendTarget> _toolRoutes = new(StringComparer.Ordinal);

    public async Task<ListToolsResult> ListToolsAsync(CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("Gateway MCP tools/list", ActivityKind.Server);
        var allTools = new List<Tool>();

        foreach (var backend in options.Value.Backends)
        {
            await using var client = await CreateBackendClientAsync(backend, cancellationToken);
            var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
            foreach (var tool in tools)
            {
                _toolRoutes[tool.Name] = backend;
                allTools.Add(tool.ProtocolTool);
            }
        }

        activity?.SetTag("mcp.tools.count", allTools.Count);
        return new ListToolsResult { Tools = allTools };
    }

    public async Task<CallToolResult> CallToolAsync(CallToolRequestParams request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var activity = ActivitySource.StartActivity($"Gateway MCP tools/call {request.Name}", ActivityKind.Server);
        activity?.SetTag("mcp.tool.name", request.Name);

        if (!_toolRoutes.TryGetValue(request.Name, out var backend))
        {
            await ListToolsAsync(cancellationToken);
            if (!_toolRoutes.TryGetValue(request.Name, out backend))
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

        foreach (var backend in options.Value.Backends)
        {
            await using var client = await CreateBackendClientAsync(backend, cancellationToken);
            var resources = await client.ListResourcesAsync(cancellationToken: cancellationToken);
            allResources.AddRange(resources.Select(r => r.ProtocolResource));
        }

        return new ListResourcesResult { Resources = allResources };
    }

    public async Task<ListResourceTemplatesResult> ListResourceTemplatesAsync(CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("Gateway MCP resources/templates/list", ActivityKind.Server);
        var allTemplates = new List<ResourceTemplate>();

        foreach (var backend in options.Value.Backends)
        {
            await using var client = await CreateBackendClientAsync(backend, cancellationToken);
            var templates = await client.ListResourceTemplatesAsync(cancellationToken: cancellationToken);
            allTemplates.AddRange(templates.Select(t => t.ProtocolResourceTemplate));
        }

        return new ListResourceTemplatesResult { ResourceTemplates = allTemplates };
    }

    public async Task<ReadResourceResult> ReadResourceAsync(
        ReadResourceRequestParams request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var activity = ActivitySource.StartActivity("Gateway MCP resources/read", ActivityKind.Server);
        activity?.SetTag("mcp.resource.uri", request.Uri);

        var schemePrefix = ExtractScheme(request.Uri);
        var backend = options.Value.Backends.FirstOrDefault(b =>
            string.Equals(b.UriScheme, schemePrefix, StringComparison.OrdinalIgnoreCase));

        if (backend is null)
        {
            var errorText = DomainError.NotFound(
                "RESOURCE_SCHEME_NOT_FOUND",
                $"Ningún módulo del Gateway atiende el esquema '{schemePrefix}://'.",
                currentContext: $"RequestedUri={request.Uri}",
                suggestedNextStep: "Consulta resources/list o resources/templates/list para obtener los esquemas válidos (core://, finance://).")
                .ToFormattedAgentMessage();

            return new ReadResourceResult
            {
                Contents =
                [
                    new TextResourceContents
                    {
                        Uri = request.Uri,
                        MimeType = "text/plain",
                        Text = errorText,
                    },
                ],
            };
        }

        activity?.SetTag("mcp.target.backend", backend.Name);
        await using var client = await CreateBackendClientAsync(backend, cancellationToken);
        return await client.ReadResourceAsync(request.Uri, cancellationToken: cancellationToken);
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

    private static string ExtractScheme(string uri)
    {
        var idx = uri.IndexOf("://", StringComparison.Ordinal);
        return idx > 0 ? uri[..idx] : string.Empty;
    }

    private static readonly Action<ILogger, string, string, Exception?> LogConnectingBackend =
        LoggerMessage.Define<string, string>(
            LogLevel.Debug,
            new EventId(3001, nameof(McpFederationRouter)),
            "Federating MCP request to backend {BackendName} at {Endpoint}");
}
