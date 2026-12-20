using System.ComponentModel;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Mcp;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Pantry.Application.Features.ManageShoppingList;
using Pantry.Application.Features.ManageShoppingTrip;
using Pantry.Application.Features.ReadPantry;
using Pantry.Application.Features.UpsertPantryItems;

namespace Pantry.Host.Mcp;

[McpServerResourceType]
public sealed class PantryMcpResources(ISender sender)
{
    [McpServerResource(
        UriTemplate = "pantry://workspaces/{workspaceId}/inventory",
        Name = "pantry_workspace_inventory",
        Title = "Inventario cualitativo de despensa y alertas de caducidad/esenciales",
        MimeType = "application/json")]
    [Description("Devuelve todos los productos del hogar con su nivel cualitativo (HIGH/LOW/OUT/UNCLEAR), si son indispensables (isEssential), fecha de caducidad (expiresOn), si están en la lista de la compra, alertas (caducados, próximos a caducar, esenciales bajos) e indicaciones de onboarding si la despensa está vacía.")]
    public async Task<string> GetInventoryAsync(
        [Description("UUID del espacio de convivencia.")] Guid workspaceId,
        CancellationToken cancellationToken)
    {
        var result = await sender.SendAsync(new GetPantryInventoryQuery(workspaceId), cancellationToken);
        return result.IsSuccess
            ? McpResponseFormatter.SerializeResourceJson(result.Value)
            : McpResponseFormatter.SerializeResourceJson(new { error = result.Error.ToFormattedAgentMessage() });
    }

    [McpServerResource(
        UriTemplate = "pantry://workspaces/{workspaceId}/shopping",
        Name = "pantry_workspace_shopping",
        Title = "Lista de la compra actual y compras en curso o recientes",
        MimeType = "application/json")]
    [Description("Devuelve la lista de la compra activa (productos con onShoppingList=true y sus observaciones), las compras en curso (IN_PROGRESS) y las compras recientes (COMPLETED/CANCELLED), junto al estado del módulo FINANCE y los miembros activos.")]
    public async Task<string> GetShoppingAsync(
        [Description("UUID del espacio de convivencia.")] Guid workspaceId,
        CancellationToken cancellationToken)
    {
        var result = await sender.SendAsync(new GetShoppingStateQuery(workspaceId), cancellationToken);
        return result.IsSuccess
            ? McpResponseFormatter.SerializeResourceJson(result.Value)
            : McpResponseFormatter.SerializeResourceJson(new { error = result.Error.ToFormattedAgentMessage() });
    }
}

[McpServerToolType]
public sealed class PantryMcpTools(ISender sender)
{
    [McpServerTool(Name = "upsert_pantry_items")]
    [Description("Crea, actualiza o archiva productos de la despensa en lote (stockLevel cualitativo HIGH/LOW/OUT/UNCLEAR, isEssential, expiresOn opcional yyyy-MM-dd, onShoppingList, shoppingListNote y notes). Admite añadir productos directamente a la despensa sin necesidad de registrar una compra.")]
    public async Task<CallToolResult> UpsertPantryItemsAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("UUID del espacio.")] Guid workspaceId,
        [Description("Lista de operaciones en lote (action='UPSERT'|'ARCHIVE', name/itemId, stockLevel, isEssential, expiresOn, onShoppingList, shoppingListNote, notes).")] IReadOnlyCollection<PantryItemOperationInput> operations,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new UpsertPantryItemsCommand(idempotencyKey, workspaceId, operations),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value => new McpToolResponsePayload(
            ConfirmationAndDiff: $"Despensa actualizada (+{value.CreatedCount} creados, {value.UpdatedCount} actualizados, {value.ArchivedCount} archivados):\n- " +
                                 string.Join("\n- ", value.Diffs),
            DomainBreakdown: $"Productos afectados: {value.AffectedItems.Count}. Puedes consultar el estado completo en pantry://workspaces/{workspaceId}/inventory.",
            WarningsAndSummary: value.Warnings.Count > 0
                ? "Avisos sugeridos (no bloqueantes) presentes."
                : "Sin avisos pendientes.",
            Warnings: value.Warnings,
            StructuredData: value));
    }

    [McpServerTool(Name = "manage_shopping_list")]
    [Description("Gestiona la lista de la compra del hogar en lote: añade productos con observaciones opcionales (action='ADD'), los quita de la lista (action='REMOVE') o vacía la lista completa (action='CLEAR_LIST'). Si el producto no existe en despensa, se crea automáticamente con stockLevel=UNCLEAR.")]
    public async Task<CallToolResult> ManageShoppingListAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("UUID del espacio.")] Guid workspaceId,
        [Description("Acción: ADD, REMOVE o CLEAR_LIST.")] string action,
        [Description("Productos a añadir o quitar (itemId o name, y note opcional con observaciones).")] IReadOnlyCollection<ShoppingListItemInput>? items = null,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new ManageShoppingListCommand(idempotencyKey, workspaceId, action, items),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value => new McpToolResponsePayload(
            ConfirmationAndDiff: $"Lista de la compra actualizada ({value.Action}):\n- " + string.Join("\n- ", value.Diffs),
            DomainBreakdown: $"Actualmente hay {value.CurrentShoppingList.Count} producto(s) en la lista de la compra.",
            WarningsAndSummary: $"Consulta la lista y compras en curso en pantry://workspaces/{workspaceId}/shopping.",
            StructuredData: value));
    }

    [McpServerTool(Name = "manage_shopping_trip")]
    [Description("Gestiona compras del hogar de principio a fin: abrir una compra en curso sin finalizarla (action='START'), ir marcando productos comprados (action='ADD_ITEMS', que en una sola operación los saca de la lista de la compra y los pone en stock HIGH en despensa), finalizarla (action='COMPLETE', publicando el gasto a Finance si FINANCE está activo) o cancelarla (action='CANCEL').")]
    public async Task<CallToolResult> ManageShoppingTripAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("UUID del espacio.")] Guid workspaceId,
        [Description("Acción: START, ADD_ITEMS, COMPLETE o CANCEL.")] string action,
        [Description("UUID de la compra (obligatorio para ADD_ITEMS, COMPLETE y CANCEL).")] Guid? tripId = null,
        [Description("Título de la compra (opcional en START, ej. 'Compra semanal Mercadona').")] string? title = null,
        [Description("Nombre de la tienda/supermercado (opcional en START).")] string? storeName = null,
        [Description("Productos comprados (householdItemId o name, lineAmount opcional, expiresOn opcional yyyy-MM-dd, notes). Se sacan de la lista y pasan a HIGH automáticamente.")] IReadOnlyCollection<ShoppingTripItemInput>? items = null,
        [Description("Importe total de la compra (necesario en COMPLETE si FINANCE está activo y recordInFinance != false).")] decimal? totalAmount = null,
        [Description("Cuenta pagadora ('SHARED_POOL' o UUID de miembro). Si el espacio solo tiene 1 miembro activo se autoselecciona; si hay varios y FINANCE está activo, el sistema pedirá confirmarlo.")] string? payerAccount = null,
        [Description("Si FINANCE está activo, pon false para cerrar la compra sin generar asiento contable (por defecto true).")] bool? recordInFinance = null,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new ManageShoppingTripCommand(
                idempotencyKey,
                workspaceId,
                action,
                tripId,
                title,
                storeName,
                items,
                totalAmount,
                payerAccount,
                recordInFinance),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value =>
        {
            var financeSummary = value.FinanceEventPublished
                ? $"Gasto publicado automáticamente en Finanzas ({value.Trip.TotalAmount:0.00}, pagador={value.Trip.PayerAccount})."
                : "Sin publicación contable en Finanzas en este paso.";

            return new McpToolResponsePayload(
                ConfirmationAndDiff: $"Compra '{value.Trip.Title}' ({value.Action} → estado {value.Trip.Status}):\n- " +
                                     string.Join("\n- ", value.Diffs),
                DomainBreakdown: $"TripId: {value.Trip.TripId} | Artículos registrados: {value.Trip.Items.Count} | {financeSummary}",
                WarningsAndSummary: $"Estado actualizado disponible en pantry://workspaces/{workspaceId}/shopping y pantry://workspaces/{workspaceId}/inventory.",
                Warnings: value.Warnings,
                StructuredData: value);
        });
    }
}
