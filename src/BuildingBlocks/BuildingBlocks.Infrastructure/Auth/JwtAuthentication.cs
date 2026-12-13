using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using BuildingBlocks.Application.Abstractions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace BuildingBlocks.Infrastructure.Auth;

public sealed class JwtAuthOptions
{
    public const string SectionName = "Jwt";
    public const string DefaultIssuer = "agentic-household-mcp";
    public const string DefaultAudience = "agentic-household-mcp-clients";
    public const string DefaultDevSigningKey = "agentic-household-dev-signing-key-change-in-production-32bytes!";

    public string Issuer { get; set; } = DefaultIssuer;
    public string Audience { get; set; } = DefaultAudience;
    public string SigningKey { get; set; } = DefaultDevSigningKey;
}

public static class DevJwtTokenGenerator
{
    public static string GenerateToken(
        string userId,
        string? email = null,
        string? displayName = null,
        JwtAuthOptions? options = null,
        TimeSpan? lifetime = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var opts = options ?? new JwtAuthOptions();
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(opts.SigningKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
        };

        if (!string.IsNullOrWhiteSpace(email))
        {
            claims.Add(new Claim(JwtRegisteredClaimNames.Email, email));
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            claims.Add(new Claim(JwtRegisteredClaimNames.Name, displayName));
        }

        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(
            issuer: opts.Issuer,
            audience: opts.Audience,
            claims: claims,
            notBefore: now,
            expires: now.Add(lifetime ?? TimeSpan.FromHours(12)),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

public sealed class HttpContextCurrentUser(IHttpContextAccessor httpContextAccessor) : ICurrentUser
{
    public bool IsAuthenticated =>
        httpContextAccessor.HttpContext?.User.Identity?.IsAuthenticated == true &&
        !string.IsNullOrWhiteSpace(TryGetSub());

    public string UserId => TryGetSub() ?? string.Empty;

    public string? Email =>
        httpContextAccessor.HttpContext?.User.FindFirstValue(JwtRegisteredClaimNames.Email)
        ?? httpContextAccessor.HttpContext?.User.FindFirstValue(ClaimTypes.Email);

    public string? DisplayName =>
        httpContextAccessor.HttpContext?.User.FindFirstValue(JwtRegisteredClaimNames.Name)
        ?? httpContextAccessor.HttpContext?.User.FindFirstValue(ClaimTypes.Name);

    private string? TryGetSub() =>
        httpContextAccessor.HttpContext?.User.FindFirstValue(JwtRegisteredClaimNames.Sub)
        ?? httpContextAccessor.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier);
}

public static class AuthenticationExtensions
{
    public static void ValidateSecurityConfiguration(JwtAuthOptions options, IHostEnvironment? environment)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (environment is not null && environment.IsProduction())
        {
            if (string.IsNullOrWhiteSpace(options.SigningKey) ||
                options.SigningKey.Length < 32 ||
                string.Equals(options.SigningKey, JwtAuthOptions.DefaultDevSigningKey, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Jwt:SigningKey must be configured to a strong secret (>= 32 characters) distinct from DefaultDevSigningKey in Production.");
            }
        }
    }

    public static IServiceCollection AddHouseholdJwtAuthentication(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment? environment = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var jwtOptions = new JwtAuthOptions();
        configuration.GetSection(JwtAuthOptions.SectionName).Bind(jwtOptions);
        ValidateSecurityConfiguration(jwtOptions, environment);
        services.Configure<JwtAuthOptions>(configuration.GetSection(JwtAuthOptions.SectionName));

        services.AddHttpContextAccessor();
        services.TryAddScoped<ICurrentUser, HttpContextCurrentUser>();

        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SigningKey));

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtOptions.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwtOptions.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = signingKey,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(1),
                    NameClaimType = JwtRegisteredClaimNames.Sub,
                };
            });

        services.AddAuthorization();
        return services;
    }
}
