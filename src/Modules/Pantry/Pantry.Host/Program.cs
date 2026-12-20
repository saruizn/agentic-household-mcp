using BuildingBlocks.Application;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using BuildingBlocks.Infrastructure.Auth;
using Pantry.Application.Features.ManageShoppingList;
using Pantry.Application.Features.ManageShoppingTrip;
using Pantry.Application.Features.ReadPantry;
using Pantry.Application.Features.UpsertPantryItems;
using Pantry.Host.Mcp;
using Pantry.Infrastructure;
using Pantry.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddHouseholdJwtAuthentication(builder.Configuration, builder.Environment);
builder.Services.AddBuildingBlocksApplication(typeof(UpsertPantryItemsCommand).Assembly);
builder.Services.AddPantryInfrastructure(
    builder.Configuration,
    enableBackgroundWorkers: builder.Configuration.GetValue("Messaging:EnableWorkers", true));

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new()
        {
            Name = "agentic-household-pantry",
            Version = "1.0.0",
        };
    })
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<PantryMcpTools>()
    .WithResources<PantryMcpResources>();

var app = builder.Build();

if (app.Configuration.GetValue("Database:AutoMigrate", true))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<PantryDbContext>();
    await BuildingBlocks.Infrastructure.Persistence.DatabaseMigrationExtensions.MigrateWithAdvisoryLockAsync(
        db,
        "agentic_household_pantry_migrations");
}

app.MapDefaultEndpoints();
app.UseAuthentication();
app.UseAuthorization();

app.MapMcp("/mcp").RequireAuthorization();

var api = app.MapGroup("/api/pantry").RequireAuthorization();

api.MapGet("/workspaces/{workspaceId:guid}/inventory", async (Guid workspaceId, ISender sender, CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(new GetPantryInventoryQuery(workspaceId), ct)));

api.MapGet("/workspaces/{workspaceId:guid}/shopping", async (Guid workspaceId, int? limit, ISender sender, CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(new GetShoppingStateQuery(workspaceId, limit ?? 10), ct)));

api.MapPost("/workspaces/{workspaceId:guid}/items", async (
    Guid workspaceId,
    UpsertPantryItemsCommand body,
    ISender sender,
    CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(body with { WorkspaceId = workspaceId }, ct)));

api.MapPost("/workspaces/{workspaceId:guid}/shopping-list", async (
    Guid workspaceId,
    ManageShoppingListCommand body,
    ISender sender,
    CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(body with { WorkspaceId = workspaceId }, ct)));

api.MapPost("/workspaces/{workspaceId:guid}/shopping-trips", async (
    Guid workspaceId,
    ManageShoppingTripCommand body,
    ISender sender,
    CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(body with { WorkspaceId = workspaceId }, ct)));

app.Run();

static Microsoft.AspNetCore.Http.IResult ToHttpResult<T>(Result<T> result, bool created = false)
{
    if (result.IsSuccess)
    {
        return created ? Results.Created(string.Empty, result.Value) : Results.Ok(result.Value);
    }

    var status = result.Error.Code switch
    {
        "WORKSPACE_NOT_FOUND" or "ITEM_NOT_FOUND" or "TRIP_NOT_FOUND" => StatusCodes.Status404NotFound,
        "FORBIDDEN_NOT_MEMBER" or "MODULE_DISABLED" => StatusCodes.Status403Forbidden,
        _ => StatusCodes.Status400BadRequest,
    };

    return Results.Json(
        new
        {
            code = result.Error.Code,
            message = result.Error.Message,
            currentContext = result.Error.CurrentContext,
            suggestedNextStep = result.Error.SuggestedNextStep,
        },
        statusCode: status);
}

public partial class Program;
