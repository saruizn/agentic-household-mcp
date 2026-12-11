using System.Diagnostics;
using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Finance.Application.Abstractions;
using Finance.Application.Common;
using Finance.Domain;
using FluentValidation;

namespace Finance.Application.Features.RecordExpense;

public sealed record ExpensePayerInput(string Account, decimal Amount);

public sealed record ExpenseLineParticipantInput(Guid MemberId, decimal? WeightOrAmount = null);

public sealed record ExpenseLineInput(
    string Description,
    decimal Amount,
    string SplitMode = "DEFAULT",
    IReadOnlyCollection<ExpenseLineParticipantInput>? Participants = null);

public sealed record RecordExpenseCommand(
    Guid IdempotencyKey,
    Guid WorkspaceId,
    string Title,
    IReadOnlyCollection<ExpensePayerInput> Payers,
    IReadOnlyCollection<ExpenseLineInput> Lines,
    string? Category = null,
    DateTimeOffset? OccurredAtUtc = null,
    string? SourceRef = null)
    : ICommand<Result<RecordExpenseResponse>>, IIdempotentCommand
{
    Guid? IIdempotentCommand.WorkspaceId => WorkspaceId;
}

public sealed record ExpensePayerDto(string Account, string Label, decimal Amount);

public sealed record ExpenseAllocationDto(Guid MemberId, string Alias, decimal Amount);

public sealed record ExpenseLineDto(
    string Description,
    decimal Amount,
    string SplitMode,
    IReadOnlyCollection<ExpenseAllocationDto> Allocations);

public sealed record BalanceBriefDto(Guid MemberId, string Alias, decimal NetBalance);

public sealed record RecordExpenseResponse(
    Guid ExpenseId,
    Guid WorkspaceId,
    string Title,
    string Currency,
    decimal TotalAmount,
    DateTimeOffset OccurredAtUtc,
    IReadOnlyCollection<ExpensePayerDto> Payers,
    IReadOnlyCollection<ExpenseLineDto> Lines,
    decimal SharedPoolBalance,
    IReadOnlyCollection<BalanceBriefDto> UpdatedBalances,
    IReadOnlyCollection<string> Warnings);

public sealed class RecordExpenseValidator : AbstractValidator<RecordExpenseCommand>
{
    public RecordExpenseValidator()
    {
        RuleFor(x => x.WorkspaceId).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(160);
        RuleFor(x => x.Payers).NotEmpty().WithMessage("Debe indicarse al menos un pagador.");
        RuleForEach(x => x.Payers).ChildRules(p =>
        {
            p.RuleFor(i => i.Account).NotEmpty();
            p.RuleFor(i => i.Amount)
                .GreaterThan(0m)
                .Must(MoneyMath.HasValidScale)
                .WithMessage("El importe del pagador debe ser positivo con máximo 2 decimales.");
        });
        RuleFor(x => x.Lines).NotEmpty().WithMessage("Debe indicarse al menos una línea de gasto.");
        RuleForEach(x => x.Lines).ChildRules(l =>
        {
            l.RuleFor(i => i.Description).NotEmpty().MaximumLength(200);
            l.RuleFor(i => i.Amount)
                .GreaterThan(0m)
                .Must(MoneyMath.HasValidScale)
                .WithMessage("El importe de la línea debe ser positivo con máximo 2 decimales.");
        });
    }
}

internal static class ExpenseCreationEngine
{
    public static Result<Expense> BuildValidatedExpense(
        FinanceWorkspaceConfig config,
        IReadOnlyList<WorkspaceMemberProjection> members,
        Guid recordedByMemberId,
        string title,
        string? category,
        DateTimeOffset occurredAtUtc,
        IReadOnlyCollection<ExpensePayerInput> payerInputs,
        IReadOnlyCollection<ExpenseLineInput> lineInputs,
        string? sourceRef,
        Guid? replacesEntryId,
        DateTimeOffset now)
    {
        var membersById = members.ToDictionary(m => m.Id);
        var activeMemberIds = members.Where(m => !m.IsArchived).Select(m => m.Id).ToArray();

        var validatedPayers = new List<(string Account, long AmountCents)>(payerInputs.Count);
        foreach (var p in payerInputs)
        {
            if (p.Amount <= 0m || !MoneyMath.HasValidScale(p.Amount))
            {
                return DomainError.Validation($"Importe de pagador inválido ({p.Amount}).");
            }

            if (FinanceAccounts.IsSharedPool(p.Account))
            {
                validatedPayers.Add((FinanceAccounts.SharedPool, MoneyMath.ToCents(p.Amount)));
                continue;
            }

            if (!FinanceAccounts.TryParseMemberId(p.Account, out var payerMemberId) ||
                !membersById.TryGetValue(payerMemberId, out var payerMember))
            {
                return DomainError.NotFound(
                    "MEMBER_NOT_FOUND",
                    $"El pagador '{p.Account}' no corresponde a un miembro del espacio ni a SHARED_POOL.",
                    suggestedNextStep: $"Consulta core://workspaces/{config.Id} para ver los memberId válidos o usa 'SHARED_POOL'.");
            }

            if (payerMember.IsArchived)
            {
                return DomainError.Conflict(
                    "ARCHIVED_MEMBER_NOT_ALLOWED",
                    $"El miembro archivado '{payerMember.Alias}' no puede figurar como pagador de un nuevo gasto.",
                    suggestedNextStep: "Usa únicamente miembros activos (LINKED o MANAGED) o SHARED_POOL.");
            }

            validatedPayers.Add((FinanceAccounts.ForMember(payerMemberId), MoneyMath.ToCents(p.Amount)));
        }

        var allPaidBySharedPool = validatedPayers.All(p => FinanceAccounts.IsSharedPool(p.Account));
        var validatedLines = new List<(string Description, long AmountCents, LineSplitMode SplitMode, IReadOnlyList<SplitShare> Allocations)>(lineInputs.Count);

        foreach (var l in lineInputs)
        {
            if (l.Amount <= 0m || !MoneyMath.HasValidScale(l.Amount))
            {
                return DomainError.Validation($"Importe de línea inválido ({l.Amount}).");
            }

            var splitModeText = string.IsNullOrWhiteSpace(l.SplitMode) ? "DEFAULT" : l.SplitMode.Trim();
            if (!TryParseSplitMode(splitModeText, out var splitMode))
            {
                return DomainError.Validation(
                    $"Modo de reparto '{l.SplitMode}' no válido.",
                    suggestedNextStep: "Usa DEFAULT, EQUAL, WEIGHTS, EXACT o SHARED_POOL.");
            }

            // If paid 100% by SHARED_POOL and line uses DEFAULT without explicit participants, treat as common pool-funded line
            if (allPaidBySharedPool && splitMode == LineSplitMode.Default && (l.Participants is null || l.Participants.Count == 0))
            {
                splitMode = LineSplitMode.SharedPool;
            }

            var splitInputs = new List<SplitInput>();
            foreach (var participant in l.Participants ?? [])
            {
                if (!membersById.TryGetValue(participant.MemberId, out var member))
                {
                    return DomainError.NotFound(
                        "MEMBER_NOT_FOUND",
                        $"El participante '{participant.MemberId}' en la línea '{l.Description}' no existe en el espacio.",
                        suggestedNextStep: $"Consulta core://workspaces/{config.Id} para obtener los memberId válidos.");
                }

                if (member.IsArchived)
                {
                    return DomainError.Conflict(
                        "ARCHIVED_MEMBER_NOT_ALLOWED",
                        $"El miembro archivado '{member.Alias}' no puede participar en nuevos gastos.",
                        suggestedNextStep: "Elimina al miembro archivado de la línea y vuelve a intentarlo.");
                }

                splitInputs.Add(new SplitInput(participant.MemberId, participant.WeightOrAmount));
            }

            var lineCents = MoneyMath.ToCents(l.Amount);
            var splitResult = SplitCalculator.Calculate(
                lineCents,
                splitMode,
                splitInputs,
                config.DefaultSplitRule,
                config.GetWeightsMap(),
                activeMemberIds);

            if (splitResult.IsFailure)
            {
                return splitResult.Error;
            }

            validatedLines.Add((l.Description, lineCents, splitMode, splitResult.Value));
        }

        return Expense.Create(
            config.Id,
            title,
            category,
            config.Currency,
            occurredAtUtc,
            recordedByMemberId,
            validatedPayers,
            validatedLines,
            sourceRef,
            replacesEntryId,
            now);
    }

    private static bool TryParseSplitMode(string value, out LineSplitMode mode)
    {
        if (string.Equals(value, "SHARED_POOL", StringComparison.OrdinalIgnoreCase))
        {
            mode = LineSplitMode.SharedPool;
            return true;
        }

        return Enum.TryParse(value, ignoreCase: true, out mode);
    }
}

public sealed class RecordExpenseHandler(
    IFinanceRepository repository,
    ICurrentUser currentUser,
    IClock clock,
    IOutboxWriter outboxWriter)
    : IRequestHandler<RecordExpenseCommand, Result<RecordExpenseResponse>>
{
    public async Task<Result<RecordExpenseResponse>> HandleAsync(
        RecordExpenseCommand request,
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
        var expenseResult = ExpenseCreationEngine.BuildValidatedExpense(
            access.Config,
            access.Members,
            access.Actor.Id,
            request.Title,
            request.Category,
            request.OccurredAtUtc ?? now,
            request.Payers,
            request.Lines,
            request.SourceRef,
            replacesEntryId: null,
            now);

        if (expenseResult.IsFailure)
        {
            return expenseResult.Error;
        }

        var expense = expenseResult.Value;
        repository.AddExpense(expense);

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

        var existingExpenses = await repository.GetExpensesAsync(request.WorkspaceId, cancellationToken);
        var existingSettlements = await repository.GetSettlementsAsync(request.WorkspaceId, cancellationToken);
        var allExpenses = existingExpenses.Any(e => e.Id == expense.Id)
            ? existingExpenses.ToList()
            : existingExpenses.Append(expense).ToList();
        var balances = DebtSimplifier.ComputeWorkspaceBalances(allExpenses, existingSettlements);

        var membersById = access.Members.ToDictionary(m => m.Id);
        var warnings = new List<string>();
        if (balances.SharedPoolBalanceCents < 0)
        {
            warnings.Add(
                $"La cuenta común (SHARED_POOL) ha quedado en saldo negativo ({MoneyMath.Format(balances.SharedPoolBalanceCents, access.Config.Currency)}). Considera registrar una aportación con record_settlement.");
        }

        if (expense.Payers.All(p => FinanceAccounts.IsSharedPool(p.Account)) &&
            expense.Lines.Any(l => l.SplitMode != LineSplitMode.SharedPool))
        {
            warnings.Add(
                "Este gasto se pagó desde SHARED_POOL con líneas asignadas a miembros (splitMode distinto de SHARED_POOL), por lo que genera deuda de reembolso hacia la cuenta común. Si debía cubrirse íntegramente con el bote común sin generar deudas personales, corrígelo con void_or_correct_entry usando splitMode='SHARED_POOL'.");
        }

        return new RecordExpenseResponse(
            expense.Id,
            expense.WorkspaceId,
            expense.Title,
            expense.Currency,
            MoneyMath.FromCents(expense.TotalCents),
            expense.OccurredAtUtc,
            expense.Payers.Select(p => new ExpensePayerDto(
                p.Account,
                FinanceAccessGuard.ResolveAccountLabel(p.Account, membersById),
                MoneyMath.FromCents(p.AmountCents))).ToArray(),
            expense.Lines.OrderBy(l => l.LineOrder).Select(l => new ExpenseLineDto(
                l.Description,
                MoneyMath.FromCents(l.AmountCents),
                l.SplitMode.ToString().ToUpperInvariant(),
                l.Allocations.Select(a => new ExpenseAllocationDto(
                    a.MemberId,
                    membersById.TryGetValue(a.MemberId, out var m) ? m.Alias : a.MemberId.ToString(),
                    MoneyMath.FromCents(a.AmountCents))).ToArray())).ToArray(),
            MoneyMath.FromCents(balances.SharedPoolBalanceCents),
            access.Members
                .Where(m => !m.IsArchived || balances.MemberNetBalancesCents.GetValueOrDefault(m.Id) != 0)
                .Select(m => new BalanceBriefDto(
                    m.Id,
                    m.Alias,
                    MoneyMath.FromCents(balances.MemberNetBalancesCents.GetValueOrDefault(m.Id))))
                .ToArray(),
            warnings);
    }
}
