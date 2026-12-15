using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Finance.Application.Abstractions;
using Finance.Application.Features.ConfigureWorkspace;
using Finance.Application.Features.ConsumeExternalEvents;
using Finance.Application.Features.RecordExpense;
using Finance.Application.Features.VoidOrCorrectEntry;
using Finance.Domain;
using Shouldly;
using Xunit;

namespace Finance.UnitTests;

[Trait("Category", "Unit")]
public sealed class FinanceDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SplitCalculatorEqualShouldDistributeRemainderDeterministically()
    {
        var a = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var b = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var c = Guid.Parse("00000000-0000-0000-0000-000000000003");

        var result = SplitCalculator.CalculateEqual(1000, [c, a, b]);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Sum(x => x.AmountCents).ShouldBe(1000);
        result.Value.Single(x => x.MemberId == a).AmountCents.ShouldBe(334);
        result.Value.Single(x => x.MemberId == b).AmountCents.ShouldBe(333);
        result.Value.Single(x => x.MemberId == c).AmountCents.ShouldBe(333);
    }

    [Fact]
    public void SplitCalculatorWeightsShouldApplyLargestRemainderDeterministically()
    {
        var a = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var b = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var c = Guid.Parse("00000000-0000-0000-0000-000000000003");

        var result = SplitCalculator.CalculateByWeights(100, [new(a, 1), new(b, 1), new(c, 4)]);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Sum(x => x.AmountCents).ShouldBe(100);
        result.Value.Single(x => x.MemberId == a).AmountCents.ShouldBe(17);
        result.Value.Single(x => x.MemberId == b).AmountCents.ShouldBe(17);
        result.Value.Single(x => x.MemberId == c).AmountCents.ShouldBe(66);
    }

    [Fact]
    public void SplitCalculatorExactShouldRejectMismatchedTotals()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var mismatch = SplitCalculator.CalculateExact(5000, [new(a, 20m), new(b, 25m)]);
        mismatch.IsFailure.ShouldBeTrue();
        mismatch.Error.Code.ShouldBe("EXPENSE_AMOUNT_MISMATCH");
    }

    [Fact]
    public void SharedPoolContributionsAndCommonExpensesShouldNeverCreatePersonalDebt()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();

        var contribAna = Settlement.Create(wsId, FinanceAccounts.ForMember(ana), FinanceAccounts.SharedPool, 100_000, "EUR", "50% nómina Ana", Now, ana, null, Now).Value;
        var contribLuis = Settlement.Create(wsId, FinanceAccounts.ForMember(luis), FinanceAccounts.SharedPool, 150_000, "EUR", "50% nómina Luis", Now, luis, null, Now).Value;

        var grocery = Expense.Create(
            wsId,
            "Súper común",
            "Alimentación",
            "EUR",
            Now,
            ana,
            [(FinanceAccounts.SharedPool, 8_500)],
            [("Compra semanal", 8_500, LineSplitMode.SharedPool, [])],
            null,
            null,
            Now).Value;

        var snapshot = DebtSimplifier.ComputeWorkspaceBalances([grocery], [contribAna, contribLuis]);

        snapshot.SharedPoolBalanceCents.ShouldBe(241_500);
        snapshot.PoolContributionsByMemberCents[ana].ShouldBe(100_000);
        snapshot.PoolContributionsByMemberCents[luis].ShouldBe(150_000);
        snapshot.MemberNetBalancesCents.Values.Sum().ShouldBe(0);
        snapshot.MemberNetBalancesCents.GetValueOrDefault(ana).ShouldBe(0);
        snapshot.MemberNetBalancesCents.GetValueOrDefault(luis).ShouldBe(0);
        snapshot.SuggestedTransfers.ShouldBeEmpty();
    }

    [Fact]
    public void PersonalExpensePaidWithSharedPoolCardShouldCreatePoolRepaymentDebtAndClearOnRepayment()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();

        var contrib = Settlement.Create(wsId, FinanceAccounts.ForMember(ana), FinanceAccounts.SharedPool, 50_000, "EUR", "Aporte", Now, ana, null, Now).Value;
        var personalWithPoolCard = Expense.Create(
            wsId,
            "Zapatillas Ana (tarjeta común)",
            "Personal",
            "EUR",
            Now,
            ana,
            [(FinanceAccounts.SharedPool, 6_000)],
            [("Solo Ana", 6_000, LineSplitMode.Exact, [new SplitShare(ana, 6_000)])],
            null,
            null,
            Now).Value;

        var beforeRepay = DebtSimplifier.ComputeWorkspaceBalances([personalWithPoolCard], [contrib]);
        beforeRepay.SharedPoolBalanceCents.ShouldBe(44_000);
        beforeRepay.SuggestedTransfers.Count.ShouldBe(1);
        beforeRepay.SuggestedTransfers[0].FromAccount.ShouldBe(FinanceAccounts.ForMember(ana));
        beforeRepay.SuggestedTransfers[0].ToAccount.ShouldBe(FinanceAccounts.SharedPool);
        beforeRepay.SuggestedTransfers[0].AmountCents.ShouldBe(6_000);

        var repay = Settlement.Create(wsId, FinanceAccounts.ForMember(ana), FinanceAccounts.SharedPool, 6_000, "EUR", "Reposición", Now.AddHours(1), ana, null, Now.AddHours(1)).Value;
        var afterRepay = DebtSimplifier.ComputeWorkspaceBalances([personalWithPoolCard], [contrib, repay]);
        afterRepay.SharedPoolBalanceCents.ShouldBe(50_000);
        afterRepay.PoolContributionsByMemberCents[ana].ShouldBe(50_000);
        afterRepay.SuggestedTransfers.ShouldBeEmpty();
    }

    [Fact]
    public void DebtSimplifierShouldComputeMinimumTransfersForMixedTicketAndZeroSum()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();
        var carlos = Guid.NewGuid();

        var line1 = SplitCalculator.CalculateEqual(6000, [ana, luis, carlos]).Value;
        var line2 = SplitCalculator.CalculateExact(2000, [new(luis, 20m)]).Value;
        var line3 = SplitCalculator.CalculateEqual(1500, [luis, carlos]).Value;

        var expense = Expense.Create(
            wsId,
            "Súper mixto",
            "Alimentación",
            "EUR",
            Now,
            ana,
            [(FinanceAccounts.ForMember(ana), 9500)],
            [
                ("Común", 6000, LineSplitMode.Equal, line1),
                ("Solo Luis", 2000, LineSplitMode.Exact, line2),
                ("Luis y Carlos", 1500, LineSplitMode.Equal, line3),
            ],
            null,
            null,
            Now).Value;

        var snapshot = DebtSimplifier.ComputeWorkspaceBalances([expense], []);

        snapshot.MemberNetBalancesCents.Values.Sum().ShouldBe(0);
        snapshot.MemberNetBalancesCents[ana].ShouldBe(7500);
        snapshot.MemberNetBalancesCents[luis].ShouldBe(-4750);
        snapshot.MemberNetBalancesCents[carlos].ShouldBe(-2750);
        snapshot.SuggestedTransfers.Count.ShouldBe(2);
    }

    [Fact]
    public void DebtSimplifierShouldSimplifyCircularDebtsAcrossFourMembersToMinimumTransfers()
    {
        var a = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var b = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var c = Guid.Parse("00000000-0000-0000-0000-000000000003");
        var d = Guid.Parse("00000000-0000-0000-0000-000000000004");

        var balances = new Dictionary<Guid, long>
        {
            [a] = 5000,
            [b] = 1000,
            [c] = -3000,
            [d] = -3000,
        };

        var transfers = DebtSimplifier.Simplify(balances);
        transfers.Count.ShouldBe(3);
        transfers.Sum(t => t.AmountCents).ShouldBe(6000);
    }

    [Fact]
    public void VoidingExpenseAndSettlementShouldExcludeThemFromBalancesAndBlockDoubleVoid()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();

        var expense = Expense.Create(
            wsId,
            "Luz",
            "Hogar",
            "EUR",
            Now,
            ana,
            [(FinanceAccounts.ForMember(ana), 6500)],
            [("Factura", 6500, LineSplitMode.Equal, SplitCalculator.CalculateEqual(6500, [ana, luis]).Value)],
            null,
            null,
            Now).Value;

        expense.Void("Importe erróneo", ana, null, Now.AddMinutes(5)).IsSuccess.ShouldBeTrue();
        var secondVoid = expense.Void("Otro intento", ana, null, Now.AddMinutes(6));
        secondVoid.IsFailure.ShouldBeTrue();
        secondVoid.Error.Code.ShouldBe("ENTRY_ALREADY_VOIDED");

        var settlement = Settlement.Create(wsId, FinanceAccounts.ForMember(luis), FinanceAccounts.ForMember(ana), 2000, "EUR", null, Now, luis, null, Now).Value;
        settlement.Void("Duplicado", ana, null, Now.AddMinutes(7)).IsSuccess.ShouldBeTrue();
        settlement.Void("De nuevo", ana, null, Now.AddMinutes(8)).Error.Code.ShouldBe("ENTRY_ALREADY_VOIDED");

        var snapshot = DebtSimplifier.ComputeWorkspaceBalances([expense], [settlement]);
        snapshot.MemberNetBalancesCents.ShouldBeEmpty();
    }

    [Fact]
    public void SettlementShouldForbidSelfTransferAndWorkspaceConfigShouldForbidCurrencyChangeWithEntries()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();

        var selfTransfer = Settlement.Create(wsId, FinanceAccounts.ForMember(ana), FinanceAccounts.ForMember(ana), 1000, "EUR", null, Now, ana, null, Now);
        selfTransfer.IsFailure.ShouldBeTrue();
        selfTransfer.Error.Code.ShouldBe("SELF_SETTLEMENT_NOT_ALLOWED");

        var config = new FinanceWorkspaceConfig(wsId, "Piso", "EUR", true, Now);
        var forbidden = config.Configure("USD", DefaultSplitRuleType.Equal, null, hasLedgerEntries: true, Now);
        forbidden.IsFailure.ShouldBeTrue();
        forbidden.Error.Code.ShouldBe("CURRENCY_CHANGE_FORBIDDEN");
    }

    [Fact]
    public void RecurringRuleShouldAdvanceWeeklyMonthlyYearlyAndTrackReferencedMembers()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();

        var monthly = new RecurringExpenseRule(wsId, "Alquiler", "Hogar", RecurrenceFrequency.Monthly, 1, new DateOnly(2026, 12, 1), "{}", $"{ana},{luis}", ana, Now);
        monthly.ReferencesMember(luis).ShouldBeTrue();
        monthly.AdvanceAfterOccurrence(new DateOnly(2026, 12, 1), Now);
        monthly.NextRunDate.ShouldBe(new DateOnly(2027, 1, 1));

        var weekly = new RecurringExpenseRule(wsId, "Limpieza", "Hogar", RecurrenceFrequency.Weekly, 2, new DateOnly(2026, 12, 1), "{}", $"{ana}", ana, Now);
        weekly.AdvanceAfterOccurrence(new DateOnly(2026, 12, 1), Now);
        weekly.NextRunDate.ShouldBe(new DateOnly(2026, 12, 15));

        var yearly = new RecurringExpenseRule(wsId, "Seguro", "Hogar", RecurrenceFrequency.Yearly, 1, new DateOnly(2026, 12, 1), "{}", $"{ana}", ana, Now);
        yearly.AdvanceAfterOccurrence(new DateOnly(2026, 12, 1), Now);
        yearly.NextRunDate.ShouldBe(new DateOnly(2027, 12, 1));
    }

    [Fact]
    public async Task ShoppingTripCompletedConsumerShouldCreateExpenseIdempotentlyBySourceRef()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();
        var tripId = Guid.NewGuid();

        var repo = new InMemoryFinanceRepository(wsId, ana, luis);
        var outbox = new FakeOutboxWriter();
        var consumer = new ShoppingTripCompletedConsumer(repo, new FixedClock(Now), outbox);

        var evt = new ShoppingTripCompletedIntegrationEvent(
            Guid.NewGuid(),
            Now,
            wsId,
            tripId,
            "Compra Mercadona",
            FinanceAccounts.ForMember(ana),
            48.20m,
            [new ShoppingTripLineSnapshot("Despensa común", 48.20m, "EQUAL", [ana, luis])]);

        await consumer.HandleAsync(evt);
        await consumer.HandleAsync(evt); // Duplicate sourceRef must not duplicate expense

        repo.Expenses.Count.ShouldBe(1);
        repo.Expenses[0].TotalCents.ShouldBe(4820);
        repo.Expenses[0].SourceRef.ShouldBe($"shopping:{tripId:D}");
        outbox.Events.Count.ShouldBe(1);
    }

    [Fact]
    public async Task RecordExpenseHandlerShouldWarnWhenSharedPoolPaysNonPoolLinesAndNotWarnForSharedPoolLines()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();

        var repo = new InMemoryFinanceRepository(wsId, ana, luis);
        repo.Settlements.Add(Settlement.Create(
            wsId,
            FinanceAccounts.ForMember(ana),
            FinanceAccounts.SharedPool,
            250_000,
            "EUR",
            "Aportación inicial",
            Now.AddMinutes(-5),
            ana,
            null,
            Now.AddMinutes(-5)).Value);

        var handler = new RecordExpenseHandler(repo, new FakeCurrentUser("user-ana"), new FixedClock(Now), new FakeOutboxWriter());

        var poolCovered = await handler.HandleAsync(new RecordExpenseCommand(
            Guid.NewGuid(),
            wsId,
            "Alquiler cubierto por bote",
            [new ExpensePayerInput(FinanceAccounts.SharedPool, 800m)],
            [new ExpenseLineInput("Alquiler", 800m, "SHARED_POOL")]));

        poolCovered.IsSuccess.ShouldBeTrue();
        poolCovered.Value.SharedPoolBalance.ShouldBe(1700m);
        poolCovered.Value.Warnings.ShouldBeEmpty();

        var poolReimbursable = await handler.HandleAsync(new RecordExpenseCommand(
            Guid.NewGuid(),
            wsId,
            "Adelanto personal desde bote",
            [new ExpensePayerInput(FinanceAccounts.SharedPool, 100m)],
            [new ExpenseLineInput("Adelanto", 100m, "EQUAL", [new ExpenseLineParticipantInput(ana), new ExpenseLineParticipantInput(luis)])]));

        poolReimbursable.IsSuccess.ShouldBeTrue();
        poolReimbursable.Value.Warnings.ShouldContain(w => w.Contains("void_or_correct_entry", StringComparison.Ordinal) && w.Contains("SHARED_POOL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VoidOrCorrectSettlementShouldRejectUnknownAccountInReplacement()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();
        var foreignMemberId = Guid.NewGuid();

        var repo = new InMemoryFinanceRepository(wsId, ana, luis);
        var original = Settlement.Create(
            wsId,
            luis.ToString(),
            ana.ToString(),
            5000,
            "EUR",
            "Pago inicial",
            Now,
            ana,
            replacesEntryId: null,
            Now).Value;
        repo.Settlements.Add(original);

        var handler = new VoidOrCorrectEntryHandler(
            repo,
            new FakeCurrentUser("user-ana"),
            new FixedClock(Now.AddMinutes(5)),
            new FakeOutboxWriter());

        var invalidReplacement = await handler.HandleAsync(new VoidOrCorrectEntryCommand(
            Guid.NewGuid(),
            wsId,
            original.Id,
            "Corrección cuenta destino",
            ReplacementSettlement: new ReplacementSettlementPayload(
                luis.ToString(),
                foreignMemberId.ToString(),
                50m,
                "Cuenta inexistente")));

        invalidReplacement.IsFailure.ShouldBeTrue();
        invalidReplacement.Error.Code.ShouldBe("MEMBER_NOT_FOUND");
        original.Status.ShouldBe(LedgerEntryStatus.Active);
        repo.Settlements.Count.ShouldBe(1);
    }

    [Fact]
    public async Task MemberAddedConsumerShouldNotOverwriteNewerProjection()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();
        var martaId = Guid.NewGuid();
        var repo = new InMemoryFinanceRepository(wsId, ana, luis);

        // Simulate out-of-order delivery: MemberUpdated ("márta") arrives before MemberAdded ("Marta")
        var updatedConsumer = new MemberUpdatedConsumer(repo);
        await updatedConsumer.HandleAsync(new MemberUpdatedIntegrationEvent(
            Guid.NewGuid(),
            Now,
            wsId,
            martaId,
            "márta",
            "MEMBER",
            "MANAGED",
            null));

        var addedConsumer = new MemberAddedConsumer(repo);
        await addedConsumer.HandleAsync(new MemberAddedIntegrationEvent(
            Guid.NewGuid(),
            Now,
            wsId,
            martaId,
            "Marta",
            "MEMBER",
            "MANAGED",
            null));

        var projection = await repo.GetMemberByIdAsync(wsId, martaId);
        projection.ShouldNotBeNull();
        projection.Alias.ShouldBe("márta");
    }

    [Theory]
    [InlineData("ÁÉÍ")]
    [InlineData("ΩΩΩ")]
    [InlineData("123")]
    public void FinanceWorkspaceConfigShouldRejectNonAsciiCurrencyLetters(string invalidCurrency)
    {
        var config = new FinanceWorkspaceConfig(Guid.NewGuid(), "Casa", "EUR", true, Now);

        var result = config.Configure(invalidCurrency, DefaultSplitRuleType.Equal, null, hasLedgerEntries: false, Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("VALIDATION_ERROR");
    }

    [Fact]
    public void SplitCalculatorByWeightsShouldRejectNegativeWeights()
    {
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();

        var result = SplitCalculator.CalculateByWeights(
            10_000,
            [new SplitInput(ana, 60m), new SplitInput(luis, -10m)]);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("VALIDATION_ERROR");
    }

    [Fact]
    public void SplitCalculatorByWeightsShouldRejectOversizedWeightsWithoutOverflow()
    {
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();

        var result = SplitCalculator.CalculateByWeights(
            10_000,
            [new SplitInput(ana, 10_000_000m), new SplitInput(luis, 1m)]);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("VALIDATION_ERROR");
    }

    [Fact]
    public void DebtSimplifierShouldPreserveZeroSumWhenMemberPaysForSharedPoolLine()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();

        var expense = Expense.Create(
            wsId,
            "Compra para bote",
            "Hogar",
            "EUR",
            Now,
            ana,
            [(FinanceAccounts.ForMember(ana), 4000)],
            [("Suministros comunes", 4000, LineSplitMode.SharedPool, [])],
            null,
            null,
            Now).Value;

        var snapshot = DebtSimplifier.ComputeWorkspaceBalances([expense], []);

        snapshot.MemberNetBalancesCents.Values.Sum().ShouldBe(0);
        snapshot.SuggestedTransfers.Count.ShouldBe(1);
        snapshot.SuggestedTransfers.Single().FromAccount.ShouldBe(FinanceAccounts.SharedPool);
        snapshot.SuggestedTransfers.Single().ToAccount.ShouldBe(FinanceAccounts.ForMember(ana));
        snapshot.SuggestedTransfers.Single().AmountCents.ShouldBe(4000);
    }

    [Fact]
    public void DebtSimplifierShouldPreserveZeroSumForMixedSharedPoolAndMemberPayers()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();

        // SHARED_POOL pays 60 EUR + Ana pays 40 EUR for a 100 EUR line split 50/50 between Ana and Luis.
        var expense = Expense.Create(
            wsId,
            "Cena mixta",
            "Restaurantes",
            "EUR",
            Now,
            ana,
            [(FinanceAccounts.SharedPool, 6000), (FinanceAccounts.ForMember(ana), 4000)],
            [("Cena", 10000, LineSplitMode.Equal, SplitCalculator.CalculateEqual(10000, [ana, luis]).Value)],
            null,
            null,
            Now).Value;

        var snapshot = DebtSimplifier.ComputeWorkspaceBalances([expense], []);

        snapshot.SharedPoolBalanceCents.ShouldBe(-6000);
        snapshot.MemberNetBalancesCents.Values.Sum().ShouldBe(0);
        snapshot.SuggestedTransfers.Where(t => t.ToAccount == FinanceAccounts.SharedPool).Sum(t => t.AmountCents).ShouldBe(6000);
    }

    [Fact]
    public void ConfigureFinanceWorkspaceValidatorShouldRejectNumericSplitRule()
    {
        var validator = new ConfigureFinanceWorkspaceValidator();
        var result = validator.Validate(new ConfigureFinanceWorkspaceCommand(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "EUR",
            "99"));

        result.IsValid.ShouldBeFalse();
    }

    private sealed class FakeCurrentUser(string userId) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public string UserId => userId;
        public string? Email => $"{userId}@example.com";
        public string? DisplayName => userId;
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class FakeOutboxWriter : IOutboxWriter
    {
        public List<IIntegrationEvent> Events { get; } = [];
        public void Enqueue(IIntegrationEvent integrationEvent) => Events.Add(integrationEvent);
    }

    private sealed class InMemoryFinanceRepository : IFinanceRepository
    {
        private readonly FinanceWorkspaceConfig _config;
        private readonly List<WorkspaceMemberProjection> _members;
        public List<Expense> Expenses { get; } = [];
        public List<Settlement> Settlements { get; } = [];

        public InMemoryFinanceRepository(Guid wsId, Guid ana, Guid luis)
        {
            _config = new FinanceWorkspaceConfig(wsId, "Casa", "EUR", true, Now);
            _members =
            [
                new WorkspaceMemberProjection(ana, wsId, "Ana", "ADMIN", "LINKED", "user-ana"),
                new WorkspaceMemberProjection(luis, wsId, "Luis", "MEMBER", "MANAGED", null),
            ];
        }

        public Task<FinanceWorkspaceConfig?> GetWorkspaceConfigAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<FinanceWorkspaceConfig?>(_config);
        public void AddWorkspaceConfig(FinanceWorkspaceConfig config) { }
        public Task<IReadOnlyList<WorkspaceMemberProjection>> GetMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkspaceMemberProjection>>(_members);
        public Task<WorkspaceMemberProjection?> GetMemberByIdAsync(Guid workspaceId, Guid memberId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_members.FirstOrDefault(m => m.Id == memberId));
        public Task<WorkspaceMemberProjection?> GetMemberByUserIdAsync(Guid workspaceId, string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_members.FirstOrDefault(m => m.UserId == userId));
        public void AddMemberProjection(WorkspaceMemberProjection member) => _members.Add(member);
        public void RemoveMemberProjection(WorkspaceMemberProjection member) => _members.Remove(member);
        public Task<bool> HasLedgerEntriesAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Expenses.Count > 0);
        public Task<IReadOnlyList<Expense>> GetExpensesAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Expense>>(Expenses);
        public Task<Expense?> GetExpenseByIdAsync(Guid workspaceId, Guid expenseId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Expenses.FirstOrDefault(e => e.Id == expenseId));
        public Task<bool> ExistsExpenseBySourceRefAsync(Guid workspaceId, string sourceRef, CancellationToken cancellationToken = default) =>
            Task.FromResult(Expenses.Any(e => e.SourceRef == sourceRef));
        public void AddExpense(Expense expense) => Expenses.Add(expense);
        public Task<IReadOnlyList<Settlement>> GetSettlementsAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Settlement>>(Settlements);
        public Task<Settlement?> GetSettlementByIdAsync(Guid workspaceId, Guid settlementId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Settlements.FirstOrDefault(s => s.Id == settlementId));
        public void AddSettlement(Settlement settlement) => Settlements.Add(settlement);
        public Task<IReadOnlyList<RecurringExpenseRule>> GetRecurringRulesAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RecurringExpenseRule>>([]);
        public Task<RecurringExpenseRule?> GetRecurringRuleByIdAsync(Guid workspaceId, Guid ruleId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RecurringExpenseRule?>(null);
        public Task<IReadOnlyList<RecurringExpenseRule>> GetDueRecurringRulesAsync(DateOnly today, Guid? workspaceId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RecurringExpenseRule>>([]);
        public void AddRecurringRule(RecurringExpenseRule rule) { }
    }
}
