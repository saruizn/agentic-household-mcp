using BuildingBlocks.Application.Abstractions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Domain;
using Core.Application.Abstractions;
using Core.Application.Features.ReadContext;
using Core.Application.Features.UpdateWorkspaceContext;
using Core.Application.Features.UpsertWorkspaceMembers;
using Core.Domain;
using Shouldly;
using Xunit;

namespace Core.UnitTests;

[Trait("Category", "Unit")]
public sealed class WorkspaceDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CreateWorkspaceShouldAssignCreatorAsLinkedAdminAndAddManagedMembers()
    {
        var result = Workspace.Create(
            name: "Piso Centro",
            timeZone: "Europe/Madrid",
            creatorUserId: "user-ana",
            creatorAlias: "Ana",
            initialModules: ["FINANCE"],
            initialManagedAliases: ["Luis", "Carlos", "  luis  "],
            now: Now);

        result.IsSuccess.ShouldBeTrue();
        var ws = result.Value;
        ws.Name.ShouldBe("Piso Centro");
        ws.Modules.Where(m => m.IsEnabled).Select(m => m.ModuleName).ShouldContain("CORE");
        ws.Modules.Where(m => m.IsEnabled).Select(m => m.ModuleName).ShouldContain("FINANCE");
        ws.Members.Count.ShouldBe(3);

        var creator = ws.FindMemberByUserId("user-ana");
        creator.ShouldNotBeNull();
        creator.Role.ShouldBe(MemberRole.Admin);
        creator.Status.ShouldBe(MemberStatus.Linked);

        var luis = ws.FindMemberByAlias("LUÍS");
        luis.ShouldNotBeNull();
        luis.Status.ShouldBe(MemberStatus.Managed);
        luis.UserId.ShouldBeNull();
    }

    [Fact]
    public void CreateWorkspaceShouldRejectEmptyNameOrUnauthenticatedCreator()
    {
        var emptyName = Workspace.Create("  ", "UTC", "user-1", "Ana", null, null, Now);
        emptyName.IsFailure.ShouldBeTrue();
        emptyName.Error.Code.ShouldBe("VALIDATION_ERROR");

        var noUser = Workspace.Create("Casa", "UTC", "", "Ana", null, null, Now);
        noUser.IsFailure.ShouldBeTrue();
        noUser.Error.Code.ShouldBe("UNAUTHORIZED");
    }

    [Fact]
    public void UpsertManagedMemberShouldBeIdempotentByNormalizedAliasAndRejectArchivedAlias()
    {
        var ws = Workspace.Create("Viaje", "UTC", "user-1", "Ana", null, ["Carlos"], Now).Value;

        var first = ws.UpsertManagedMember("  cárlos  ", MemberRole.Admin, Now);
        first.IsSuccess.ShouldBeTrue();
        first.Value.WasCreated.ShouldBeFalse();
        first.Value.Member.Role.ShouldBe(MemberRole.Admin);
        ws.Members.Count.ShouldBe(2);

        ws.ArchiveOrRemoveMember(first.Value.Member.Id, hasHistoricalActivity: true, Now).IsSuccess.ShouldBeTrue();
        var archivedAttempt = ws.UpsertManagedMember("Carlos", MemberRole.Member, Now);
        archivedAttempt.IsFailure.ShouldBeTrue();
        archivedAttempt.Error.Code.ShouldBe("MEMBER_ARCHIVED");
    }

    [Fact]
    public void GenerateAndClaimInviteShouldCoverHappyPathExpirationDuplicateUserAndAlreadyClaimed()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", null, ["Luis", "Carlos"], Now).Value;
        var ana = ws.FindMemberByUserId("user-ana")!;
        var luis = ws.FindMemberByAlias("Luis")!;
        var carlos = ws.FindMemberByAlias("Carlos")!;

        // Cannot generate invite for already linked member
        var linkedInvite = ws.GenerateInvite(ana.Id, ana.Id, "LINK-0001", Now, TimeSpan.FromHours(1));
        linkedInvite.IsFailure.ShouldBeTrue();
        linkedInvite.Error.Code.ShouldBe("MEMBER_ALREADY_LINKED");

        // Expired invite fails
        ws.GenerateInvite(carlos.Id, ana.Id, "EXP1-0001", Now, TimeSpan.FromHours(1)).IsSuccess.ShouldBeTrue();
        var expiredClaim = ws.ClaimInvite("EXP1-0001", "user-carlos", Now.AddHours(2));
        expiredClaim.IsFailure.ShouldBeTrue();
        expiredClaim.Error.Code.ShouldBe("INVITE_EXPIRED");

        // Valid invite claim
        var inviteResult = ws.GenerateInvite(luis.Id, ana.Id, "ABCD-1234", Now, TimeSpan.FromHours(24));
        inviteResult.IsSuccess.ShouldBeTrue();

        // User already linked in workspace cannot claim another member
        var duplicateUserClaim = ws.ClaimInvite("ABCD-1234", "user-ana", Now.AddMinutes(5));
        duplicateUserClaim.IsFailure.ShouldBeTrue();
        duplicateUserClaim.Error.Code.ShouldBe("USER_ALREADY_LINKED_IN_WORKSPACE");

        var claimResult = ws.ClaimInvite("abcd-1234", "user-luis", Now.AddHours(1));
        claimResult.IsSuccess.ShouldBeTrue();
        claimResult.Value.Id.ShouldBe(luis.Id);
        claimResult.Value.Status.ShouldBe(MemberStatus.Linked);
        claimResult.Value.UserId.ShouldBe("user-luis");

        var secondClaim = ws.ClaimInvite("ABCD-1234", "user-other", Now.AddHours(2));
        secondClaim.IsFailure.ShouldBeTrue();
        secondClaim.Error.Code.ShouldBe("INVITE_ALREADY_CLAIMED");

        var missingCode = ws.ClaimInvite("NOPE-9999", "user-other", Now.AddHours(2));
        missingCode.IsFailure.ShouldBeTrue();
        missingCode.Error.Code.ShouldBe("INVITE_NOT_FOUND");
    }

    [Fact]
    public void ArchiveOrRemoveMemberShouldProtectLastAdminAndRespectHistory()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", null, ["Luis", "Carlos"], Now).Value;
        var ana = ws.FindMemberByUserId("user-ana")!;
        var luis = ws.FindMemberByAlias("Luis")!;
        var carlos = ws.FindMemberByAlias("Carlos")!;

        var archiveLastAdmin = ws.ArchiveOrRemoveMember(ana.Id, hasHistoricalActivity: true, Now);
        archiveLastAdmin.IsFailure.ShouldBeTrue();
        archiveLastAdmin.Error.Code.ShouldBe("LAST_ADMIN_PROTECTED");

        var hardDelete = ws.ArchiveOrRemoveMember(luis.Id, hasHistoricalActivity: false, Now);
        hardDelete.IsSuccess.ShouldBeTrue();
        hardDelete.Value.HardDeleted.ShouldBeTrue();
        ws.FindMemberById(luis.Id).ShouldBeNull();

        var softArchive = ws.ArchiveOrRemoveMember(carlos.Id, hasHistoricalActivity: true, Now);
        softArchive.IsSuccess.ShouldBeTrue();
        softArchive.Value.HardDeleted.ShouldBeFalse();
        softArchive.Value.Member.Status.ShouldBe(MemberStatus.Archived);
    }

    [Fact]
    public void SetModuleEnabledAndSharedNotesShouldEnforceInvariants()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", ["FINANCE"], ["Luis"], Now).Value;
        var luis = ws.FindMemberByAlias("Luis")!;

        var disableCore = ws.SetModuleEnabled("CORE", false, Now);
        disableCore.IsFailure.ShouldBeTrue();
        disableCore.Error.Code.ShouldBe("CORE_MODULE_CANNOT_BE_DISABLED");

        var disableFinance = ws.SetModuleEnabled("FINANCE", false, Now);
        disableFinance.IsSuccess.ShouldBeTrue();
        ws.Modules.Single(m => m.ModuleName == "FINANCE").IsEnabled.ShouldBeFalse();

        var wsNote = ws.AddNote("Basura los martes y jueves", null, "user-ana", Now);
        wsNote.IsSuccess.ShouldBeTrue();

        var memberNote = ws.AddNote("Luis es intolerante a la lactosa", luis.Id, "user-ana", Now);
        memberNote.IsSuccess.ShouldBeTrue();

        var badMemberNote = ws.AddNote("Nota", Guid.NewGuid(), "user-ana", Now);
        badMemberNote.IsFailure.ShouldBeTrue();
        badMemberNote.Error.Code.ShouldBe("MEMBER_NOT_FOUND");

        ws.RemoveNote(wsNote.Value.Id).IsSuccess.ShouldBeTrue();
        ws.RemoveNote(Guid.NewGuid()).IsFailure.ShouldBeTrue();
        ws.Notes.Count.ShouldBe(1);
    }

    [Fact]
    public void UnlinkUserAndChangeRoleShouldProtectLastLinkedAdmin()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", null, ["Luis"], Now).Value;
        var ana = ws.FindMemberByUserId("user-ana")!;
        var luis = ws.FindMemberByAlias("Luis")!;

        ws.GenerateInvite(luis.Id, ana.Id, "CODE-9999", Now, TimeSpan.FromHours(12)).IsSuccess.ShouldBeTrue();
        ws.ClaimInvite("CODE-9999", "user-luis", Now.AddMinutes(5)).IsSuccess.ShouldBeTrue();

        var unlinkOnlyAdmin = ws.UnlinkUser(ana.Id);
        unlinkOnlyAdmin.IsFailure.ShouldBeTrue();
        unlinkOnlyAdmin.Error.Code.ShouldBe("LAST_LINKED_ADMIN_PROTECTED");

        var demoteOnlyAdmin = ws.ChangeMemberRole(ana.Id, MemberRole.Member);
        demoteOnlyAdmin.IsFailure.ShouldBeTrue();
        demoteOnlyAdmin.Error.Code.ShouldBe("LAST_ADMIN_PROTECTED");

        ws.ChangeMemberRole(luis.Id, MemberRole.Admin).IsSuccess.ShouldBeTrue();
        var unlinkAna = ws.UnlinkUser(ana.Id);
        unlinkAna.IsSuccess.ShouldBeTrue();
        unlinkAna.Value.Status.ShouldBe(MemberStatus.Managed);
        unlinkAna.Value.UserId.ShouldBeNull();
    }

    [Fact]
    public async Task ApplicationHandlersShouldEnforceRbacAndActorIsolation()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", ["FINANCE"], ["Luis"], Now).Value;
        var ana = ws.FindMemberByUserId("user-ana")!;
        var luis = ws.FindMemberByAlias("Luis")!;
        ws.GenerateInvite(luis.Id, ana.Id, "LUIS-1234", Now, TimeSpan.FromHours(12)).IsSuccess.ShouldBeTrue();
        ws.ClaimInvite("LUIS-1234", "user-luis", Now.AddMinutes(1)).IsSuccess.ShouldBeTrue();

        var repo = new InMemoryWorkspaceRepository(ws);
        var outbox = new FakeOutboxWriter();
        var clock = new FixedClock(Now);

        // Non-admin (Luis) cannot toggle modules or archive members
        var luisUser = new StaticCurrentUser("user-luis");
        var toggleHandler = new UpdateWorkspaceContextHandler(repo, luisUser, clock, outbox);
        var toggleResult = await toggleHandler.HandleAsync(new UpdateWorkspaceContextCommand(
            Guid.NewGuid(),
            ws.Id,
            ModuleToggles: [new ModuleToggleItem("FINANCE", false)]));
        toggleResult.IsFailure.ShouldBeTrue();
        toggleResult.Error.Code.ShouldBe("FORBIDDEN");

        var memberHandler = new UpsertWorkspaceMembersHandler(repo, luisUser, clock, outbox);
        var archiveResult = await memberHandler.HandleAsync(new UpsertWorkspaceMembersCommand(
            Guid.NewGuid(),
            ws.Id,
            [new MemberOperationItem(MemberOperationActions.Archive, MemberId: ana.Id)]));
        archiveResult.IsFailure.ShouldBeTrue();
        archiveResult.Error.Code.ShouldBe("FORBIDDEN");

        // Outsider cannot read workspace detail
        var detailHandler = new GetWorkspaceDetailHandler(repo, new StaticCurrentUser("user-stranger"));
        var detailResult = await detailHandler.HandleAsync(new GetWorkspaceDetailQuery(ws.Id));
        detailResult.IsFailure.ShouldBeTrue();
        detailResult.Error.Code.ShouldBe("FORBIDDEN");
    }

    [Fact]
    public async Task NonAdminMemberCannotDemoteAdminViaAddOrUpdate()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", ["FINANCE"], ["Luis", "Carlos"], Now).Value;
        var ana = ws.FindMemberByUserId("user-ana")!;
        var luis = ws.FindMemberByAlias("Luis")!;
        var carlos = ws.FindMemberByAlias("Carlos")!;

        ws.GenerateInvite(luis.Id, ana.Id, "LUIS-1234", Now, TimeSpan.FromHours(12)).IsSuccess.ShouldBeTrue();
        ws.ClaimInvite("LUIS-1234", "user-luis", Now.AddMinutes(1)).IsSuccess.ShouldBeTrue();
        ws.ChangeMemberRole(luis.Id, MemberRole.Admin).IsSuccess.ShouldBeTrue();

        ws.GenerateInvite(carlos.Id, ana.Id, "CARL-1234", Now, TimeSpan.FromHours(12)).IsSuccess.ShouldBeTrue();
        ws.ClaimInvite("CARL-1234", "user-carlos", Now.AddMinutes(2)).IsSuccess.ShouldBeTrue();

        var repo = new InMemoryWorkspaceRepository(ws);
        var outbox = new FakeOutboxWriter();
        var clock = new FixedClock(Now);
        var memberHandler = new UpsertWorkspaceMembersHandler(repo, new StaticCurrentUser("user-carlos"), clock, outbox);

        // Even with 2 active admins, a non-admin MEMBER cannot demote Ana via ADD_OR_UPDATE
        var demoteAttempt = await memberHandler.HandleAsync(new UpsertWorkspaceMembersCommand(
            Guid.NewGuid(),
            ws.Id,
            [new MemberOperationItem(MemberOperationActions.AddOrUpdate, Alias: "Ana", Role: "MEMBER")]));

        demoteAttempt.IsFailure.ShouldBeTrue();
        demoteAttempt.Error.Code.ShouldBe("FORBIDDEN");
        ws.FindMemberById(ana.Id)!.Role.ShouldBe(MemberRole.Admin);
    }

    [Fact]
    public void CannotDemoteLastLinkedAdminEvenWhenManagedAdminExists()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", ["FINANCE"], ["Luis"], Now).Value;
        var ana = ws.FindMemberByUserId("user-ana")!;
        var luis = ws.FindMemberByAlias("Luis")!;

        // Promote MANAGED Luis to Admin, leaving Ana as sole LINKED Admin.
        ws.ChangeMemberRole(luis.Id, MemberRole.Admin).IsSuccess.ShouldBeTrue();

        var demoteResult = ws.ChangeMemberRole(ana.Id, MemberRole.Member);
        demoteResult.IsFailure.ShouldBeTrue();
        demoteResult.Error.Code.ShouldBe("LAST_LINKED_ADMIN_PROTECTED");
        ws.FindMemberById(ana.Id)!.Role.ShouldBe(MemberRole.Admin);
    }

    [Fact]
    public async Task NumericRoleValuesAreRejectedByUpsertWorkspaceMembers()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", ["FINANCE"], [], Now).Value;
        var ana = ws.FindMemberByUserId("user-ana")!;
        var repo = new InMemoryWorkspaceRepository(ws);
        var handler = new UpsertWorkspaceMembersHandler(repo, new StaticCurrentUser("user-ana"), new FixedClock(Now), new FakeOutboxWriter());

        var result = await handler.HandleAsync(new UpsertWorkspaceMembersCommand(
            Guid.NewGuid(),
            ws.Id,
            [new MemberOperationItem(MemberOperationActions.ChangeRole, MemberId: ana.Id, Role: "2")]));

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("VALIDATION_ERROR");
        ws.FindMemberById(ana.Id)!.Role.ShouldBe(MemberRole.Admin);
    }

    [Fact]
    public void UnlinkUserRevokesPriorUnclaimedInvites()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", ["FINANCE"], ["Luis"], Now).Value;
        var ana = ws.FindMemberByUserId("user-ana")!;
        var luis = ws.FindMemberByAlias("Luis")!;

        ws.GenerateInvite(luis.Id, ana.Id, "OLD-INVITE", Now, TimeSpan.FromHours(24)).IsSuccess.ShouldBeTrue();
        ws.GenerateInvite(luis.Id, ana.Id, "USED-INVITE", Now, TimeSpan.FromHours(24)).IsSuccess.ShouldBeTrue();
        ws.ClaimInvite("USED-INVITE", "user-luis", Now.AddMinutes(5)).IsSuccess.ShouldBeTrue();

        ws.UnlinkUser(luis.Id).IsSuccess.ShouldBeTrue();

        var replay = ws.ClaimInvite("OLD-INVITE", "user-attacker", Now.AddMinutes(10));
        replay.IsFailure.ShouldBeTrue();
        replay.Error.Code.ShouldBe("INVITE_EXPIRED");
    }

    [Fact]
    public async Task GetMyContextAndWorkspaceDetailShouldExposeAvailableModules()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", ["FINANCE"], [], Now).Value;
        var repo = new InMemoryWorkspaceRepository(ws);
        var anaUser = new StaticCurrentUser("user-ana");

        var myContext = await new GetMyContextHandler(repo, anaUser).HandleAsync(new GetMyContextQuery());
        myContext.IsSuccess.ShouldBeTrue();
        myContext.Value.AvailableModules.Select(m => m.Name).ShouldBe(["CORE", "FINANCE", "PANTRY"]);
        myContext.Value.AvailableModules.Single(m => m.Name == "CORE").IsAlwaysEnabled.ShouldBeTrue();
        myContext.Value.AvailableModules.Single(m => m.Name == "FINANCE").IsAlwaysEnabled.ShouldBeFalse();

        var detail = await new GetWorkspaceDetailHandler(repo, anaUser).HandleAsync(new GetWorkspaceDetailQuery(ws.Id));
        detail.IsSuccess.ShouldBeTrue();
        detail.Value.AvailableModules.Select(m => m.Name).ShouldBe(["CORE", "FINANCE", "PANTRY"]);
        detail.Value.EnabledModules.ShouldBe(["CORE", "FINANCE"]);
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class StaticCurrentUser(string userId) : ICurrentUser
    {
        public bool IsAuthenticated => !string.IsNullOrWhiteSpace(userId);
        public string UserId => userId;
        public string? Email => null;
        public string? DisplayName => null;
    }

    private sealed class FakeOutboxWriter : IOutboxWriter
    {
        public List<IIntegrationEvent> Events { get; } = [];
        public void Enqueue(IIntegrationEvent integrationEvent) => Events.Add(integrationEvent);
    }

    private sealed class InMemoryWorkspaceRepository(Workspace workspace) : IWorkspaceRepository
    {
        public Task<Workspace?> GetByIdAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(workspace.Id == workspaceId ? workspace : null);

        public Task<Workspace?> GetByInviteCodeAsync(string inviteCode, CancellationToken cancellationToken = default) =>
            Task.FromResult<Workspace?>(workspace);

        public Task<IReadOnlyList<Workspace>> GetByUserIdAsync(string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Workspace>>(workspace.FindMemberByUserId(userId) is not null ? [workspace] : []);

        public void Add(Workspace ws)
        {
        }

        public Task<bool> WorkspaceHasHistoricalActivityAsync(Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task MarkWorkspaceActivityAsync(Guid workspaceId, string sourceModule, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
