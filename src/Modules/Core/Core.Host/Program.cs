using BuildingBlocks.Application;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using BuildingBlocks.Infrastructure.Auth;
using Core.Application.Features.CreateWorkspace;
using Core.Application.Features.ManageMemberLink;
using Core.Application.Features.ReadContext;
using Core.Application.Features.UpdateWorkspaceContext;
using Core.Application.Features.UpsertWorkspaceMembers;
using Core.Host.Mcp;
using Core.Infrastructure;
using Core.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddHouseholdJwtAuthentication(builder.Configuration, builder.Environment);
builder.Services.AddBuildingBlocksApplication(typeof(CreateWorkspaceCommand).Assembly);
builder.Services.AddCoreInfrastructure(
    builder.Configuration,
    enableBackgroundWorkers: builder.Configuration.GetValue("Messaging:EnableWorkers", true));

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new()
        {
            Name = "agentic-household-core",
            Version = "1.0.0",
        };
    })
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<CoreMcpTools>()
    .WithResources<CoreMcpResources>();

var app = builder.Build();

if (app.Configuration.GetValue("Database:AutoMigrate", true))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
    await BuildingBlocks.Infrastructure.Persistence.DatabaseMigrationExtensions.MigrateWithAdvisoryLockAsync(
        db,
        "agentic_household_core_migrations");
}

app.MapDefaultEndpoints();
app.UseAuthentication();
app.UseAuthorization();

app.MapMcp("/mcp").RequireAuthorization();

var api = app.MapGroup("/api/core").RequireAuthorization();

api.MapGet("/context/me", async (ISender sender, CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(new GetMyContextQuery(), ct)));

api.MapGet("/workspaces/{workspaceId:guid}", async (Guid workspaceId, ISender sender, CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(new GetWorkspaceDetailQuery(workspaceId), ct)));

api.MapPost("/workspaces", async (CreateWorkspaceCommand command, ISender sender, CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(command, ct), created: true));

api.MapPost("/workspaces/{workspaceId:guid}/members/batch", async (
    Guid workspaceId,
    UpsertWorkspaceMembersCommand body,
    ISender sender,
    CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(body with { WorkspaceId = workspaceId }, ct)));

api.MapPost("/member-links", async (ManageMemberLinkCommand command, ISender sender, CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(command, ct)));

api.MapPut("/workspaces/{workspaceId:guid}/context", async (
    Guid workspaceId,
    UpdateWorkspaceContextCommand body,
    ISender sender,
    CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(body with { WorkspaceId = workspaceId }, ct)));

app.Run();

static Microsoft.AspNetCore.Http.IResult ToHttpResult<T>(Result<T> result, bool created = false)
{
    if (result.IsSuccess)
    {
        return created
            ? Results.Json(result.Value, statusCode: StatusCodes.Status201Created)
            : Results.Ok(result.Value);
    }

    var statusCode = result.Error.Code switch
    {
        "UNAUTHORIZED" => StatusCodes.Status401Unauthorized,
        "FORBIDDEN" => StatusCodes.Status403Forbidden,
        "VALIDATION_ERROR" => StatusCodes.Status400BadRequest,
        var c when c.EndsWith("_NOT_FOUND", StringComparison.Ordinal) => StatusCodes.Status404NotFound,
        _ => StatusCodes.Status409Conflict,
    };

    return Results.Json(
        new
        {
            code = result.Error.Code,
            message = result.Error.Message,
            currentContext = result.Error.CurrentContext,
            suggestedNextStep = result.Error.SuggestedNextStep,
            formatted = result.Error.ToFormattedAgentMessage(),
        },
        statusCode: statusCode);
}

public partial class Program;
