using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Pantry.Application.Abstractions;
using Pantry.Application.Features.ConsumeExternalEvents;
using Pantry.Application.Features.ManageShoppingList;
using Pantry.Application.Features.ManageShoppingTrip;
using Pantry.Application.Features.ReadPantry;
using Pantry.Application.Features.UpsertPantryItems;
using Pantry.Domain;
using Shouldly;
using Xunit;

namespace Pantry.UnitTests;

[Trait("Category", "Unit")]
public sealed class PantryDomainAndApplicationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InventoryQueryShouldReturnOnboardingHintWhenEmptyAndAlertsWhenPopulated()
    {
        var (repo, workspaceId, _, userId) = CreateSeededWorkspace(isPantryEnabled: true, isFinanceEnabled: true, memberCount: 1);
        var queryHandler = new GetPantryInventoryHandler(repo, new FakeCurrentUser(userId), new FixedClock(Now));

        var empty = await queryHandler.HandleAsync(new GetPantryInventoryQuery(workspaceId));
        empty.IsSuccess.ShouldBeTrue();
        empty.Value.Items.ShouldBeEmpty();
        empty.Value.OnboardingHint.ShouldNotBeNullOrWhiteSpace();

        var upsertHandler = new UpsertPantryItemsHandler(repo, new FakeCurrentUser(userId), new FixedClock(Now));
        var upsert = await upsertHandler.HandleAsync(new UpsertPantryItemsCommand(
            Guid.NewGuid(),
            workspaceId,
            [
                new PantryItemOperationInput("UPSERT", null, "Leche", "LOW", IsEssential: true, ExpiresOn: "2026-12-23"),
                new PantryItemOperationInput("UPSERT", null, "Yogur", "HIGH", IsEssential: false, ExpiresOn: "2026-12-18"),
                new PantryItemOperationInput("UPSERT", null, "Aceite", "HIGH", IsEssential: true, ExpiresOn: null),
            ]));

        upsert.IsSuccess.ShouldBeTrue();
        upsert.Value.CreatedCount.ShouldBe(3);
        upsert.Value.Warnings.Count.ShouldBeGreaterThanOrEqualTo(3);

        var populated = await queryHandler.HandleAsync(new GetPantryInventoryQuery(workspaceId));
        populated.IsSuccess.ShouldBeTrue();
        populated.Value.OnboardingHint.ShouldBeNull();
        populated.Value.Summary.TotalItems.ShouldBe(3);
        populated.Value.Alerts.Expired.Select(i => i.Name).ShouldBe(["Yogur"]);
        populated.Value.Alerts.ExpiringSoon.Select(i => i.Name).ShouldBe(["Leche"]);
        populated.Value.Alerts.LowOrOutEssentials.Select(i => i.Name).ShouldBe(["Leche"]);
    }

    [Fact]
    public async Task UpsertPantryItemsShouldRejectInvalidStockLevelAndInvalidDate()
    {
        var (repo, workspaceId, _, userId) = CreateSeededWorkspace(isPantryEnabled: true, isFinanceEnabled: false, memberCount: 1);
        var handler = new UpsertPantryItemsHandler(repo, new FakeCurrentUser(userId), new FixedClock(Now));

        var badStock = await handler.HandleAsync(new UpsertPantryItemsCommand(
            Guid.NewGuid(),
            workspaceId,
            [new PantryItemOperationInput("UPSERT", null, "Pan", "MEDIUM", null, null)]));
        badStock.IsFailure.ShouldBeTrue();
        badStock.Error.Code.ShouldBe(PantryErrors.InvalidStockLevel);

        var badDate = await handler.HandleAsync(new UpsertPantryItemsCommand(
            Guid.NewGuid(),
            workspaceId,
            [new PantryItemOperationInput("UPSERT", null, "Pan", "HIGH", null, "20/12/2026")]));
        badDate.IsFailure.ShouldBeTrue();
        badDate.Error.Code.ShouldBe(PantryErrors.InvalidExpirationDate);
    }

    [Fact]
    public async Task ShoppingListAddShouldCreateUnclearItemAndClearListShouldResetOnlyListFlag()
    {
        var (repo, workspaceId, _, userId) = CreateSeededWorkspace(isPantryEnabled: true, isFinanceEnabled: false, memberCount: 1);
        var handler = new ManageShoppingListHandler(repo, new FakeCurrentUser(userId), new FixedClock(Now));

        var added = await handler.HandleAsync(new ManageShoppingListCommand(
            Guid.NewGuid(),
            workspaceId,
            "ADD",
            [new ShoppingListItemInput(null, "Huevos", "Camperos docena")]));

        added.IsSuccess.ShouldBeTrue();
        added.Value.CurrentShoppingList.Count.ShouldBe(1);
        added.Value.CurrentShoppingList[0].StockLevel.ShouldBe("UNCLEAR");
        added.Value.CurrentShoppingList[0].ShoppingListNote.ShouldBe("Camperos docena");

        var cleared = await handler.HandleAsync(new ManageShoppingListCommand(Guid.NewGuid(), workspaceId, "CLEAR_LIST"));
        cleared.IsSuccess.ShouldBeTrue();
        cleared.Value.CurrentShoppingList.ShouldBeEmpty();

        var items = await repo.GetItemsAsync(workspaceId);
        items.Count.ShouldBe(1);
        items[0].StockLevel.ShouldBe(StockLevel.Unclear);
        items[0].OnShoppingList.ShouldBeFalse();
    }

    [Fact]
    public async Task InProgressShoppingTripAddItemsShouldRemoveFromListAndSetStockHighAtomically()
    {
        var (repo, workspaceId, _, userId) = CreateSeededWorkspace(isPantryEnabled: true, isFinanceEnabled: true, memberCount: 2);
        var listHandler = new ManageShoppingListHandler(repo, new FakeCurrentUser(userId), new FixedClock(Now));
        await listHandler.HandleAsync(new ManageShoppingListCommand(
            Guid.NewGuid(),
            workspaceId,
            "ADD",
            [new ShoppingListItemInput(null, "Leche", "Entera")]));

        var outbox = new CapturingOutboxWriter();
        var tripHandler = new ManageShoppingTripHandler(repo, new FakeCurrentUser(userId), new FixedClock(Now), outbox);

        var started = await tripHandler.HandleAsync(new ManageShoppingTripCommand(
            Guid.NewGuid(),
            workspaceId,
            "START",
            Title: "Compra semanal",
            StoreName: "Mercadona"));

        started.IsSuccess.ShouldBeTrue();
        started.Value.Trip.Status.ShouldBe("IN_PROGRESS");
        started.Value.FinanceEventPublished.ShouldBeFalse();

        var added = await tripHandler.HandleAsync(new ManageShoppingTripCommand(
            Guid.NewGuid(),
            workspaceId,
            "ADD_ITEMS",
            TripId: started.Value.Trip.TripId,
            Items:
            [
                new ShoppingTripItemInput(null, "Leche", 4.20m, "2027-01-10"),
                new ShoppingTripItemInput(null, "Manzanas", 3.10m),
            ]));

        added.IsSuccess.ShouldBeTrue();
        added.Value.Trip.Status.ShouldBe("IN_PROGRESS");
        added.Value.Trip.Items.Count.ShouldBe(2);

        var items = await repo.GetItemsAsync(workspaceId);
        items.Count.ShouldBe(2);
        items.ShouldAllBe(i => i.StockLevel == StockLevel.High && !i.OnShoppingList && i.ShoppingListNote == null);
        outbox.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task CompleteTripShouldAutoSelectSoleMemberWhenFinanceEnabledAndRequirePayerWhenMultipleMembers()
    {
        // 1) Single-member workspace with Finance enabled -> auto-selects sole member
        var (singleRepo, singleWs, soleMemberId, soleUserId) = CreateSeededWorkspace(isPantryEnabled: true, isFinanceEnabled: true, memberCount: 1);
        var singleOutbox = new CapturingOutboxWriter();
        var singleHandler = new ManageShoppingTripHandler(singleRepo, new FakeCurrentUser(soleUserId), new FixedClock(Now), singleOutbox);

        var startSingle = await singleHandler.HandleAsync(new ManageShoppingTripCommand(Guid.NewGuid(), singleWs, "START", StoreName: "Lidl"));
        var completeSingle = await singleHandler.HandleAsync(new ManageShoppingTripCommand(
            Guid.NewGuid(),
            singleWs,
            "COMPLETE",
            TripId: startSingle.Value.Trip.TripId,
            TotalAmount: 32.50m));

        completeSingle.IsSuccess.ShouldBeTrue();
        completeSingle.Value.FinanceEventPublished.ShouldBeTrue();
        completeSingle.Value.Trip.PayerAccount.ShouldBe(soleMemberId.ToString("D"));
        singleOutbox.Events.Count.ShouldBe(1);
        var evt = singleOutbox.Events[0].ShouldBeOfType<ShoppingTripCompletedIntegrationEvent>();
        evt.PayerAccount.ShouldBe(soleMemberId.ToString("D"));
        evt.TotalAmount.ShouldBe(32.50m);

        // 2) Two-member workspace with Finance enabled -> omitted payerAccount returns [PAYER_ACCOUNT_REQUIRED]
        var (multiRepo, multiWs, _, multiUserId) = CreateSeededWorkspace(isPantryEnabled: true, isFinanceEnabled: true, memberCount: 2);
        var multiOutbox = new CapturingOutboxWriter();
        var multiHandler = new ManageShoppingTripHandler(multiRepo, new FakeCurrentUser(multiUserId), new FixedClock(Now), multiOutbox);

        var startMulti = await multiHandler.HandleAsync(new ManageShoppingTripCommand(Guid.NewGuid(), multiWs, "START", StoreName: "Carrefour"));
        var missingPayer = await multiHandler.HandleAsync(new ManageShoppingTripCommand(
            Guid.NewGuid(),
            multiWs,
            "COMPLETE",
            TripId: startMulti.Value.Trip.TripId,
            TotalAmount: 48.00m));

        missingPayer.IsFailure.ShouldBeTrue();
        missingPayer.Error.Code.ShouldBe(PantryErrors.PayerAccountRequired);
        missingPayer.Error.CurrentContext!.ShouldContain("SHARED_POOL");
        multiOutbox.Events.ShouldBeEmpty();

        // Retry with SHARED_POOL succeeds and publishes SHARED_POOL split mode
        var sharedPoolComplete = await multiHandler.HandleAsync(new ManageShoppingTripCommand(
            Guid.NewGuid(),
            multiWs,
            "COMPLETE",
            TripId: startMulti.Value.Trip.TripId,
            TotalAmount: 48.00m,
            PayerAccount: "SHARED_POOL"));

        sharedPoolComplete.IsSuccess.ShouldBeTrue();
        sharedPoolComplete.Value.FinanceEventPublished.ShouldBeTrue();
        var poolEvt = multiOutbox.Events.Single().ShouldBeOfType<ShoppingTripCompletedIntegrationEvent>();
        poolEvt.PayerAccount.ShouldBe("SHARED_POOL");
        poolEvt.Lines.Single().SplitMode.ShouldBe("SHARED_POOL");
    }

    [Fact]
    public async Task CompleteTripWhenFinanceDisabledShouldNotRequireAmountOrPayerAndPublishNoEvent()
    {
        var (repo, workspaceId, _, userId) = CreateSeededWorkspace(isPantryEnabled: true, isFinanceEnabled: false, memberCount: 2);
        var outbox = new CapturingOutboxWriter();
        var handler = new ManageShoppingTripHandler(repo, new FakeCurrentUser(userId), new FixedClock(Now), outbox);

        var start = await handler.HandleAsync(new ManageShoppingTripCommand(Guid.NewGuid(), workspaceId, "START", StoreName: "Frutería"));
        var complete = await handler.HandleAsync(new ManageShoppingTripCommand(
            Guid.NewGuid(),
            workspaceId,
            "COMPLETE",
            TripId: start.Value.Trip.TripId));

        complete.IsSuccess.ShouldBeTrue();
        complete.Value.Trip.Status.ShouldBe("COMPLETED");
        complete.Value.FinanceEventPublished.ShouldBeFalse();
        outbox.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task ModuleDisabledGuardAndOutOfOrderCoreConsumersShouldBeResilient()
    {
        var repo = new InMemoryPantryRepository();
        var clock = new FixedClock(Now);
        var workspaceId = Guid.NewGuid();
        var memberId = Guid.NewGuid();

        var createdConsumer = new WorkspaceCreatedConsumer(repo, clock);
        var toggleConsumer = new ModuleToggledConsumer(repo, clock);

        // Newer ModuleToggled arrives BEFORE older WorkspaceCreated (out-of-order delivery)
        await toggleConsumer.HandleAsync(new ModuleToggledIntegrationEvent(
            Guid.NewGuid(),
            Now.AddSeconds(10),
            workspaceId,
            ModuleNames.Pantry,
            IsEnabled: true));

        await createdConsumer.HandleAsync(new WorkspaceCreatedIntegrationEvent(
            Guid.NewGuid(),
            Now,
            workspaceId,
            "Casa",
            "Europe/Madrid",
            [ModuleNames.Core, ModuleNames.Finance],
            [new InitialMemberSnapshot(memberId, "Ana", "ADMIN", "LINKED", "user-1")]));

        var ws = await repo.GetWorkspaceAsync(workspaceId);
        ws.ShouldNotBeNull();
        ws.IsPantryEnabled.ShouldBeTrue();
        ws.IsFinanceEnabled.ShouldBeTrue();

        // Disable Pantry -> read returns MODULE_DISABLED
        await toggleConsumer.HandleAsync(new ModuleToggledIntegrationEvent(
            Guid.NewGuid(),
            Now.AddSeconds(20),
            workspaceId,
            ModuleNames.Pantry,
            IsEnabled: false));

        var query = new GetPantryInventoryHandler(repo, new FakeCurrentUser("user-1"), clock);
        var denied = await query.HandleAsync(new GetPantryInventoryQuery(workspaceId));
        denied.IsFailure.ShouldBeTrue();
        denied.Error.Code.ShouldBe(PantryErrors.ModuleDisabled);
    }

    private static (InMemoryPantryRepository Repo, Guid WorkspaceId, Guid FirstMemberId, string FirstUserId) CreateSeededWorkspace(
        bool isPantryEnabled,
        bool isFinanceEnabled,
        int memberCount)
    {
        var repo = new InMemoryPantryRepository();
        var workspaceId = Guid.NewGuid();
        repo.AddWorkspace(PantryWorkspaceProjection.Create(workspaceId, isPantryEnabled, isFinanceEnabled, Now, Now));

        var firstMemberId = Guid.NewGuid();
        const string firstUserId = "user-ana";
        repo.AddMember(PantryMemberProjection.Create(firstMemberId, workspaceId, firstUserId, "Ana", "ADMIN", false, Now, Now));

        for (var i = 1; i < memberCount; i++)
        {
            repo.AddMember(PantryMemberProjection.Create(Guid.NewGuid(), workspaceId, $"user-{i + 1}", $"Miembro{i + 1}", "MEMBER", false, Now, Now));
        }

        return (repo, workspaceId, firstMemberId, firstUserId);
    }

    private sealed class FakeCurrentUser(string userId) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public string UserId => userId;
        public string? Email => $"{userId}@example.com";
        public string? DisplayName => userId;
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow => utcNow;
    }

    private sealed class CapturingOutboxWriter : IOutboxWriter
    {
        public List<IIntegrationEvent> Events { get; } = [];
        public void Enqueue(IIntegrationEvent integrationEvent) => Events.Add(integrationEvent);
    }

    private sealed class InMemoryPantryRepository : IPantryRepository
    {
        private readonly Dictionary<Guid, PantryWorkspaceProjection> _workspaces = [];
        private readonly Dictionary<Guid, PantryMemberProjection> _members = [];
        private readonly Dictionary<Guid, HouseholdItem> _items = [];
        private readonly Dictionary<Guid, ShoppingTrip> _trips = [];

        public Task<PantryWorkspaceProjection?> GetWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_workspaces.GetValueOrDefault(workspaceId));

        public void AddWorkspace(PantryWorkspaceProjection workspace) => _workspaces[workspace.WorkspaceId] = workspace;

        public Task<IReadOnlyList<PantryMemberProjection>> GetMembersAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PantryMemberProjection>>(_members.Values.Where(m => m.WorkspaceId == workspaceId).ToList());

        public Task<PantryMemberProjection?> GetMemberByIdAsync(Guid memberId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_members.GetValueOrDefault(memberId));

        public void AddMember(PantryMemberProjection member) => _members[member.Id] = member;

        public Task<IReadOnlyList<HouseholdItem>> GetItemsAsync(Guid workspaceId, bool includeArchived = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<HouseholdItem>>(_items.Values
                .Where(i => i.WorkspaceId == workspaceId && (includeArchived || !i.IsArchived))
                .ToList());

        public Task<HouseholdItem?> GetItemByIdAsync(Guid workspaceId, Guid itemId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.TryGetValue(itemId, out var item) && item.WorkspaceId == workspaceId ? item : null);

        public Task<HouseholdItem?> GetItemByNormalizedNameAsync(Guid workspaceId, string normalizedName, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.Values.FirstOrDefault(i => i.WorkspaceId == workspaceId && i.NormalizedName == normalizedName));

        public void AddItem(HouseholdItem item) => _items[item.Id] = item;

        public Task<IReadOnlyList<ShoppingTrip>> GetTripsAsync(Guid workspaceId, int limit = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ShoppingTrip>>(_trips.Values
                .Where(t => t.WorkspaceId == workspaceId)
                .OrderByDescending(t => t.StartedAtUtc)
                .Take(limit)
                .ToList());

        public Task<ShoppingTrip?> GetTripByIdAsync(Guid workspaceId, Guid tripId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_trips.TryGetValue(tripId, out var trip) && trip.WorkspaceId == workspaceId ? trip : null);

        public void AddTrip(ShoppingTrip trip) => _trips[trip.Id] = trip;

        public Task<TResult> ExecuteInRepeatableReadSnapshotAsync<TResult>(
            Func<CancellationToken, Task<TResult>> action,
            CancellationToken cancellationToken = default) =>
            action(cancellationToken);
    }
}
