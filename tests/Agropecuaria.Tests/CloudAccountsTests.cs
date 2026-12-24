using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Xunit;

namespace Agropecuaria.Tests;

internal sealed class TestAccountProvider : ICloudAccountProvider
{
    public int Calls { get; private set; }
    public Dictionary<string, string> Accounts { get; } = [];
    public bool LoseFirstResponse { get; set; }
    public Action? AfterCreate { get; set; }
    public Task<string> EnsureAsync(string principal, string email, string password, CancellationToken ct)
    {
        Calls++;
        if (Accounts.Any(a => a.Key != principal && a.Value == email)) throw new CloudAccountConflict();
        Accounts.TryAdd(principal, email);
        var action = AfterCreate; AfterCreate = null; action?.Invoke();
        if (LoseFirstResponse) { LoseFirstResponse = false; throw new CloudUnavailable(); }
        return Task.FromResult("subject-" + principal);
    }
}
[Trait("Category", "Supabase")]
public sealed class CloudAccountsTests : IDisposable
{
    private readonly PostgresFixture database = new();
    private readonly CloudDirectory directory;
    private readonly Membership owner;
    private const string Password = "Temporary cloud account password 123!";
    public CloudAccountsTests() { directory = database.Directory; owner = database.Bootstrap("owner"); }
    private static CloudAccountActor Actor(Membership member) => new(member.TenantId, member.StoreId, member.Id, member.Uid);
    private static CreateUserRequest Request(Guid? operation = null) => new("cashier@example.test", "Cashier", "Cashier", Password, operation ?? Guid.NewGuid());
    [Fact]
    public async Task LostProviderResponseResumesAfterJournalRecreationWithoutDuplicateAccount()
    {
        var provider = new TestAccountProvider { LoseFirstResponse = true }; var request = Request();
        await Assert.ThrowsAsync<CloudUnavailable>(() => new CloudAccountsService(directory, provider).CreateAsync(Actor(owner), request, default));
        Assert.Single(directory.List(owner)); Assert.Single(provider.Accounts);
        Assert.Equal(1, database.Scalar<long>("SELECT COUNT(*) FROM cloud_user_provisioning WHERE state='Pending'"));
        Assert.Equal(1, database.Scalar<long>("SELECT COUNT(*) FROM cloud_identities"));
        var reopened = new CloudDirectory(database.Open, PostgresFixture.Issuer); var service = new CloudAccountsService(reopened, provider);
        var user = await service.CreateAsync(Actor(owner), request, default);
        Assert.Equal(user, await service.CreateAsync(Actor(owner), request with { TemporaryPassword = "Another temporary password 456!" }, default));
        Assert.Equal(2, provider.Calls); Assert.Single(provider.Accounts);
        Assert.Equal(1, database.Scalar<long>("SELECT COUNT(*) FROM cloud_user_provisioning WHERE state='Completed'"));
        Assert.Equal(provider.Accounts.Single().Key, reopened.Principal("subject-" + provider.Accounts.Single().Key));
        var audit = reopened.AccountAudit(owner); Assert.Single(audit, a => a.Action == "UserCreated" && a.SubjectId == user.Id);
        Assert.DoesNotContain(audit, a => a.DetailsJson.Contains(Password, StringComparison.Ordinal));
        var other = database.Bootstrap("other", "other@example.test");
        Assert.DoesNotContain(reopened.AccountAudit(other), a => a.SubjectId == user.Id);
    }
    [Fact]
    public async Task ReusedOperationAndEmailConflictWithoutOverwritingIdentity()
    {
        var provider = new TestAccountProvider(); var service = new CloudAccountsService(directory, provider); var request = Request();
        await service.CreateAsync(Actor(owner), request, default);
        await Assert.ThrowsAsync<OperationConflict>(() => service.CreateAsync(Actor(owner), request with { Role = "Admin" }, default));
        await Assert.ThrowsAsync<OperationConflict>(() => service.CreateAsync(Actor(owner), request with { OperationId = Guid.NewGuid() }, default));
        Assert.Equal(1, provider.Calls);
        Assert.DoesNotContain(Password, database.Scalar<string>("SELECT request_hash || result_json FROM cloud_user_provisioning"));
    }
    [Fact]
    public async Task AdminRevocationDuringProviderCallCannotGrantMembershipAndAnotherAdminCanResume()
    {
        var other = database.Add(owner, "other-admin", "other@example.test", "Other", "Admin");
        directory.SetPasswordChange(owner, other.Id, false); other = directory.Get(other.TenantId, other.StoreId, other.Uid)!;
        var provider = new TestAccountProvider { AfterCreate = () => directory.Update(other, owner.Id, new("Viewer", true)) };
        var service = new CloudAccountsService(directory, provider); var request = Request();
        await Assert.ThrowsAsync<AccessDenied>(() => service.CreateAsync(Actor(owner), request, default));
        Assert.Null(directory.Get(other.TenantId, other.StoreId, provider.Accounts.Single().Key));
        var created = await service.CreateAsync(Actor(other), request, default);
        Assert.True(created.MustChangePassword); Assert.Single(provider.Accounts);
        Assert.Contains(directory.AccountAudit(other), a => a.SubjectId == created.Id && a.ActorUid == other.Uid && a.Action == "UserCreated");
    }
    [Fact]
    public async Task SameOperationAcrossBusinessesCannotAdoptAnotherIdentity()
    {
        var provider = new TestAccountProvider(); var service = new CloudAccountsService(directory, provider); var request = Request();
        await service.CreateAsync(Actor(owner), request, default);
        var other = database.Bootstrap("other", "other@example.test");
        await Assert.ThrowsAsync<OperationConflict>(() => service.CreateAsync(Actor(other), request, default));
        Assert.Single(directory.List(other)); Assert.Single(provider.Accounts);
        Assert.DoesNotContain(directory.AccountAudit(other), e => e.Action == "UserCreated");
        Assert.Contains(directory.AccountAudit(other), e => e.Action == "UserProvisioningConflict");
    }
    public void Dispose() => database.Dispose();
}
