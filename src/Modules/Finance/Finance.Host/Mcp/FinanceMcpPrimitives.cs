using System.ComponentModel;
using System.Globalization;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Mcp;
using Finance.Application.Features.ConfigureWorkspace;
using Finance.Application.Features.ManageRecurringExpenses;
using Finance.Application.Features.ReadFinance;
using Finance.Application.Features.RecordExpense;
using Finance.Application.Features.RecordSettlement;
using Finance.Application.Features.VoidOrCorrectEntry;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Finance.Host.Mcp;

[McpServerResourceType]
public sealed class FinanceMcpResources(ISender sender)
{
    [McpServerResource(
        UriTemplate = "finance://workspaces/{workspaceId}/summary",
        Name = "finance_workspace_summary",
        Title = "Resumen financiero, cuenta común y plan mínimo de pagos",
        MimeType = "application/json")]
    [Description("Devuelve moneda base, regla por defecto, saldo y aportaciones de cuenta común (SHARED_POOL), balances netos por miembro, plan mínimo de transferencias y alertas.")]
    public async Task<string> GetSummaryAsync(
        [Description("UUID del espacio de convivencia.")] Guid workspaceId,
        CancellationToken cancellationToken)
    {
        var result = await sender.SendAsync(new GetFinanceSummaryQuery(workspaceId), cancellationToken);
        return result.IsSuccess
            ? McpResponseFormatter.SerializeResourceJson(result.Value)
            : McpResponseFormatter.SerializeResourceJson(new { error = result.Error.ToFormattedAgentMessage() });
    }

    [McpServerResource(
        UriTemplate = "finance://workspaces/{workspaceId}/ledger",
        Name = "finance_workspace_ledger",
        Title = "Libro mayor reciente y reglas recurrentes",
        MimeType = "application/json")]
    [Description("Devuelve los movimientos recientes del libro mayor inmutable (gastos, anulaciones VOIDED, liquidaciones y aportaciones) y las reglas recurrentes activas o pausadas.")]
    public async Task<string> GetLedgerAsync(
        [Description("UUID del espacio de convivencia.")] Guid workspaceId,
        CancellationToken cancellationToken)
    {
        var result = await sender.SendAsync(new GetFinanceLedgerQuery(workspaceId), cancellationToken);
        return result.IsSuccess
            ? McpResponseFormatter.SerializeResourceJson(result.Value)
            : McpResponseFormatter.SerializeResourceJson(new { error = result.Error.ToFormattedAgentMessage() });
    }
}

[McpServerToolType]
public sealed class FinanceMcpTools(ISender sender)
{
    [McpServerTool(Name = "configure_finance_workspace")]
    [Description("Configura la moneda base ISO-4217 y la regla de reparto por defecto (EQUAL o WEIGHTS con pesos por miembro) de un espacio.")]
    public async Task<CallToolResult> ConfigureWorkspaceAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("UUID del espacio.")] Guid workspaceId,
        [Description("Código de moneda ISO-4217 de 3 letras (ej. EUR, USD).")] string currency,
        [Description("Regla de reparto por defecto: EQUAL o WEIGHTS.")] string defaultSplitRule,
        [Description("Pesos por miembro cuando defaultSplitRule es WEIGHTS.")] IReadOnlyCollection<MemberWeightItem>? defaultWeights = null,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new ConfigureFinanceWorkspaceCommand(idempotencyKey, workspaceId, currency, defaultSplitRule, defaultWeights),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value => new McpToolResponsePayload(
            ConfirmationAndDiff: $"Configuración financiera actualizada en '{value.WorkspaceName}': Moneda {value.PreviousCurrency} -> {value.Currency}, Regla {value.PreviousSplitRule} -> {value.DefaultSplitRule}.",
            DomainBreakdown: value.Sample100Breakdown.Count > 0
                ? "Ejemplo de reparto para 100.00 " + value.Currency + ":" + Environment.NewLine +
                  string.Join(Environment.NewLine, value.Sample100Breakdown.Select(s =>
                      string.Create(CultureInfo.InvariantCulture, $"- {s.Alias}: {s.AmountFor100:0.00} {value.Currency}")))
                : "Sin participantes activos para simular ejemplo.",
            WarningsAndSummary: $"Espacio listo en {value.Currency} con reparto por defecto {value.DefaultSplitRule}.",
            Warnings: value.Warnings,
            StructuredData: value));
    }

    [McpServerTool(Name = "record_expense")]
    [Description("Registra un gasto (simple, multipagador, pagado desde SHARED_POOL o ticket mixto por líneas) con aritmética exacta y redondeo determinista. Regla de cuenta común: si el gasto lo cubre el bote común (SHARED_POOL) sin generar deudas personales, usa splitMode='SHARED_POOL' en la línea (sin participants); usa EQUAL/WEIGHTS/EXACT con pagador SHARED_POOL únicamente cuando los miembros deban reembolsar el importe al bote.")]
    public async Task<CallToolResult> RecordExpenseAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("UUID del espacio.")] Guid workspaceId,
        [Description("Título descriptivo del gasto (ej. 'Compra súper', 'Cena viernes').")] string title,
        [Description("Lista de 1..N pagadores ({account: memberId o 'SHARED_POOL', amount}).")] IReadOnlyCollection<ExpensePayerInput> payers,
        [Description("Lista de 1..N líneas ({description, amount, splitMode: DEFAULT|EQUAL|WEIGHTS|EXACT|SHARED_POOL, participants}). Usa splitMode='SHARED_POOL' para gastos cubiertos por la cuenta común sin deuda personal; usa EQUAL/WEIGHTS/EXACT cuando los miembros deban repartirse o reembolsar la línea.")] IReadOnlyCollection<ExpenseLineInput> lines,
        [Description("Categoría opcional (ej. 'Alimentación', 'Hogar').")] string? category = null,
        [Description("Fecha/hora UTC del gasto (por defecto ahora).")] DateTimeOffset? occurredAtUtc = null,
        [Description("Referencia externa opcional (ej. 'shopping:<id>').")] string? sourceRef = null,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new RecordExpenseCommand(idempotencyKey, workspaceId, title, payers, lines, category, occurredAtUtc, sourceRef),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value => new McpToolResponsePayload(
            ConfirmationAndDiff: string.Create(
                CultureInfo.InvariantCulture,
                $"+ Gasto registrado: '{value.Title}' por {value.TotalAmount:0.00} {value.Currency} (expenseId={value.ExpenseId})."),
            DomainBreakdown: string.Join(
                Environment.NewLine,
                [
                    "Pagadores: " + string.Join(", ", value.Payers.Select(p =>
                        string.Create(CultureInfo.InvariantCulture, $"{p.Label}={p.Amount:0.00} {value.Currency}"))),
                    .. value.Lines.Select(l =>
                        string.Create(CultureInfo.InvariantCulture, $"- Línea '{l.Description}' ({l.Amount:0.00} {value.Currency}, {l.SplitMode}): ") +
                        (l.Allocations.Count == 0
                            ? "Cargo al fondo común (sin deuda personal)"
                            : string.Join(", ", l.Allocations.Select(a =>
                                string.Create(CultureInfo.InvariantCulture, $"{a.Alias}={a.Amount:0.00}"))))),
                ]),
            WarningsAndSummary: string.Create(
                CultureInfo.InvariantCulture,
                $"Saldo Cuenta Común: {value.SharedPoolBalance:0.00} {value.Currency} | Balances netos: ") +
                string.Join(", ", value.UpdatedBalances.Select(b =>
                    string.Create(CultureInfo.InvariantCulture, $"{b.Alias}={b.NetBalance:+0.00;-0.00;0.00}"))),
            Warnings: value.Warnings,
            StructuredData: value));
    }

    [McpServerTool(Name = "void_or_correct_entry")]
    [Description("Anula de forma auditada (VOIDED, append-only) un gasto o liquidación con motivo obligatorio y opcionalmente registra el reemplazo corregido en la misma transacción.")]
    public async Task<CallToolResult> VoidOrCorrectEntryAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("UUID del espacio.")] Guid workspaceId,
        [Description("UUID del gasto o liquidación a anular.")] Guid entryId,
        [Description("Motivo obligatorio de la anulación o corrección.")] string reason,
        [Description("Opcional: nuevo gasto corregido que reemplaza atómicamente al anulado.")] ReplacementExpensePayload? replacementExpense = null,
        [Description("Opcional: nueva liquidación corregida que reemplaza atómicamente a la anulada.")] ReplacementSettlementPayload? replacementSettlement = null,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new VoidOrCorrectEntryCommand(idempotencyKey, workspaceId, entryId, reason, replacementExpense, replacementSettlement),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value => new McpToolResponsePayload(
            ConfirmationAndDiff: value.ReplacementEntryId.HasValue
                ? $"~ Movimiento {value.EntryType} {value.VoidedEntryId} anulado (VOIDED) y reemplazado atómicamente por {value.ReplacementEntryId}."
                : $"- Movimiento {value.EntryType} {value.VoidedEntryId} anulado (VOIDED).",
            DomainBreakdown: $"- Motivo auditado: {value.Reason}\n- Reemplazo: {(value.ReplacementEntryId?.ToString() ?? "Ninguno")}",
            WarningsAndSummary: string.Create(
                CultureInfo.InvariantCulture,
                $"Saldo Cuenta Común: {value.SharedPoolBalance:0.00} | Balances recalculados: ") +
                string.Join(", ", value.UpdatedBalances.Select(b =>
                    string.Create(CultureInfo.InvariantCulture, $"{b.Alias}={b.NetBalance:+0.00;-0.00;0.00}"))),
            StructuredData: value));
    }

    [McpServerTool(Name = "record_settlement")]
    [Description("Registra en lote liquidaciones entre miembros (Member->Member, incluyendo ARCHIVED con saldo), aportaciones a cuenta común (Member->SHARED_POOL) o reembolsos (SHARED_POOL->Member).")]
    public async Task<CallToolResult> RecordSettlementAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("UUID del espacio.")] Guid workspaceId,
        [Description("Lista de transferencias/liquidaciones a registrar.")] IReadOnlyCollection<SettlementItemInput> settlements,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new RecordSettlementCommand(idempotencyKey, workspaceId, settlements),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value => new McpToolResponsePayload(
            ConfirmationAndDiff: $"+ Registrada(s) {value.RecordedSettlements.Count} liquidación/transferencia(s).",
            DomainBreakdown: string.Join(
                Environment.NewLine,
                value.RecordedSettlements.Select(s => string.Create(
                    CultureInfo.InvariantCulture,
                    $"- [{s.Kind}] {s.FromLabel} -> {s.ToLabel}: {s.Amount:0.00} {value.Currency} (settlementId={s.SettlementId})"))),
            WarningsAndSummary: string.Create(
                CultureInfo.InvariantCulture,
                $"Saldo Cuenta Común: {value.SharedPoolBalance:0.00} {value.Currency} | ") +
                (value.UpdatedPaymentPlan.Count == 0
                    ? "Todas las cuentas personales están saldadas a 0."
                    : "Plan mínimo sugerido: " + string.Join("; ", value.UpdatedPaymentPlan.Select(t =>
                        string.Create(CultureInfo.InvariantCulture, $"{t.FromLabel} -> {t.ToLabel}: {t.Amount:0.00} {value.Currency}")))),
            Warnings: value.Warnings,
            StructuredData: value));
    }

    [McpServerTool(Name = "manage_recurring_expenses")]
    [Description("Gestiona reglas de gastos recurrentes: CREATE, UPDATE, PAUSE, RESUME, DELETE_RULE y RUN_DUE (materialización idempotente de vencimientos).")]
    public async Task<CallToolResult> ManageRecurringExpensesAsync(
        [Description("UUID v4 único para garantizar idempotencia.")] Guid idempotencyKey,
        [Description("UUID del espacio.")] Guid workspaceId,
        [Description("Acción: CREATE, UPDATE, PAUSE, RESUME, DELETE_RULE o RUN_DUE.")] string action,
        [Description("UUID de la regla (para UPDATE/PAUSE/RESUME/DELETE_RULE).")] Guid? ruleId = null,
        [Description("Título del gasto recurrente.")] string? title = null,
        [Description("Categoría opcional.")] string? category = null,
        [Description("Periodicidad: WEEKLY, MONTHLY o YEARLY.")] string? frequency = null,
        [Description("Intervalo numérico (por defecto 1).")] int? interval = null,
        [Description("Próxima fecha de ejecución (YYYY-MM-DD).")] DateOnly? nextRunDate = null,
        [Description("Pagadores plantilla del gasto recurrente.")] IReadOnlyCollection<ExpensePayerInput>? payers = null,
        [Description("Líneas plantilla del gasto recurrente. Usa splitMode='SHARED_POOL' para gastos cubiertos por la cuenta común sin deuda personal.")] IReadOnlyCollection<ExpenseLineInput>? lines = null,
        [Description("Fecha de corte opcional para RUN_DUE (por defecto hoy UTC).")] DateOnly? asOfDate = null,
        CancellationToken cancellationToken = default)
    {
        var result = await sender.SendAsync(
            new ManageRecurringExpensesCommand(
                idempotencyKey,
                workspaceId,
                action,
                ruleId,
                title,
                category,
                frequency,
                interval,
                nextRunDate,
                payers,
                lines,
                asOfDate),
            cancellationToken);

        return McpResponseFormatter.FromResult(result, value => new McpToolResponsePayload(
            ConfirmationAndDiff: value.AffectedRule is not null
                ? $"Regla recurrente '{value.AffectedRule.Title}' -> acción {value.Action} aplicada (status={value.AffectedRule.Status})."
                : $"Ejecución {value.Action} completada: {value.GeneratedExpenses.Count} gasto(s) generado(s).",
            DomainBreakdown: value.AffectedRule is not null
                ? $"- ruleId={value.AffectedRule.RuleId}\n- Periodicidad: cada {value.AffectedRule.Interval} {value.AffectedRule.Frequency}\n- Próxima ejecución: {value.AffectedRule.NextRunDate:yyyy-MM-dd}"
                : value.GeneratedExpenses.Count == 0
                    ? "- No había reglas recurrentes vencidas pendientes de generar."
                    : string.Join(Environment.NewLine, value.GeneratedExpenses.Select(g => string.Create(
                        CultureInfo.InvariantCulture,
                        $"- Generado '{g.Title}' ({g.OccurrenceDate:yyyy-MM-dd}): {g.TotalAmount:0.00} (expenseId={g.ExpenseId})"))),
            WarningsAndSummary: $"Consulta finance://workspaces/{value.WorkspaceId}/ledger para ver el libro mayor y reglas recurrentes.",
            Warnings: value.Warnings,
            StructuredData: value));
    }
}
