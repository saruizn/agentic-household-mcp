using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using BuildingBlocks.Mcp;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Gateway.Mcp;

public sealed class McpFederationRouter(
    IOptions<McpFederationOptions> options,
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    McpToolRouteRegistry routeRegistry,
    McpSessionStateStore sessionState,
    UserModuleAccessService userModuleAccess,
    ILogger<McpFederationRouter> logger)
{
    public const string OpenModuleContextToolName = "open_module_context";

    private static readonly ActivitySource ActivitySource = new("AgenticHousehold");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonElement OpenModuleContextSchema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            module = new
            {
                type = "string",
                description = "Nombre del módulo activo a desbloquear (por ejemplo FINANCE o PANTRY).",
            },
            workspaceId = new
            {
                type = "string",
                format = "uuid",
                description = "UUID opcional del espacio para devolver también su Resource de entrada.",
            },
        },
        required = new[] { "module" },
        additionalProperties = false,
    });

    public async Task<ListToolsResult> ListToolsAsync(McpServer server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);

        using var activity = ActivitySource.StartActivity("Gateway MCP tools/list", ActivityKind.Server);
        var routeScope = GetRouteScope();
        var userId = GetCurrentUserId();
        var authHeader = GetAuthorizationHeader();
        var now = DateTimeOffset.UtcNow;

        List<McpBackendTarget> visibleBackends;
        List<McpBackendTarget> dormantBackends = [];

        if (routeScope.IsSegmented)
        {
            visibleBackends = options.Value.Backends
                .Where(b => string.Equals(b.EffectiveModuleName, routeScope.TargetModuleName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        else
        {
            var userSnapshot = await userModuleAccess.GetUserContextAsync(userId, authHeader, cancellationToken);
            sessionState.PruneDisabledModules(server.SessionId, userId, userSnapshot.EnabledModules);

            var activeBackends = options.Value.Backends
                .Where(b => userSnapshot.EnabledModules.Contains(b.EffectiveModuleName))
                .ToList();

            if (options.Value.DiscoveryMode == McpDiscoveryMode.ActiveModulesOnly)
            {
                visibleBackends = activeBackends;
            }
            else
            {
                var unlocked = sessionState.GetUnlockedModules(server.SessionId, userId);
                visibleBackends = activeBackends
                    .Where(b => string.Equals(b.EffectiveModuleName, ModuleNames.Core, StringComparison.OrdinalIgnoreCase) ||
                                unlocked.Contains(b.EffectiveModuleName))
                    .ToList();
                dormantBackends = activeBackends
                    .Where(b => !string.Equals(b.EffectiveModuleName, ModuleNames.Core, StringComparison.OrdinalIgnoreCase) &&
                                !unlocked.Contains(b.EffectiveModuleName))
                    .ToList();
            }
        }

        var allTools = new List<Tool>();
        var succeededBackends = 0;
        Exception? lastError = null;

        foreach (var backend in visibleBackends)
        {
            try
            {
                await using var client = await CreateBackendClientAsync(backend, cancellationToken);
                var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
                routeRegistry.UpdateBackendRoutes(backend, tools.Select(t => t.Name), now);
                foreach (var tool in tools)
                {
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

        if (visibleBackends.Count > 0 && succeededBackends == 0 && lastError is not null)
        {
            throw lastError;
        }

        if (!routeScope.IsSegmented && dormantBackends.Count > 0)
        {
            allTools.Add(BuildOpenModuleContextTool(dormantBackends));
        }

        activity?.SetTag("mcp.tools.count", allTools.Count);
        activity?.SetTag("mcp.route.segmented", routeScope.IsSegmented);
        return new ListToolsResult { Tools = allTools };
    }

    public async Task<CallToolResult> CallToolAsync(
        CallToolRequestParams request,
        McpServer server,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(server);

        using var activity = ActivitySource.StartActivity($"Gateway MCP tools/call {request.Name}", ActivityKind.Server);
        activity?.SetTag("mcp.tool.name", request.Name);

        var routeScope = GetRouteScope();
        var userId = GetCurrentUserId();
        var authHeader = GetAuthorizationHeader();

        if (string.Equals(request.Name, OpenModuleContextToolName, StringComparison.Ordinal))
        {
            if (routeScope.IsSegmented)
            {
                var path = httpContextAccessor.HttpContext?.Request.Path.Value ?? "/mcp";
                return McpResponseFormatter.ToErrorCallToolResult(new DomainError(
                    "TOOL_NOT_AVAILABLE_IN_ROUTE",
                    $"La herramienta '{request.Name}' solo está disponible en la fachada unificada '/mcp', no en '{path}'.",
                    SuggestedNextStep: "Usa la fachada principal '/mcp' para descubrimiento progresivo o invoca directamente las tools de esta ruta."));
            }

            return await HandleOpenModuleContextAsync(request, server, userId, authHeader, cancellationToken);
        }

        var now = DateTimeOffset.UtcNow;
        var refreshScope = routeScope.IsSegmented
            ? options.Value.Backends
                .Where(b => string.Equals(b.EffectiveModuleName, routeScope.TargetModuleName, StringComparison.OrdinalIgnoreCase))
                .ToList()
            : options.Value.Backends.ToList();

        if (!routeRegistry.TryGetRoute(request.Name, now, out var backend) || backend is null)
        {
            if (routeRegistry.CanRefreshOnMiss(now) || routeRegistry.HasAnyStaleOrMissingBackend(refreshScope, now))
            {
                routeRegistry.MarkRefreshAttempted(now);
                await RefreshBackendRoutesAsync(refreshScope, cancellationToken);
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

        if (routeScope.IsSegmented &&
            !string.Equals(backend.EffectiveModuleName, routeScope.TargetModuleName, StringComparison.OrdinalIgnoreCase))
        {
            var path = httpContextAccessor.HttpContext?.Request.Path.Value ?? "/mcp";
            return McpResponseFormatter.ToErrorCallToolResult(new DomainError(
                "TOOL_NOT_AVAILABLE_IN_ROUTE",
                $"La herramienta '{request.Name}' pertenece al módulo '{backend.EffectiveModuleName}' y no está expuesta en '{path}'.",
                SuggestedNextStep: "Usa la ruta unificada '/mcp' o el endpoint del módulo dueño."));
        }

        activity?.SetTag("mcp.target.backend", backend.Name);

        await using var client = await CreateBackendClientAsync(backend, cancellationToken);
        var args = request.Arguments is not null
            ? request.Arguments.ToDictionary(kv => kv.Key, kv => (object?)kv.Value)
            : new Dictionary<string, object?>();

        var result = await client.CallToolAsync(request.Name, args, cancellationToken: cancellationToken);

        if (!routeScope.IsSegmented && result.IsError != true)
        {
            if (string.Equals(backend.EffectiveModuleName, ModuleNames.Core, StringComparison.OrdinalIgnoreCase))
            {
                var affectsMembershipOrModules = request.Name is "create_workspace" or "manage_member_link"
                    or "update_workspace_context" or "upsert_workspace_members";

                if (request.Name is "create_workspace" or "manage_member_link")
                {
                    userModuleAccess.InvalidateUser(userId);
                }
                else if (request.Name is "update_workspace_context" or "upsert_workspace_members")
                {
                    userModuleAccess.InvalidateAll();
                }

                if (affectsMembershipOrModules)
                {
                    var freshSnapshot = await userModuleAccess.GetUserContextAsync(userId, authHeader, cancellationToken);
                    sessionState.PruneDisabledModules(server.SessionId, userId, freshSnapshot.EnabledModules);
                    await SendListChangedSafeAsync(server, NotificationMethods.ResourceListChangedNotification, cancellationToken);
                    await SendListChangedSafeAsync(server, NotificationMethods.ToolListChangedNotification, cancellationToken);
                }
            }
            else if (options.Value.DiscoveryMode == McpDiscoveryMode.Progressive &&
                     sessionState.TryUnlockModule(server.SessionId, userId, backend.EffectiveModuleName))
            {
                await SendListChangedSafeAsync(server, NotificationMethods.ToolListChangedNotification, cancellationToken);
            }
        }

        return result;
    }

    public async Task<ListResourcesResult> ListResourcesAsync(McpServer server, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);

        using var activity = ActivitySource.StartActivity("Gateway MCP resources/list", ActivityKind.Server);
        var targetBackends = await GetResourceDiscoveryBackendsAsync(GetRouteScope(), cancellationToken);
        var allResources = new List<Resource>();
        var succeededBackends = 0;
        Exception? lastError = null;

        foreach (var backend in targetBackends)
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

        if (targetBackends.Count > 0 && succeededBackends == 0 && lastError is not null)
        {
            throw lastError;
        }

        return new ListResourcesResult { Resources = allResources };
    }

    public async Task<ListResourceTemplatesResult> ListResourceTemplatesAsync(
        McpServer server,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);

        using var activity = ActivitySource.StartActivity("Gateway MCP resources/templates/list", ActivityKind.Server);
        var targetBackends = await GetResourceDiscoveryBackendsAsync(GetRouteScope(), cancellationToken);
        var allTemplates = new List<ResourceTemplate>();
        var succeededBackends = 0;
        Exception? lastError = null;

        foreach (var backend in targetBackends)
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

        if (targetBackends.Count > 0 && succeededBackends == 0 && lastError is not null)
        {
            throw lastError;
        }

        return new ListResourceTemplatesResult { ResourceTemplates = allTemplates };
    }

    public async Task<ReadResourceResult> ReadResourceAsync(
        ReadResourceRequestParams request,
        McpServer server,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(server);

        var requestedUri = request.Uri ?? string.Empty;
        using var activity = ActivitySource.StartActivity("Gateway MCP resources/read", ActivityKind.Server);
        activity?.SetTag("mcp.resource.uri", requestedUri);

        var routeScope = GetRouteScope();
        var schemePrefix = ExtractScheme(requestedUri);
        var backend = options.Value.Backends.FirstOrDefault(b =>
            string.Equals(b.UriScheme, schemePrefix, StringComparison.OrdinalIgnoreCase));

        var allowedInSegmented = !routeScope.IsSegmented || (backend is not null &&
            (string.Equals(backend.EffectiveModuleName, routeScope.TargetModuleName, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(backend.EffectiveModuleName, ModuleNames.Core, StringComparison.OrdinalIgnoreCase)));

        if (backend is null || !allowedInSegmented)
        {
            var errorText = DomainError.NotFound(
                "RESOURCE_SCHEME_NOT_FOUND",
                $"Ningún módulo disponible en esta ruta atiende el esquema '{schemePrefix}://'.",
                currentContext: $"RequestedUri={requestedUri}",
                suggestedNextStep: "Consulta resources/list o resources/templates/list para obtener los esquemas válidos en esta ruta.")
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
        var result = await client.ReadResourceAsync(requestedUri, cancellationToken: cancellationToken);

        if (!routeScope.IsSegmented &&
            options.Value.DiscoveryMode == McpDiscoveryMode.Progressive &&
            !string.Equals(backend.EffectiveModuleName, ModuleNames.Core, StringComparison.OrdinalIgnoreCase) &&
            !HasErrorResourcePayload(result))
        {
            var userId = GetCurrentUserId();
            var userSnapshot = await userModuleAccess.GetUserContextAsync(userId, GetAuthorizationHeader(), cancellationToken);
            if (userSnapshot.EnabledModules.Contains(backend.EffectiveModuleName) &&
                sessionState.TryUnlockModule(server.SessionId, userId, backend.EffectiveModuleName))
            {
                if (routeRegistry.IsBackendStale(backend.Name, DateTimeOffset.UtcNow))
                {
                    var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
                    routeRegistry.UpdateBackendRoutes(backend, tools.Select(t => t.Name), DateTimeOffset.UtcNow);
                }

                await SendListChangedSafeAsync(server, NotificationMethods.ToolListChangedNotification, cancellationToken);
            }
        }

        return result;
    }

    private async Task<CallToolResult> HandleOpenModuleContextAsync(
        CallToolRequestParams request,
        McpServer server,
        string? userId,
        AuthenticationHeaderValue? authHeader,
        CancellationToken cancellationToken)
    {
        var moduleArg = ReadStringArgument(request.Arguments, "module");
        if (string.IsNullOrWhiteSpace(moduleArg))
        {
            return McpResponseFormatter.ToErrorCallToolResult(DomainError.Validation(
                "El parámetro 'module' es obligatorio.",
                suggestedNextStep: "Indica el nombre del módulo activo que quieres abrir (por ejemplo FINANCE o PANTRY)."));
        }

        var moduleName = ModuleNames.Normalize(moduleArg);
        var workspaceIdArg = ReadStringArgument(request.Arguments, "workspaceId");
        Guid? explicitWorkspaceId = null;
        if (!string.IsNullOrWhiteSpace(workspaceIdArg))
        {
            if (!Guid.TryParse(workspaceIdArg.Trim(), out var parsedWs) || parsedWs == Guid.Empty)
            {
                return McpResponseFormatter.ToErrorCallToolResult(DomainError.Validation(
                    $"El workspaceId '{workspaceIdArg}' no es un UUID válido.",
                    suggestedNextStep: "Consulta core://context/me para obtener los workspaceId activos."));
            }

            explicitWorkspaceId = parsedWs;
        }

        var userSnapshot = await userModuleAccess.GetUserContextAsync(userId, authHeader, cancellationToken);
        if (!userSnapshot.EnabledModules.Contains(moduleName))
        {
            return McpResponseFormatter.ToErrorCallToolResult(DomainError.Conflict(
                "MODULE_NOT_ENABLED_FOR_USER",
                $"El módulo '{moduleName}' no está habilitado en ninguno de tus espacios activos.",
                currentContext: $"EnabledModules={string.Join(", ", userSnapshot.EnabledModules.OrderBy(m => m, StringComparer.Ordinal))}",
                suggestedNextStep: "Consulta core://context/me para ver availableModules o actívalo con update_workspace_context."));
        }

        var backend = options.Value.Backends.FirstOrDefault(b =>
            string.Equals(b.EffectiveModuleName, moduleName, StringComparison.OrdinalIgnoreCase));
        if (backend is null)
        {
            return McpResponseFormatter.ToErrorCallToolResult(DomainError.NotFound(
                "MODULE_HOST_NOT_AVAILABLE",
                $"No hay ningún backend MCP registrado para el módulo '{moduleName}'.",
                suggestedNextStep: "Revisa los módulos disponibles en el catálogo actual del servidor."));
        }

        await using var client = await CreateBackendClientAsync(backend, cancellationToken);
        var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
        var toolNames = tools.Select(t => t.Name).ToArray();
        routeRegistry.UpdateBackendRoutes(backend, toolNames, DateTimeOffset.UtcNow);

        var newlyUnlocked = sessionState.TryUnlockModule(server.SessionId, userId, moduleName);

        Guid? resolvedWorkspaceId = explicitWorkspaceId;
        if (!resolvedWorkspaceId.HasValue)
        {
            var matchingWorkspaces = userSnapshot.WorkspaceModules
                .Where(kv => kv.Value.Contains(moduleName))
                .Select(kv => kv.Key)
                .ToList();

            if (matchingWorkspaces.Count == 1)
            {
                resolvedWorkspaceId = matchingWorkspaces[0];
            }
        }

        string? entryUri = null;
        string? entryResourceText = null;
        var template = !string.IsNullOrWhiteSpace(backend.EntryResourceUriTemplate)
            ? backend.EntryResourceUriTemplate
            : ModuleCatalog.FindByName(moduleName)?.EntryResourceUriTemplate;

        if (resolvedWorkspaceId.HasValue && !string.IsNullOrWhiteSpace(template))
        {
            entryUri = template.Replace(
                "{workspaceId}",
                resolvedWorkspaceId.Value.ToString("D"),
                StringComparison.OrdinalIgnoreCase);

            var readResult = await client.ReadResourceAsync(entryUri, cancellationToken: cancellationToken);
            entryResourceText = string.Join(
                Environment.NewLine,
                readResult.Contents.OfType<TextResourceContents>().Select(c => c.Text));
        }

        if (newlyUnlocked)
        {
            await SendListChangedSafeAsync(server, NotificationMethods.ToolListChangedNotification, cancellationToken);
        }

        var breakdownLines = new List<string>
        {
            $"- Herramientas desbloqueadas ({toolNames.Length}): {string.Join(", ", toolNames)}",
        };

        if (!string.IsNullOrWhiteSpace(entryUri) && entryResourceText is not null)
        {
            breakdownLines.Add($"- Resource inicial leído ({entryUri}):");
            breakdownLines.Add(entryResourceText);
        }
        else
        {
            breakdownLines.Add("- Sin lectura automática de Resource (indica workspaceId si tienes varios espacios o lee directamente el Resource del módulo).");
        }

        object? parsedPreview = null;
        if (!string.IsNullOrWhiteSpace(entryResourceText))
        {
            try
            {
                parsedPreview = JsonSerializer.Deserialize<JsonElement>(entryResourceText, JsonOptions);
            }
            catch (JsonException)
            {
                parsedPreview = entryResourceText;
            }
        }

        return McpResponseFormatter.ToSuccessCallToolResult(new McpToolResponsePayload(
            ConfirmationAndDiff: $"+ Módulo '{moduleName}' desbloqueado para esta sesión MCP ({toolNames.Length} herramienta/s disponibles).",
            DomainBreakdown: string.Join(Environment.NewLine, breakdownLines),
            WarningsAndSummary: "Catálogo actualizado mediante notifications/tools/list_changed.",
            StructuredData: new
            {
                module = moduleName,
                newlyUnlocked,
                unlockedTools = toolNames,
                workspaceId = resolvedWorkspaceId,
                entryResourceUri = entryUri,
                entryResource = parsedPreview,
            }));
    }

    private async Task<IReadOnlyList<McpBackendTarget>> GetResourceDiscoveryBackendsAsync(
        McpRouteScope routeScope,
        CancellationToken cancellationToken)
    {
        if (routeScope.IsSegmented)
        {
            return options.Value.Backends
                .Where(b => string.Equals(b.EffectiveModuleName, routeScope.TargetModuleName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(b.EffectiveModuleName, ModuleNames.Core, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var userSnapshot = await userModuleAccess.GetUserContextAsync(
            GetCurrentUserId(),
            GetAuthorizationHeader(),
            cancellationToken);

        return options.Value.Backends
            .Where(b => userSnapshot.EnabledModules.Contains(b.EffectiveModuleName))
            .ToList();
    }

    private async Task RefreshBackendRoutesAsync(
        IReadOnlyList<McpBackendTarget> backends,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var backend in backends)
        {
            try
            {
                await using var client = await CreateBackendClientAsync(backend, cancellationToken);
                var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
                routeRegistry.UpdateBackendRoutes(backend, tools.Select(t => t.Name), now);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogBackendUnavailable(logger, backend.Name, "route-refresh", ex);
            }
        }
    }

    private async Task SendListChangedSafeAsync(
        McpServer server,
        string notificationMethod,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(server.SessionId))
        {
            return;
        }

        try
        {
            await server.SendNotificationAsync(notificationMethod, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogNotificationFailed(logger, notificationMethod, server.SessionId, ex);
        }
    }

    private static Tool BuildOpenModuleContextTool(IReadOnlyList<McpBackendTarget> dormantBackends)
    {
        var dormantList = string.Join(", ", dormantBackends.Select(b => b.EffectiveModuleName));
        return new Tool
        {
            Name = OpenModuleContextToolName,
            Description = $"Desbloquea bajo demanda las herramientas de un módulo activo en el espacio y devuelve su Resource inicial. Módulos disponibles para desbloquear en esta sesión: {dormantList}. (También puedes desbloquear un módulo leyendo directamente su Resource).",
            InputSchema = OpenModuleContextSchema,
        };
    }

    private static bool HasErrorResourcePayload(ReadResourceResult result)
    {
        foreach (var textContent in result.Contents.OfType<TextResourceContents>())
        {
            var text = textContent.Text;
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error", out _))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                if (text.Contains('[') && text.Contains("Siguiente paso sugerido:", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? ReadStringArgument(IDictionary<string, JsonElement>? arguments, string key)
    {
        if (arguments is null)
        {
            return null;
        }

        foreach (var kv in arguments)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) &&
                kv.Value.ValueKind == JsonValueKind.String)
            {
                return kv.Value.GetString();
            }
        }

        return null;
    }

    private McpRouteScope GetRouteScope() =>
        McpRouteScope.Parse(httpContextAccessor.HttpContext?.Request.Path.Value);

    private string? GetCurrentUserId()
    {
        var user = httpContextAccessor.HttpContext?.User;
        return user?.FindFirstValue(JwtRegisteredClaimNames.Sub)
            ?? user?.FindFirstValue(ClaimTypes.NameIdentifier);
    }

    private AuthenticationHeaderValue? GetAuthorizationHeader()
    {
        var incomingHeaders = httpContextAccessor.HttpContext?.Request.Headers;
        if (incomingHeaders is not null &&
            incomingHeaders.TryGetValue("Authorization", out var authHeader) &&
            AuthenticationHeaderValue.TryParse(authHeader.ToString(), out var parsedAuth))
        {
            return parsedAuth;
        }

        return null;
    }

    private async Task<McpClient> CreateBackendClientAsync(
        McpBackendTarget backend,
        CancellationToken cancellationToken)
    {
        var httpClient = httpClientFactory.CreateClient("mcp-federation");
        var authHeader = GetAuthorizationHeader();
        if (authHeader is not null)
        {
            httpClient.DefaultRequestHeaders.Authorization = authHeader;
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

    private static readonly Action<ILogger, string, string, Exception?> LogNotificationFailed =
        LoggerMessage.Define<string, string>(
            LogLevel.Debug,
            new EventId(3003, nameof(McpFederationRouter)),
            "Failed to send MCP notification {Method} on session {SessionId}");
}
