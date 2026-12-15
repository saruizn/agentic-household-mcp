using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Threading.RateLimiting;
using BuildingBlocks.Infrastructure.Auth;
using Gateway.Mcp;
using Microsoft.Extensions.Options;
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
    var section = builder.Configuration.GetSection("McpFederation:Backends");
    var configured = section.Get<List<McpBackendTarget>>();
    if (configured is { Count: > 0 })
    {
        options.Backends.AddRange(configured);
    }
    else
    {
        options.Backends.Add(new McpBackendTarget
        {
            Name = "core",
            BaseAddress = builder.Configuration["Services:core-host:http:0"] ?? "http://core-host",
            UriScheme = "core",
            McpPath = "/mcp",
        });
        options.Backends.Add(new McpBackendTarget
        {
            Name = "finance",
            BaseAddress = builder.Configuration["Services:finance-host:http:0"] ?? "http://finance-host",
            UriScheme = "finance",
            McpPath = "/mcp",
        });
    }
});

builder.Services.AddSingleton(new McpToolRouteRegistry());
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
    .WithHttpTransport(options => options.Stateless = true)
    .WithListToolsHandler(async (ctx, ct) =>
    {
        var router = ctx.Services!.GetRequiredService<McpFederationRouter>();
        return await router.ListToolsAsync(ct);
    })
    .WithCallToolHandler(async (ctx, ct) =>
    {
        var router = ctx.Services!.GetRequiredService<McpFederationRouter>();
        return await router.CallToolAsync(ctx.Params!, ct);
    })
    .WithListResourcesHandler(async (ctx, ct) =>
    {
        var router = ctx.Services!.GetRequiredService<McpFederationRouter>();
        return await router.ListResourcesAsync(ct);
    })
    .WithListResourceTemplatesHandler(async (ctx, ct) =>
    {
        var router = ctx.Services!.GetRequiredService<McpFederationRouter>();
        return await router.ListResourceTemplatesAsync(ct);
    })
    .WithReadResourceHandler(async (ctx, ct) =>
    {
        var router = ctx.Services!.GetRequiredService<McpFederationRouter>();
        return await router.ReadResourceAsync(ctx.Params!, ct);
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

// Unified public MCP facade aggregating all backend module hosts
app.MapMcp("/mcp")
    .RequireAuthorization()
    .RequireRateLimiting("gateway-default");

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
