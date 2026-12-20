using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Threading.RateLimiting;
using BuildingBlocks.Contracts;
using BuildingBlocks.Infrastructure.Auth;
using Gateway.Mcp;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

var wwwrootCandidate = Path.Combine(AppContext.BaseDirectory, "wwwroot");
var builder = Directory.Exists(wwwrootCandidate)
    ? WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        WebRootPath = wwwrootCandidate,
    })
    : WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddHouseholdJwtAuthentication(builder.Configuration, builder.Environment);

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (allowedOrigins.Length > 0 && !allowedOrigins.Contains("*", StringComparer.Ordinal))
        {
            policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod();
        }
        else if (!builder.Environment.IsProduction() || allowedOrigins.Contains("*", StringComparer.Ordinal))
        {
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
        }
    });
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("gateway-default", httpContext =>
    {
        var userId = httpContext.User.FindFirstValue(JwtRegisteredClaimNames.Sub)
            ?? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);

        var partitionKey = !string.IsNullOrWhiteSpace(userId)
            ? $"user:{userId}"
            : $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 10,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            });
    });
});

builder.Services.AddHttpClient("mcp-federation");

builder.Services.Configure<McpFederationOptions>(options =>
{
    var section = builder.Configuration.GetSection(McpFederationOptions.SectionName);
    section.Bind(options);
    if (options.Backends.Count == 0)
    {
        options.Backends.Add(new McpBackendTarget
        {
            Name = "core",
            ModuleName = ModuleNames.Core,
            BaseAddress = builder.Configuration["Services:core-host:http:0"] ?? "http://core-host",
            UriScheme = "core",
            McpPath = "/mcp",
            EntryResourceUriTemplate = ModuleCatalog.FindByName(ModuleNames.Core)?.EntryResourceUriTemplate,
        });
        options.Backends.Add(new McpBackendTarget
        {
            Name = "finance",
            ModuleName = ModuleNames.Finance,
            BaseAddress = builder.Configuration["Services:finance-host:http:0"] ?? "http://finance-host",
            UriScheme = "finance",
            McpPath = "/mcp",
            EntryResourceUriTemplate = ModuleCatalog.FindByName(ModuleNames.Finance)?.EntryResourceUriTemplate,
        });
        options.Backends.Add(new McpBackendTarget
        {
            Name = "pantry",
            ModuleName = ModuleNames.Pantry,
            BaseAddress = builder.Configuration["Services:pantry-host:http:0"] ?? "http://pantry-host",
            UriScheme = "pantry",
            McpPath = "/mcp",
            EntryResourceUriTemplate = ModuleCatalog.FindByName(ModuleNames.Pantry)?.EntryResourceUriTemplate,
        });
    }
});

builder.Services.AddSingleton(new McpToolRouteRegistry());
builder.Services.AddSingleton(sp =>
{
    var opts = sp.GetRequiredService<IOptions<McpFederationOptions>>().Value;
    return new McpSessionStateStore(opts.SessionIdleTimeout);
});
builder.Services.AddSingleton<UserModuleAccessService>();
builder.Services.AddScoped<McpFederationRouter>();

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation
        {
            Name = "agentic-household-gateway",
            Version = "1.0.0",
        };
    })
    .WithHttpTransport(options =>
    {
        options.SessionMode = HttpServerSessionMode.Stateful;
        options.ConfigureSessionOptions = (httpContext, serverOptions, _) =>
        {
            var scope = McpRouteScope.Parse(httpContext.Request.Path.Value);
            serverOptions.Capabilities ??= new ServerCapabilities();
            serverOptions.Capabilities.Tools ??= new ToolsCapability();
            serverOptions.Capabilities.Tools.ListChanged = !scope.IsSegmented;
            serverOptions.Capabilities.Resources ??= new ResourcesCapability();
            serverOptions.Capabilities.Resources.ListChanged = !scope.IsSegmented;
            serverOptions.ServerInstructions = scope.IsSegmented
                ? $"Ruta MCP segmentada para el módulo {scope.TargetModuleName}. Incluye Resources core:// en solo lectura."
                : "Servidor MCP federado Resource-First. Lee core://context/me para ver espacios, módulos activos y availableModules. Al leer un Resource de un módulo activo (p. ej. finance://...) o invocar open_module_context se desbloquean automáticamente sus herramientas mediante notifications/tools/list_changed.";
            return Task.CompletedTask;
        };
    })
    .WithListToolsHandler(async (ctx, ct) =>
    {
        var router = ctx.Services!.GetRequiredService<McpFederationRouter>();
        return await router.ListToolsAsync(ctx.Server, ct);
    })
    .WithCallToolHandler(async (ctx, ct) =>
    {
        var router = ctx.Services!.GetRequiredService<McpFederationRouter>();
        return await router.CallToolAsync(ctx.Params!, ctx.Server, ct);
    })
    .WithListResourcesHandler(async (ctx, ct) =>
    {
        var router = ctx.Services!.GetRequiredService<McpFederationRouter>();
        return await router.ListResourcesAsync(ctx.Server, ct);
    })
    .WithListResourceTemplatesHandler(async (ctx, ct) =>
    {
        var router = ctx.Services!.GetRequiredService<McpFederationRouter>();
        return await router.ListResourceTemplatesAsync(ctx.Server, ct);
    })
    .WithReadResourceHandler(async (ctx, ct) =>
    {
        var router = ctx.Services!.GetRequiredService<McpFederationRouter>();
        return await router.ReadResourceAsync(ctx.Params!, ctx.Server, ct);
    });

builder.Services
    .AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddServiceDiscoveryDestinationResolver();

var app = builder.Build();

app.MapDefaultEndpoints();
app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

// Unified public MCP facade aggregating active backend modules with progressive disclosure
app.MapMcp("/mcp")
    .RequireAuthorization()
    .RequireRateLimiting("gateway-default");

// Segmented sub-agent MCP routes (/mcp/core, /mcp/finance, etc.)
var federationOptions = app.Services.GetRequiredService<IOptions<McpFederationOptions>>().Value;
foreach (var backend in federationOptions.Backends)
{
    if (!string.IsNullOrWhiteSpace(backend.Name))
    {
        app.MapMcp($"/mcp/{backend.Name.Trim()}")
            .RequireAuthorization()
            .RequireRateLimiting("gateway-default");
    }
}

// Dev / Ephemeral Preview token issuer for Playground human testing (strictly forbidden in Production)
if (!app.Environment.IsProduction() &&
    app.Configuration.GetValue("Playground:EnableDevTokens", app.Environment.IsDevelopment()))
{
    app.MapPost("/dev/token", (DevTokenRequest request, IOptions<JwtAuthOptions> jwtOptions) =>
    {
        if (string.IsNullOrWhiteSpace(request.UserId))
        {
            return Results.BadRequest(new { error = "userId es obligatorio." });
        }

        var token = DevJwtTokenGenerator.GenerateToken(
            request.UserId.Trim(),
            request.Email,
            request.DisplayName,
            jwtOptions.Value);

        return Results.Ok(new
        {
            accessToken = token,
            tokenType = "Bearer",
            userId = request.UserId.Trim(),
            displayName = request.DisplayName ?? request.UserId.Trim(),
        });
    })
    .AllowAnonymous()
    .RequireRateLimiting("gateway-default");
}

// YARP reverse proxy for /api/core/* and /api/finance/*
app.MapReverseProxy()
    .RequireAuthorization()
    .RequireRateLimiting("gateway-default");

app.Run();

public partial class Program;
