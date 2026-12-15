using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Finance.Application.Abstractions;
using Finance.Application.Common;
using Finance.Application.Features.RecordExpense;
using Finance.Domain;
using FluentValidation;

namespace Finance.Application.Features.ManageRecurringExpenses;

public static class RecurringActions
{
    public const string Create = "CREATE";
    public const string Update = "UPDATE";
    public const string Pause = "PAUSE";
    public const string Resume = "RESUME";
    public const string DeleteRule = "DELETE_RULE";
    public const string RunDue = "RUN_DUE";
}

public sealed record RecurringTemplatePayload(
    IReadOnlyCollection<ExpensePayerInput> Payers,
    IReadOnlyCollection<ExpenseLineInput> Lines);

public sealed record ManageRecurringExpensesCommand(
    Guid IdempotencyKey,
    Guid WorkspaceId,
    string Action,
    Guid? RuleId = null,
    string? Title = null,
    string? Category = null,
    string? Frequency = null,
    int? Interval = null,
    DateOnly? NextRunDate = null,
    IReadOnlyCollection<ExpensePayerInput>? Payers = null,
    IReadOnlyCollection<ExpenseLineInput>? Lines = null,
    DateOnly? AsOfDate = null)
    : ICommand<Result<ManageRecurringExpensesResponse>>, IIdempotentCommand
{
    Guid? IIdempotentCommand.WorkspaceId => WorkspaceId;
}

public sealed record GeneratedRecurringExpenseDto(
    Guid RuleId,
    Guid ExpenseId,
    string Title,
    DateOnly OccurrenceDate,
    decimal TotalAmount);

public sealed record RecurringRuleDto(
    Guid RuleId,
    string Title,
    string? Category,
    string Frequency,
    int Interval,
    DateOnly NextRunDate,
    DateOnly? LastRunDate,
    string Status,
    string? PauseReason);

public sealed record ManageRecurringExpensesResponse(
    string Action,
    Guid WorkspaceId,
    RecurringRuleDto? AffectedRule,
    IReadOnlyCollection<GeneratedRecurringExpenseDto> GeneratedExpenses,
    IReadOnlyCollection<string> Warnings);

public sealed class ManageRecurringExpensesValidator : AbstractValidator<ManageRecurringExpensesCommand>
{
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        RecurringActions.Create,
        RecurringActions.Update,
        RecurringActions.Pause,
        RecurringActions.Resume,
        RecurringActions.DeleteRule,
        RecurringActions.RunDue,
    };

    public ManageRecurringExpensesValidator()
    {
        RuleFor(x => x.WorkspaceId).NotEmpty();
        RuleFor(x => x.Action)
            .NotEmpty()
            .Must(a => Allowed.Contains(a.Trim()))
            .WithMessage("Acción no válida. Usa CREATE, UPDATE, PAUSE, RESUME, DELETE_RULE o RUN_DUE.");
    }
}

public sealed class ManageRecurringExpensesHandler(
    IFinanceRepository repository,
    ICurrentUser currentUser,
    IClock clock,
    IOutboxWriter outboxWriter)
    : IRequestHandler<ManageRecurringExpensesCommand, Result<ManageRecurringExpensesResponse>>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<Result<ManageRecurringExpensesResponse>> HandleAsync(
        ManageRecurringExpensesCommand request,
        CancellationToken cancellationToken = default)
    {
        var accessResult = await FinanceAccessGuard.ValidateAccessAsync(
            repository,
            currentUser,
            request.WorkspaceId,
            cancellationToken);

        if (accessResult.IsFailure)
        {
            return accessResult.Error;
        }

        var access = accessResult.Value;
        var now = clock.UtcNow;
        var action = request.Action.Trim().ToUpperInvariant();
        var warnings = new List<string>();

        switch (action)
        {
            case RecurringActions.Create:
            {
                if (string.IsNullOrWhiteSpace(request.Title) ||
                    string.IsNullOrWhiteSpace(request.Frequency) ||
                    request.Payers is not { Count: > 0 } ||
                    request.Lines is not { Count: > 0 })
                {
                    return DomainError.Validation(
                        "CREATE requiere title, frequency (WEEKLY|MONTHLY|YEARLY), payers[] y lines[].",
                        suggestedNextStep: "Proporciona la plantilla completa del gasto recurrente.");
                }

                if (!TryParseFrequency(request.Frequency, out var frequency))
                {
                    return DomainError.Validation(
                        $"Frecuencia '{request.Frequency}' no válida.",
                        suggestedNextStep: "Usa WEEKLY, MONTHLY o YEARLY.");
                }

                var createInterval = request.Interval ?? 1;
                if (createInterval is < 1 or > 3650)
                {
                    return DomainError.Validation(
                        "El intervalo de recurrencia debe estar entre 1 y 3650.",
                        suggestedNextStep: "Usa un entero positivo razonable (ej. 1 para cada mes o 2 para cada dos semanas).");
                }

                // Dry-run validation against current workspace members and split rules
                var dryRun = ExpenseCreationEngine.BuildValidatedExpense(
                    access.Config,
                    access.Members,
                    access.Actor.Id,
                    request.Title,
                    request.Category,
                    now,
                    request.Payers,
                    request.Lines,
                    sourceRef: null,
                    replacesEntryId: null,
                    now);

                if (dryRun.IsFailure)
                {
                    return dryRun.Error;
                }

                var referencedMembers = ExtractReferencedMembers(request.Payers, request.Lines);
                var templateJson = JsonSerializer.Serialize(new RecurringTemplatePayload(request.Payers, request.Lines), JsonOptions);
                var nextRun = request.NextRunDate ?? DateOnly.FromDateTime(now.UtcDateTime);

                var rule = new RecurringExpenseRule(
                    access.Config.Id,
                    request.Title,
                    request.Category,
                    frequency,
                    createInterval,
                    nextRun,
                    templateJson,
                    string.Join(',', referencedMembers),
                    access.Actor.Id,
                    now);

                repository.AddRecurringRule(rule);

                return new ManageRecurringExpensesResponse(
                    action,
                    access.Config.Id,
                    ToDto(rule),
                    [],
                    warnings);
            }

            case RecurringActions.Update:
            {
                if (!request.RuleId.HasValue)
                {
                    return DomainError.Validation("UPDATE requiere ruleId.");
                }

                var rule = await repository.GetRecurringRuleByIdAsync(request.WorkspaceId, request.RuleId.Value, cancellationToken);
                if (rule is null || rule.Status == RecurringRuleStatus.Deleted)
                {
                    return DomainError.NotFound(
                        "RECURRING_RULE_NOT_FOUND",
                        $"No se encontró la regla recurrente '{request.RuleId}'.",
                        suggestedNextStep: $"Consulta finance://workspaces/{request.WorkspaceId}/ledger para ver las reglas activas.");
                }

                var existingTemplate = JsonSerializer.Deserialize<RecurringTemplatePayload>(rule.TemplatePayloadJson, JsonOptions)!;
                var newTitle = string.IsNullOrWhiteSpace(request.Title) ? rule.Title : request.Title;
                var newCategory = request.Category ?? rule.Category;
                var newFrequency = rule.Frequency;
                if (!string.IsNullOrWhiteSpace(request.Frequency))
                {
                    if (!TryParseFrequency(request.Frequency, out newFrequency))
                    {
                        return DomainError.Validation(
                            $"Frecuencia '{request.Frequency}' no válida.",
                            suggestedNextStep: "Usa WEEKLY, MONTHLY o YEARLY.");
                    }
                }

                var newInterval = request.Interval ?? rule.Interval;
                if (newInterval is < 1 or > 3650)
                {
                    return DomainError.Validation(
                        "El intervalo de recurrencia debe estar entre 1 y 3650.",
                        suggestedNextStep: "Usa un entero positivo razonable (ej. 1 o 2).");
                }

                var newNextRun = request.NextRunDate ?? rule.NextRunDate;
                var newPayers = request.Payers ?? existingTemplate.Payers;
                var newLines = request.Lines ?? existingTemplate.Lines;

                var dryRun = ExpenseCreationEngine.BuildValidatedExpense(
                    access.Config,
                    access.Members,
                    access.Actor.Id,
                    newTitle,
                    newCategory,
                    now,
                    newPayers,
                    newLines,
                    sourceRef: null,
                    replacesEntryId: null,
                    now);

                if (dryRun.IsFailure)
                {
                    return dryRun.Error;
                }

                var referencedMembers = ExtractReferencedMembers(newPayers, newLines);
                var templateJson = JsonSerializer.Serialize(new RecurringTemplatePayload(newPayers, newLines), JsonOptions);

                rule.UpdateTemplate(
                    newTitle,
                    newCategory,
                    newFrequency,
                    newInterval,
                    newNextRun,
                    templateJson,
                    string.Join(',', referencedMembers),
                    now);

                return new ManageRecurringExpensesResponse(action, access.Config.Id, ToDto(rule), [], warnings);
            }

            case RecurringActions.Pause:
            case RecurringActions.Resume:
            case RecurringActions.DeleteRule:
            {
                if (!request.RuleId.HasValue)
                {
                    return DomainError.Validation($"{action} requiere ruleId.");
                }

                var rule = await repository.GetRecurringRuleByIdAsync(request.WorkspaceId, request.RuleId.Value, cancellationToken);
                if (rule is null || rule.Status == RecurringRuleStatus.Deleted)
                {
                    return DomainError.NotFound(
                        "RECURRING_RULE_NOT_FOUND",
                        $"No se encontró la regla recurrente '{request.RuleId}'.",
                        suggestedNextStep: $"Consulta finance://workspaces/{request.WorkspaceId}/ledger para ver las reglas disponibles.");
                }

                if (action == RecurringActions.Pause)
                {
                    rule.Pause("Pausada manualmente por un miembro.", autoPausedByArchive: false, now);
                }
                else if (action == RecurringActions.Resume)
                {
                    // Ensure no referenced member is still ARCHIVED before resuming
                    var archivedRefs = access.Members
                        .Where(m => m.IsArchived && rule.ReferencesMember(m.Id))
                        .Select(m => m.Alias)
                        .ToList();

                    if (archivedRefs.Count > 0)
                    {
                        return DomainError.Conflict(
                            "ARCHIVED_MEMBER_NOT_ALLOWED",
                            $"No se puede reanudar '{rule.Title}' porque sigue referenciando miembros archivados: {string.Join(", ", archivedRefs)}.",
                            suggestedNextStep: "Actualiza primero los pagadores/participantes de la regla con UPDATE antes de ejecutar RESUME.");
                    }

                    rule.Resume(now);
                }
                else
                {
                    rule.MarkDeleted(now);
                }

                return new ManageRecurringExpensesResponse(action, access.Config.Id, ToDto(rule), [], warnings);
            }

            case RecurringActions.RunDue:
            {
                var asOf = request.AsOfDate ?? DateOnly.FromDateTime(now.UtcDateTime);
                var dueRules = await repository.GetDueRecurringRulesAsync(asOf, request.WorkspaceId, cancellationToken);
                var generated = new List<GeneratedRecurringExpenseDto>();

                foreach (var rule in dueRules)
                {
                    var template = JsonSerializer.Deserialize<RecurringTemplatePayload>(rule.TemplatePayloadJson, JsonOptions);
                    if (template is null)
                    {
                        continue;
                    }

                    var occurrenceDate = rule.NextRunDate;
                    var sourceRef = string.Create(
                        CultureInfo.InvariantCulture,
                        $"recurring:{rule.Id:D}:{occurrenceDate:yyyy-MM-dd}");

                    if (await repository.ExistsExpenseBySourceRefAsync(request.WorkspaceId, sourceRef, cancellationToken))
                    {
                        rule.AdvanceAfterOccurrence(occurrenceDate, now);
                        continue;
                    }

                    var occurrenceTimestamp = new DateTimeOffset(occurrenceDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                    var built = ExpenseCreationEngine.BuildValidatedExpense(
                        access.Config,
                        access.Members,
                        rule.CreatedByMemberId,
                        rule.Title,
                        rule.Category,
                        occurrenceTimestamp,
                        template.Payers,
                        template.Lines,
                        sourceRef,
                        replacesEntryId: null,
                        now);

                    if (built.IsFailure)
                    {
                        rule.Pause($"Auto-pausada al ejecutar vencimiento: {built.Error.Message}", autoPausedByArchive: false, now);
                        warnings.Add($"Regla '{rule.Title}' pausada por error de validación: {built.Error.Message}");
                        continue;
                    }

                    var expense = built.Value;
                    repository.AddExpense(expense);
                    rule.AdvanceAfterOccurrence(occurrenceDate, now);

                    outboxWriter.Enqueue(new ExpenseRecordedIntegrationEvent(
                        Guid.NewGuid(),
                        now,
                        expense.WorkspaceId,
                        expense.Id,
                        expense.Title,
                        MoneyMath.FromCents(expense.TotalCents),
                        expense.Currency,
                        expense.SourceRef,
                        Activity.Current?.Id));

                    generated.Add(new GeneratedRecurringExpenseDto(
                        rule.Id,
                        expense.Id,
                        expense.Title,
                        occurrenceDate,
                        MoneyMath.FromCents(expense.TotalCents)));
                }

                return new ManageRecurringExpensesResponse(action, access.Config.Id, null, generated, warnings);
            }

            default:
                return DomainError.Validation($"Acción '{action}' no soportada.");
        }
    }

    private static HashSet<Guid> ExtractReferencedMembers(
        IReadOnlyCollection<ExpensePayerInput> payers,
        IReadOnlyCollection<ExpenseLineInput> lines)
    {
        var ids = new HashSet<Guid>();
        foreach (var p in payers)
        {
            if (FinanceAccounts.TryParseMemberId(p.Account, out var id))
            {
                ids.Add(id);
            }
        }

        foreach (var l in lines)
        {
            foreach (var part in l.Participants ?? [])
            {
                ids.Add(part.MemberId);
            }
        }

        return ids;
    }

    private static bool TryParseFrequency(string value, out RecurrenceFrequency frequency)
    {
        var trimmed = value.Trim();
        if (int.TryParse(trimmed, out _))
        {
            frequency = default;
            return false;
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out frequency) && Enum.IsDefined(frequency);
    }

    private static RecurringRuleDto ToDto(RecurringExpenseRule rule) =>
        new(
            rule.Id,
            rule.Title,
            rule.Category,
            rule.Frequency.ToString().ToUpperInvariant(),
            rule.Interval,
            rule.NextRunDate,
            rule.LastRunDate,
            rule.Status.ToString().ToUpperInvariant(),
            rule.PauseReason);
}
