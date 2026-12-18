using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

public sealed class CloudDirectoryTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "agropecuaria-memberships-" + Guid.NewGuid().ToString("N"));
    private readonly CloudDirectory directory;
    private readonly Membership owner;
    public CloudDirectoryTests()
    {
        Directory.CreateDirectory(path);
        directory = new(() => SqliteDatabase.Open(Path.Combine(path, "cloud.db")), false); directory.Initialize();
        owner = directory.Bootstrap(Guid.NewGuid(), Guid.NewGuid(), "firebase-owner", "owner@example.test", "Owner");
    }
    [Fact]
    public void FirebaseUidAloneDoesNotGrantAccessToAnotherBusiness()
    {
        Assert.NotNull(directory.Get(owner.TenantId, owner.StoreId, owner.Uid));
        Assert.Null(directory.Get(Guid.NewGuid(), owner.StoreId, owner.Uid));
        Assert.Null(directory.Get(owner.TenantId, Guid.NewGuid(), owner.Uid));
    }
    [Fact]
    public void DiscoveryReturnsOnlyActiveMembershipsForAuthenticatedUid()
    {
        directory.Bootstrap(Guid.NewGuid(), Guid.NewGuid(), "other-owner", "other@example.test", "Other");
        var viewer = directory.Add(owner, "viewer", "viewer@example.test", "Viewer", "Viewer");
        Assert.Equal(new StoreAccess(owner.TenantId, owner.StoreId, "Admin"), Assert.Single(directory.Discover(owner.Uid)));
        Assert.Single(directory.Discover(viewer.Uid));
        directory.Update(owner, viewer.Id, new("Viewer", false));
        Assert.Empty(directory.Discover(viewer.Uid));
        Assert.Empty(directory.Discover("unknown"));
    }
    [Fact]
    public void LastAdministratorCannotBeDisabledOrDemoted()
    {
        Assert.Throws<OperationConflict>(() => directory.Update(owner, owner.Id, new("Viewer", true)));
        Assert.Throws<OperationConflict>(() => directory.Update(owner, owner.Id, new("Admin", false)));
        Assert.Throws<OperationConflict>(() => directory.Bootstrap(owner.TenantId, owner.StoreId, "other", "other@example.test", "Other"));
    }
    [Fact]
    public void RoleAndStatusArePersistedAndVersionedInAuthority()
    {
        var cashier = directory.Add(owner, "cashier", "cashier@example.test", "Cashier", "Cashier");
        var changed = directory.Update(owner, cashier.Id, new("Viewer", false));
        Assert.Equal(2, changed.Version); Assert.False(changed.Active);
        var reopened = new CloudDirectory(() => SqliteDatabase.Open(Path.Combine(path, "cloud.db")), false);
        Assert.Equal("Viewer", reopened.Get(owner.TenantId, owner.StoreId, "cashier")!.Role);
    }
    [Fact]
    public void OnlyActiveAdminsCanGrantVersionedLimitsToIndividualCashiers()
    {
        var first = directory.Add(owner, "a", "a@example.test", "Cashier A", "Cashier");
        var second = directory.Add(owner, "b", "b@example.test", "Cashier B", "Cashier");
        var manager = directory.Add(owner, "boss", "boss@example.test", "Manager", "Admin");
        directory.SetPasswordChange(owner, manager.Id, false);
        manager = directory.GetById(owner.TenantId, owner.StoreId, manager.Id)!;
        var grant = new UpdateUserRequest("Cashier", true, 725, first.Version);
        Assert.Throws<AccessDenied>(() => directory.Update(first, first.Id, grant));
        Assert.Throws<RuleViolation>(() => directory.Update(owner, first.Id, grant with { ExpectedVersion = null }));
        Assert.Throws<RuleViolation>(() => directory.Update(owner, first.Id, grant with { MaxDiscountBasisPoints = 10001 }));
        Assert.Throws<RuleViolation>(() => directory.Update(owner, first.Id, grant with { MaxDiscountBasisPoints = -1 }));
        Assert.Throws<RuleViolation>(() => directory.Update(owner, first.Id, grant with { Role = "Viewer" }));
        var updated = directory.Update(manager, first.Id, grant);
        Assert.Equal(725, updated.View.MaxDiscountBasisPoints);
        Assert.Equal(0, directory.List(owner).Single(u => u.Id == second.Id).MaxDiscountBasisPoints);
        Assert.Throws<OperationConflict>(() => directory.Update(owner, first.Id, grant with { MaxDiscountBasisPoints = 300 }));
        var log = Assert.Single(directory.AccountAudit(owner), x => x.ActorUid == manager.Uid && x.SubjectId == first.Id);
        Assert.Contains("725", log.DetailsJson);
        var revoked = directory.Update(owner, first.Id, new("Cashier", true, 0, updated.Version));
        Assert.Equal(0, revoked.MaxDiscountBasisPoints);
        directory.Update(manager, first.Id, grant with { ExpectedVersion = revoked.Version });
        directory.Update(owner, first.Id, new("Viewer", true));
        Assert.Equal(0, directory.Update(owner, first.Id, new("Cashier", true)).MaxDiscountBasisPoints);
    }
    [Fact]
    public void MembershipIdFromAnotherTenantCannotBeModified()
    {
        var other = directory.Bootstrap(Guid.NewGuid(), Guid.NewGuid(), "other-owner", "other@example.test", "Other");
        Assert.Throws<AccessDenied>(() => directory.Update(owner, other.Id, new("Viewer", false)));
        Assert.True(directory.Get(other.TenantId, other.StoreId, other.Uid)!.Active);
    }
    [Fact]
    public void CashierAndStaleAdminCannotAdministerUsers()
    {
        var cashier = directory.Add(owner, "cashier", "cashier@example.test", "Cashier", "Cashier");
        Assert.Throws<AccessDenied>(() => directory.Add(cashier, "attacker", "attacker@example.test", "Attacker", "Admin"));
        var second = directory.Add(owner, "second-admin", "second@example.test", "Second", "Admin");
        directory.SetPasswordChange(owner, second.Id, false);
        directory.Update(owner, owner.Id, new("Viewer", true));
        Assert.Throws<AccessDenied>(() => directory.List(owner));
    }
    public void Dispose() => Directory.Delete(path, true);
}
