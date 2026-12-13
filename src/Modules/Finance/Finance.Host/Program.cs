using BuildingBlocks.Application;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Domain;
using BuildingBlocks.Infrastructure.Auth;
using Finance.Application.Features.ConfigureWorkspace;
using Finance.Application.Features.ManageRecurringExpenses;
using Finance.Application.Features.ReadFinance;
using Finance.Application.Features.RecordExpense;
using Finance.Application.Features.RecordSettlement;
using Finance.Application.Features.VoidOrCorrectEntry;
using Finance.Host.Mcp;
using Finance.Infrastructure;
using Finance.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddHouseholdJwtAuthentication(builder.Configuration, builder.Environment);
builder.Services.AddBuildingBlocksApplication(typeof(RecordExpenseCommand).Assembly);
builder.Services.AddFinanceInfrastructure(
    builder.Configuration,
    enableBackgroundWorkers: builder.Configuration.GetValue("Messaging:EnableWorkers", true));

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new()
        {
            Name = "agentic-household-finance",
            Version = "1.0.0",
        };
    })
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<FinanceMcpTools>()
    .WithResources<FinanceMcpResources>();

var app = builder.Build();

if (app.Configuration.GetValue("Database:AutoMigrate", true))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<FinanceDbContext>();
    await BuildingBlocks.Infrastructure.Persistence.DatabaseMigrationExtensions.MigrateWithAdvisoryLockAsync(
        db,
        "agentic_household_finance_migrations");
}

app.MapDefaultEndpoints();
app.UseAuthentication();
app.UseAuthorization();

app.MapMcp("/mcp").RequireAuthorization();

var api = app.MapGroup("/api/finance").RequireAuthorization();

api.MapGet("/workspaces/{workspaceId:guid}/summary", async (Guid workspaceId, ISender sender, CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(new GetFinanceSummaryQuery(workspaceId), ct)));

api.MapGet("/workspaces/{workspaceId:guid}/ledger", async (Guid workspaceId, int? limit, ISender sender, CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(new GetFinanceLedgerQuery(workspaceId, limit ?? 50), ct)));

api.MapPut("/workspaces/{workspaceId:guid}/config", async (
    Guid workspaceId,
    ConfigureFinanceWorkspaceCommand body,
    ISender sender,
    CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(body with { WorkspaceId = workspaceId }, ct)));

api.MapPost("/workspaces/{workspaceId:guid}/expenses", async (
    Guid workspaceId,
    RecordExpenseCommand body,
    ISender sender,
    CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(body with { WorkspaceId = workspaceId }, ct), created: true));

api.MapPost("/workspaces/{workspaceId:guid}/entries/{entryId:guid}/void", async (
    Guid workspaceId,
    Guid entryId,
    VoidOrCorrectEntryCommand body,
    ISender sender,
    CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(body with { WorkspaceId = workspaceId, EntryId = entryId }, ct)));

api.MapPost("/workspaces/{workspaceId:guid}/settlements", async (
    Guid workspaceId,
    RecordSettlementCommand body,
    ISender sender,
    CancellationToken ct) =>
    ToHttpResult(await sender.SendAsync(body with { WorkspaceId = workspaceId }, ct), created: true));

api.MapPost("/workspaces/{workspaceId:guid}/recurring", async (
    Guid workspaceId,
    ManageRecurringExpensesCommand body,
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
