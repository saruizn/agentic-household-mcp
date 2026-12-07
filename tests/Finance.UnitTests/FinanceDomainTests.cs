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

        // 10.00 EUR / 3 = 3.34, 3.33, 3.33 -> exact sum 10.00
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

        // 1.00 EUR split with weights 1 : 1 : 4 => 16.666, 16.666, 66.666 -> 17, 17, 66? No: floors 16+16+66=98, rem=2;
        // All fractions are 2/3, tie-break by MemberId ascending -> a=17, b=17, c=66 (sum = 100)
        var result = SplitCalculator.CalculateByWeights(100, [new(a, 1), new(b, 1), new(c, 4)]);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Sum(x => x.AmountCents).ShouldBe(100);
        result.Value.Single(x => x.MemberId == a).AmountCents.ShouldBe(17);
        result.Value.Single(x => x.MemberId == b).AmountCents.ShouldBe(17);
        result.Value.Single(x => x.MemberId == c).AmountCents.ShouldBe(66);
    }

    [Fact]
    public void SharedPoolContributionsAndCommonExpensesShouldNeverCreatePersonalDebt()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();

        // Month 1: Ana puts 1000 EUR (50% of 2000), Luis puts 1500 EUR (50% of 3000) into SHARED_POOL
        var contribAna = Settlement.Create(wsId, FinanceAccounts.ForMember(ana), FinanceAccounts.SharedPool, 100_000, "EUR", "50% nómina Ana", Now, ana, null, Now).Value;
        var contribLuis = Settlement.Create(wsId, FinanceAccounts.ForMember(luis), FinanceAccounts.SharedPool, 150_000, "EUR", "50% nómina Luis", Now, luis, null, Now).Value;

        // Paid 85.00 EUR supermarket from SHARED_POOL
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
    public void DebtSimplifierShouldComputeMinimumTransfersForMixedTicketAndZeroSum()
    {
        var wsId = Guid.NewGuid();
        var ana = Guid.NewGuid();
        var luis = Guid.NewGuid();
        var carlos = Guid.NewGuid();

        // Mixed ticket 95 EUR paid by Ana:
        // - 60 EUR common (20 each)
        // - 20 EUR only Luis
        // - 15 EUR split between Luis and Carlos (7.50 each)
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

        // Ana paid 95, consumed 20 -> +75.00
        // Luis consumed 20 + 20 + 7.50 -> -47.50
        // Carlos consumed 20 + 7.50 -> -27.50
        snapshot.MemberNetBalancesCents.Values.Sum().ShouldBe(0);
        snapshot.MemberNetBalancesCents[ana].ShouldBe(7500);
        snapshot.MemberNetBalancesCents[luis].ShouldBe(-4750);
        snapshot.MemberNetBalancesCents[carlos].ShouldBe(-2750);
        snapshot.SuggestedTransfers.Count.ShouldBe(2);
    }

    [Fact]
    public void VoidingExpenseShouldExcludeItFromBalancesAndBlockDoubleVoid()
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

        var snapshot = DebtSimplifier.ComputeWorkspaceBalances([expense], []);
        snapshot.MemberNetBalancesCents.ShouldBeEmpty();
    }

    [Fact]
    public void WorkspaceConfigShouldForbidCurrencyChangeWhenLedgerHasEntries()
    {
        var config = new FinanceWorkspaceConfig(Guid.NewGuid(), "Piso", "EUR", true, Now);

        var forbidden = config.Configure("USD", DefaultSplitRuleType.Equal, null, hasLedgerEntries: true, Now);
        forbidden.IsFailure.ShouldBeTrue();
        forbidden.Error.Code.ShouldBe("CURRENCY_CHANGE_FORBIDDEN");
    }
}
