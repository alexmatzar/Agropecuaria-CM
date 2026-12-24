using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Xunit;

namespace Agropecuaria.Tests;

[Trait("Category", "Supabase")]
public sealed class CloudDirectoryTests : IDisposable
{
    private readonly PostgresFixture database = new();
    private readonly CloudDirectory directory;
    private readonly Membership owner;
    public CloudDirectoryTests() { directory = database.Directory; owner = database.Bootstrap(); }
    [Fact]
    public void AuthenticatedPrincipalAloneDoesNotGrantAccessToAnotherBusiness()
    {
        Assert.NotNull(directory.Get(owner.TenantId, owner.StoreId, owner.Uid));
        Assert.Null(directory.Get(Guid.NewGuid(), owner.StoreId, owner.Uid));
        Assert.Null(directory.Get(owner.TenantId, Guid.NewGuid(), owner.Uid));
    }
    [Fact]
    public void DiscoveryReturnsOnlyActiveMembershipsForAuthenticatedUid()
    {
        database.Bootstrap("other-owner", "other@example.test");
        var viewer = database.Add(owner, "viewer", "viewer@example.test", "Viewer", "Viewer");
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
        Assert.Throws<OperationConflict>(() => database.Bootstrap("other", "other@example.test", owner.TenantId, owner.StoreId));
    }
    [Fact]
    public void RoleAndStatusArePersistedAndVersionedInAuthority()
    {
        var cashier = database.Add(owner, "cashier", "cashier@example.test", "Cashier", "Cashier");
        var changed = directory.Update(owner, cashier.Id, new("Viewer", false));
        Assert.Equal(2, changed.Version); Assert.False(changed.Active);
        var reopened = new CloudDirectory(database.Open, PostgresFixture.Issuer);
        Assert.Equal("Viewer", reopened.Get(owner.TenantId, owner.StoreId, "cashier")!.Role);
    }
    [Fact]
    public void OnlyActiveAdminsCanGrantVersionedLimitsToIndividualCashiers()
    {
        var first = database.Add(owner, "a", "a@example.test", "Cashier A", "Cashier");
        var second = database.Add(owner, "b", "b@example.test", "Cashier B", "Cashier");
        var manager = database.Add(owner, "boss", "boss@example.test", "Manager", "Admin");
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
        var other = database.Bootstrap("other-owner", "other@example.test");
        Assert.Throws<AccessDenied>(() => directory.Update(owner, other.Id, new("Viewer", false)));
        Assert.True(directory.Get(other.TenantId, other.StoreId, other.Uid)!.Active);
    }
    [Fact]
    public void CashierAndStaleAdminCannotAdministerUsers()
    {
        var cashier = database.Add(owner, "cashier", "cashier@example.test", "Cashier", "Cashier");
        var actor = new CloudAccountActor(cashier.TenantId, cashier.StoreId, cashier.Id, cashier.Uid);
        Assert.Throws<AccessDenied>(() => directory.PrepareUser(actor, new("attacker@example.test", "Attacker", "Admin", "", Guid.NewGuid())));
        var second = database.Add(owner, "second-admin", "second@example.test", "Second", "Admin");
        Assert.Throws<AccessDenied>(() => directory.List(second)); // Must replace the temporary password first.
        directory.SetPasswordChange(owner, second.Id, false);
        directory.Update(owner, owner.Id, new("Viewer", true));
        Assert.Throws<AccessDenied>(() => directory.List(owner));
    }
    [Fact]
    public void ServerOperatorFindsOnlyAnActiveAdministratorOfThatStore()
    {
        database.Add(owner, "cashier", "cashier@example.test", "Cashier", "Cashier");
        var second = database.Add(owner, "second", "Second@example.test", "Second", "Admin", mustChange: false);
        Assert.Equal(second.Id, database.Operator.Administrator(owner.TenantId, owner.StoreId, "second@example.test").Id);
        directory.Update(owner, second.Id, new("Admin", false));
        foreach (var (store, email) in new[] { (owner.StoreId, "second@example.test"), (owner.StoreId, "cashier@example.test"), (Guid.NewGuid(), "owner@example.test") })
            Assert.Throws<RuleViolation>(() => database.Operator.Administrator(owner.TenantId, store, email));
    }
    public void Dispose() => database.Dispose();
}
