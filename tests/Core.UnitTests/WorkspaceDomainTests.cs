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
    public void UpsertManagedMemberShouldBeIdempotentByNormalizedAlias()
    {
        var ws = Workspace.Create("Viaje", "UTC", "user-1", "Ana", null, ["Carlos"], Now).Value;

        var first = ws.UpsertManagedMember("  cárlos  ", MemberRole.Admin, Now);
        first.IsSuccess.ShouldBeTrue();
        first.Value.WasCreated.ShouldBeFalse();
        first.Value.Member.Role.ShouldBe(MemberRole.Admin);
        ws.Members.Count.ShouldBe(2);
    }

    [Fact]
    public void GenerateAndClaimInviteShouldTransitionManagedToLinked()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", null, ["Luis"], Now).Value;
        var ana = ws.FindMemberByUserId("user-ana")!;
        var luis = ws.FindMemberByAlias("Luis")!;

        var inviteResult = ws.GenerateInvite(luis.Id, ana.Id, "ABCD-1234", Now, TimeSpan.FromHours(24));
        inviteResult.IsSuccess.ShouldBeTrue();

        var claimResult = ws.ClaimInvite("abcd-1234", "user-luis", Now.AddHours(1));
        claimResult.IsSuccess.ShouldBeTrue();
        claimResult.Value.Id.ShouldBe(luis.Id);
        claimResult.Value.Status.ShouldBe(MemberStatus.Linked);
        claimResult.Value.UserId.ShouldBe("user-luis");

        var secondClaim = ws.ClaimInvite("ABCD-1234", "user-other", Now.AddHours(2));
        secondClaim.IsFailure.ShouldBeTrue();
        secondClaim.Error.Code.ShouldBe("INVITE_ALREADY_CLAIMED");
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
    public void SetModuleEnabledShouldForbidDisablingCoreModule()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", ["FINANCE"], null, Now).Value;

        var disableCore = ws.SetModuleEnabled("CORE", false, Now);
        disableCore.IsFailure.ShouldBeTrue();
        disableCore.Error.Code.ShouldBe("CORE_MODULE_CANNOT_BE_DISABLED");

        var disableFinance = ws.SetModuleEnabled("FINANCE", false, Now);
        disableFinance.IsSuccess.ShouldBeTrue();
        ws.Modules.Single(m => m.ModuleName == "FINANCE").IsEnabled.ShouldBeFalse();
    }

    [Fact]
    public void UnlinkUserShouldTransitionLinkedToManagedWhenAnotherLinkedAdminExists()
    {
        var ws = Workspace.Create("Piso", "UTC", "user-ana", "Ana", null, ["Luis"], Now).Value;
        var ana = ws.FindMemberByUserId("user-ana")!;
        var luis = ws.FindMemberByAlias("Luis")!;

        ws.GenerateInvite(luis.Id, ana.Id, "CODE-9999", Now, TimeSpan.FromHours(12)).IsSuccess.ShouldBeTrue();
        ws.ClaimInvite("CODE-9999", "user-luis", Now.AddMinutes(5)).IsSuccess.ShouldBeTrue();

        var unlinkOnlyAdmin = ws.UnlinkUser(ana.Id);
        unlinkOnlyAdmin.IsFailure.ShouldBeTrue();
        unlinkOnlyAdmin.Error.Code.ShouldBe("LAST_LINKED_ADMIN_PROTECTED");

        ws.ChangeMemberRole(luis.Id, MemberRole.Admin).IsSuccess.ShouldBeTrue();
        var unlinkAna = ws.UnlinkUser(ana.Id);
        unlinkAna.IsSuccess.ShouldBeTrue();
        unlinkAna.Value.Status.ShouldBe(MemberStatus.Managed);
        unlinkAna.Value.UserId.ShouldBeNull();
    }
}
