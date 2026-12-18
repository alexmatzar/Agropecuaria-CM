using Agropecuaria.Application;
using Agropecuaria.Infrastructure;

namespace Agropecuaria.Tests;

internal static class CashFixture
{
    internal static OperatorIdentity Login(SqlitePosStore store, InstallationIdentity identity, Guid user,
        string role = "Cashier", string? uid = null, string? email = null)
    {
        var now = DateTimeOffset.UtcNow;
        var session = store.BeginCloudSession(new(identity.TenantId, identity.StoreId, uid ?? user.ToString(),
            new(user, email ?? $"{user:N}@example.test", role, role, true, false), 1, now, now.AddHours(1)), "test");
        return store.AuthenticateCloudSession(session.AccessToken)!;
    }
}
