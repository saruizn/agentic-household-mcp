using BuildingBlocks.Domain;

namespace Finance.Domain;

public sealed class Expense : AggregateRoot<Guid>
{
    private readonly List<ExpensePayer> _payers = [];
    private readonly List<ExpenseLine> _lines = [];

    private Expense()
    {
    }

    private Expense(
        Guid id,
        Guid workspaceId,
        string title,
        string? category,
        string currency,
        long totalCents,
        DateTimeOffset occurredAtUtc,
        Guid recordedByMemberId,
        string? sourceRef,
        Guid? replacesEntryId,
        DateTimeOffset createdAtUtc)
        : base(id)
    {
        WorkspaceId = workspaceId;
        Title = title.Trim();
        Category = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        Currency = currency.Trim().ToUpperInvariant();
        TotalCents = totalCents;
        OccurredAtUtc = occurredAtUtc;
        RecordedByMemberId = recordedByMemberId;
        SourceRef = string.IsNullOrWhiteSpace(sourceRef) ? null : sourceRef.Trim();
        ReplacesEntryId = replacesEntryId;
        Status = LedgerEntryStatus.Active;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid WorkspaceId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string? Category { get; private set; }
    public string Currency { get; private set; } = "EUR";
    public long TotalCents { get; private set; }
    public DateTimeOffset OccurredAtUtc { get; private set; }
    public Guid RecordedByMemberId { get; private set; }
    public string? SourceRef { get; private set; }
    public LedgerEntryStatus Status { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? VoidedAtUtc { get; private set; }
    public Guid? VoidedByMemberId { get; private set; }
    public string? VoidReason { get; private set; }
    public Guid? ReplacedByEntryId { get; private set; }
    public Guid? ReplacesEntryId { get; private set; }

    public IReadOnlyCollection<ExpensePayer> Payers => _payers.AsReadOnly();
    public IReadOnlyCollection<ExpenseLine> Lines => _lines.AsReadOnly();

    public static Result<Expense> Create(
        Guid workspaceId,
        string title,
        string? category,
        string currency,
        DateTimeOffset occurredAtUtc,
        Guid recordedByMemberId,
        IReadOnlyCollection<(string Account, long AmountCents)> payers,
        IReadOnlyCollection<(string Description, long AmountCents, LineSplitMode SplitMode, IReadOnlyList<SplitShare> Allocations)> lines,
        string? sourceRef,
        Guid? replacesEntryId,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return DomainError.Validation("El título del gasto es obligatorio.");
        }

        if (payers.Count == 0 || payers.Any(p => p.AmountCents <= 0))
        {
            return DomainError.Validation(
                "Debe existir al menos un pagador con importe positivo.",
                suggestedNextStep: "Indica payers[] con account (memberId o SHARED_POOL) y amount > 0.");
        }

        if (lines.Count == 0 || lines.Any(l => l.AmountCents <= 0))
        {
            return DomainError.Validation(
                "Debe existir al menos una línea de gasto con importe positivo.",
                suggestedNextStep: "Indica lines[] con description, amount > 0 y modo de reparto.");
        }

        var payersTotal = payers.Sum(p => p.AmountCents);
        var linesTotal = lines.Sum(l => l.AmountCents);
        if (payersTotal != linesTotal)
        {
            return DomainError.Conflict(
                "EXPENSE_AMOUNT_MISMATCH",
                $"La suma de pagadores ({MoneyMath.Format(payersTotal, currency)}) no coincide con la suma de líneas ({MoneyMath.Format(linesTotal, currency)}).",
                currentContext: $"PayersTotal={MoneyMath.FromCents(payersTotal):0.00}, LinesTotal={MoneyMath.FromCents(linesTotal):0.00}",
                suggestedNextStep: "Ajusta los importes de payers[] o lines[] para que cuadren exactamente al céntimo.");
        }

        var expenseId = Guid.NewGuid();
        var expense = new Expense(
            expenseId,
            workspaceId,
            title,
            category,
            currency,
            payersTotal,
            occurredAtUtc,
            recordedByMemberId,
            sourceRef,
            replacesEntryId,
            now);

        foreach (var (account, amountCents) in payers)
        {
            expense._payers.Add(new ExpensePayer(expenseId, FinanceAccounts.Normalize(account), amountCents));
        }

        var lineOrder = 0;
        foreach (var (description, amountCents, splitMode, allocations) in lines)
        {
            if (splitMode != LineSplitMode.SharedPool)
            {
                var allocSum = allocations.Sum(a => a.AmountCents);
                if (allocSum != amountCents)
                {
                    return DomainError.Conflict(
                        "EXPENSE_AMOUNT_MISMATCH",
                        $"La línea '{description}' no cuadra: repartido {MoneyMath.Format(allocSum, currency)} vs importe {MoneyMath.Format(amountCents, currency)}.");
                }
            }

            var line = new ExpenseLine(expenseId, lineOrder++, description, amountCents, splitMode);
            foreach (var share in allocations)
            {
                line.AddAllocation(share.MemberId, share.AmountCents);
            }

            expense._lines.Add(line);
        }

        return expense;
    }

    public Result Void(string reason, Guid actorMemberId, Guid? replacedByEntryId, DateTimeOffset now)
    {
        if (Status == LedgerEntryStatus.Voided)
        {
            return Result.Failure(DomainError.Conflict(
                "ENTRY_ALREADY_VOIDED",
                $"El gasto '{Title}' ({Id}) ya fue anulado previamente.",
                currentContext: $"VoidedAtUtc={VoidedAtUtc:O}, VoidReason={VoidReason}",
                suggestedNextStep: "Consulta finance://workspaces/{workspaceId}/ledger para comprobar el estado actual."));
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return Result.Failure(DomainError.Validation(
                "El motivo de anulación (reason) es obligatorio.",
                suggestedNextStep: "Proporciona una breve explicación del motivo de anulación o corrección."));
        }

        Status = LedgerEntryStatus.Voided;
        VoidReason = reason.Trim();
        VoidedByMemberId = actorMemberId;
        VoidedAtUtc = now;
        ReplacedByEntryId = replacedByEntryId;
        return Result.Success();
    }
}

public sealed class ExpensePayer : Entity<Guid>
{
    private ExpensePayer()
    {
    }

    internal ExpensePayer(Guid expenseId, string account, long amountCents)
        : base(Guid.NewGuid())
    {
        ExpenseId = expenseId;
        Account = account;
        AmountCents = amountCents;
    }

    public Guid ExpenseId { get; private set; }
    public string Account { get; private set; } = string.Empty;
    public long AmountCents { get; private set; }
}

public sealed class ExpenseLine : Entity<Guid>
{
    private readonly List<ExpenseLineAllocation> _allocations = [];

    private ExpenseLine()
    {
    }

    internal ExpenseLine(Guid expenseId, int lineOrder, string description, long amountCents, LineSplitMode splitMode)
        : base(Guid.NewGuid())
    {
        ExpenseId = expenseId;
        LineOrder = lineOrder;
        Description = description.Trim();
        AmountCents = amountCents;
        SplitMode = splitMode;
    }

    public Guid ExpenseId { get; private set; }
    public int LineOrder { get; private set; }
    public string Description { get; private set; } = string.Empty;
    public long AmountCents { get; private set; }
    public LineSplitMode SplitMode { get; private set; }

    public IReadOnlyCollection<ExpenseLineAllocation> Allocations => _allocations.AsReadOnly();

    internal void AddAllocation(Guid memberId, long amountCents) =>
        _allocations.Add(new ExpenseLineAllocation(Id, memberId, amountCents));
}

public sealed class ExpenseLineAllocation : Entity<Guid>
{
    private ExpenseLineAllocation()
    {
    }

    internal ExpenseLineAllocation(Guid expenseLineId, Guid memberId, long amountCents)
        : base(Guid.NewGuid())
    {
        ExpenseLineId = expenseLineId;
        MemberId = memberId;
        AmountCents = amountCents;
    }

    public Guid ExpenseLineId { get; private set; }
    public Guid MemberId { get; private set; }
    public long AmountCents { get; private set; }
}

public sealed class Settlement : AggregateRoot<Guid>
{
    private Settlement()
    {
    }

    private Settlement(
        Guid id,
        Guid workspaceId,
        string fromAccount,
        string toAccount,
        SettlementKind kind,
        long amountCents,
        string currency,
        string? note,
        DateTimeOffset settledAtUtc,
        Guid recordedByMemberId,
        Guid? replacesEntryId,
        DateTimeOffset createdAtUtc)
        : base(id)
    {
        WorkspaceId = workspaceId;
        FromAccount = fromAccount;
        ToAccount = toAccount;
        Kind = kind;
        AmountCents = amountCents;
        Currency = currency.Trim().ToUpperInvariant();
        Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        SettledAtUtc = settledAtUtc;
        RecordedByMemberId = recordedByMemberId;
        ReplacesEntryId = replacesEntryId;
        Status = LedgerEntryStatus.Active;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid WorkspaceId { get; private set; }
    public string FromAccount { get; private set; } = string.Empty;
    public string ToAccount { get; private set; } = string.Empty;
    public SettlementKind Kind { get; private set; }
    public long AmountCents { get; private set; }
    public string Currency { get; private set; } = "EUR";
    public string? Note { get; private set; }
    public DateTimeOffset SettledAtUtc { get; private set; }
    public Guid RecordedByMemberId { get; private set; }
    public LedgerEntryStatus Status { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? VoidedAtUtc { get; private set; }
    public Guid? VoidedByMemberId { get; private set; }
    public string? VoidReason { get; private set; }
    public Guid? ReplacedByEntryId { get; private set; }
    public Guid? ReplacesEntryId { get; private set; }

    public static Result<Settlement> Create(
        Guid workspaceId,
        string fromAccount,
        string toAccount,
        long amountCents,
        string currency,
        string? note,
        DateTimeOffset settledAtUtc,
        Guid recordedByMemberId,
        Guid? replacesEntryId,
        DateTimeOffset now)
    {
        if (amountCents <= 0)
        {
            return DomainError.Validation(
                "El importe de la liquidación o transferencia debe ser mayor que 0.",
                suggestedNextStep: "Proporciona un importe positivo.");
        }

        var normalizedFrom = FinanceAccounts.Normalize(fromAccount);
        var normalizedTo = FinanceAccounts.Normalize(toAccount);

        if (string.Equals(normalizedFrom, normalizedTo, StringComparison.OrdinalIgnoreCase))
        {
            return DomainError.Conflict(
                "SELF_SETTLEMENT_NOT_ALLOWED",
                "No se puede registrar una liquidación o transferencia entre la misma cuenta origen y destino.",
                currentContext: $"Account={normalizedFrom}",
                suggestedNextStep: "Especifica dos cuentas distintas (memberId -> memberId, memberId -> SHARED_POOL o SHARED_POOL -> memberId).");
        }

        var kind = FinanceAccounts.IsSharedPool(normalizedTo)
            ? SettlementKind.PoolContribution
            : FinanceAccounts.IsSharedPool(normalizedFrom)
                ? SettlementKind.PoolReimbursement
                : SettlementKind.MemberToMember;

        return new Settlement(
            Guid.NewGuid(),
            workspaceId,
            normalizedFrom,
            normalizedTo,
            kind,
            amountCents,
            currency,
            note,
            settledAtUtc,
            recordedByMemberId,
            replacesEntryId,
            now);
    }

    public Result Void(string reason, Guid actorMemberId, Guid? replacedByEntryId, DateTimeOffset now)
    {
        if (Status == LedgerEntryStatus.Voided)
        {
            return Result.Failure(DomainError.Conflict(
                "ENTRY_ALREADY_VOIDED",
                $"La liquidación ({Id}) ya fue anulada previamente.",
                currentContext: $"VoidedAtUtc={VoidedAtUtc:O}, VoidReason={VoidReason}",
                suggestedNextStep: "Consulta finance://workspaces/{workspaceId}/ledger para ver el estado actual."));
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return Result.Failure(DomainError.Validation("El motivo de anulación (reason) es obligatorio."));
        }

        Status = LedgerEntryStatus.Voided;
        VoidReason = reason.Trim();
        VoidedByMemberId = actorMemberId;
        VoidedAtUtc = now;
        ReplacedByEntryId = replacedByEntryId;
        return Result.Success();
    }
}

public sealed class RecurringExpenseRule : AggregateRoot<Guid>
{
    private RecurringExpenseRule()
    {
    }

    public RecurringExpenseRule(
        Guid workspaceId,
        string title,
        string? category,
        RecurrenceFrequency frequency,
        int interval,
        DateOnly nextRunDate,
        string templatePayloadJson,
        string referencedMemberIdsCsv,
        Guid createdByMemberId,
        DateTimeOffset now)
        : base(Guid.NewGuid())
    {
        WorkspaceId = workspaceId;
        Title = title.Trim();
        Category = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        Frequency = frequency;
        Interval = Math.Max(1, interval);
        NextRunDate = nextRunDate;
        TemplatePayloadJson = templatePayloadJson;
        ReferencedMemberIdsCsv = referencedMemberIdsCsv;
        Status = RecurringRuleStatus.Active;
        CreatedByMemberId = createdByMemberId;
        CreatedAtUtc = now;
        UpdatedAtUtc = now;
    }

    public Guid WorkspaceId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string? Category { get; private set; }
    public RecurrenceFrequency Frequency { get; private set; }
    public int Interval { get; private set; }
    public DateOnly NextRunDate { get; private set; }
    public DateOnly? LastRunDate { get; private set; }
    public string TemplatePayloadJson { get; private set; } = string.Empty;
    public string ReferencedMemberIdsCsv { get; private set; } = string.Empty;
    public RecurringRuleStatus Status { get; private set; }
    public string? PauseReason { get; private set; }
    public Guid CreatedByMemberId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public bool ReferencesMember(Guid memberId) =>
        ReferencedMemberIdsCsv
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(x => Guid.TryParse(x, out var id) && id == memberId);

    public void UpdateTemplate(
        string title,
        string? category,
        RecurrenceFrequency frequency,
        int interval,
        DateOnly nextRunDate,
        string templatePayloadJson,
        string referencedMemberIdsCsv,
        DateTimeOffset now)
    {
        Title = title.Trim();
        Category = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        Frequency = frequency;
        Interval = Math.Max(1, interval);
        NextRunDate = nextRunDate;
        TemplatePayloadJson = templatePayloadJson;
        ReferencedMemberIdsCsv = referencedMemberIdsCsv;
        UpdatedAtUtc = now;
    }

    public void Pause(string? reason, bool autoPausedByArchive, DateTimeOffset now)
    {
        Status = autoPausedByArchive ? RecurringRuleStatus.AutoPausedMemberArchived : RecurringRuleStatus.Paused;
        PauseReason = reason;
        UpdatedAtUtc = now;
    }

    public void Resume(DateTimeOffset now)
    {
        Status = RecurringRuleStatus.Active;
        PauseReason = null;
        UpdatedAtUtc = now;
    }

    public void MarkDeleted(DateTimeOffset now)
    {
        Status = RecurringRuleStatus.Deleted;
        UpdatedAtUtc = now;
    }

    public void AdvanceAfterOccurrence(DateOnly occurrenceDate, DateTimeOffset now)
    {
        var safeInterval = Math.Clamp(Interval, 1, 3650);
        LastRunDate = occurrenceDate;
        NextRunDate = Frequency switch
        {
            RecurrenceFrequency.Weekly => occurrenceDate.AddDays(7 * safeInterval),
            RecurrenceFrequency.Monthly => occurrenceDate.AddMonths(safeInterval),
            RecurrenceFrequency.Yearly => occurrenceDate.AddYears(Math.Min(safeInterval, 100)),
            _ => occurrenceDate.AddMonths(safeInterval),
        };
        UpdatedAtUtc = now;
    }
}
