using System.Security.Cryptography;
using System.Text;
using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Npgsql;
using Xunit;

namespace Agropecuaria.Tests;

// Two independent businesses with real events. Queries here skip the application on purpose:
// they show what PostgreSQL itself refuses when the API forgets a WHERE clause.
[Trait("Category", "Supabase")]
public sealed class IsolationTests : IDisposable
{
    private const string Denied = PostgresErrorCodes.InsufficientPrivilege;
    private readonly PostgresFixture database = new();
    private readonly string path = Path.Combine(Path.GetTempPath(), "agro-isolation-" + Guid.NewGuid().ToString("N"));
    private readonly CloudReplication cloud;
    public IsolationTests() => cloud = new(database.Open);

    private (Membership Owner, DeviceIdentity Device) Business(string name, Guid? tenant = null)
    {
        var owner = database.Bootstrap(name + "-owner", name + "@example.test", tenant);
        var identity = new InstallationIdentity(owner.TenantId, owner.StoreId, Guid.NewGuid(), "GTQ");
        var local = new SqlitePosStore(Path.Combine(path, name + ".db"), identity, RandomNumberGenerator.GetBytes(32)); local.Initialize();
        var registered = cloud.Register(owner, new(identity.DeviceId, true, false, false, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        var device = cloud.Authenticate(owner.TenantId, owner.StoreId, registered.DeviceId, registered.Secret)!;
        var admin = CashFixture.Login(local, identity, owner.Id, "Admin", owner.Uid, owner.Email);
        var product = local.CreateProduct(new(Guid.NewGuid(), Guid.NewGuid(), "Concentrado " + name, "Weight", "Quintal", 5, [new("Pound", 500)]));
        local.ChangeImage(product.Id, Guid.NewGuid(), ImageCodec.Compress(ProductImageTests.Sample(), "image/png"), admin);
        var shift = local.OpenShift(new(Guid.NewGuid(), 0), admin);
        var sale = local.CompleteSale(new(Guid.NewGuid(), [new(product.Id, "Pound", 18)], shift.OperationId, new(9000)), admin);
        local.AdjustSale(sale.SaleId, new(Guid.NewGuid(), shift.OperationId, 2, "Sobrante", new(500), [new(1, "Pound", 1, true)]), admin, false);
        local.RecordInventory(new(Guid.NewGuid(), "Purchase", [new(product.Id, "Arroba", 2, 13500)], "Finca", "A-1"), admin);
        foreach (var item in local.ReadPending(100)) cloud.Accept(device, item);
        return (owner, device);
    }
    private List<string> Tables(string extra = "")
    {
        using var connection = database.OpenOwner();
        using var command = new NpgsqlCommand("SELECT table_name FROM information_schema.columns WHERE table_schema=current_schema() AND column_name='tenant_id' " + extra + " ORDER BY 1", connection);
        using var reader = command.ExecuteReader(); var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }
    private static NpgsqlTransaction Scope(NpgsqlConnection connection, Membership member)
    {
        var transaction = connection.BeginTransaction();
        Run<object>(connection, $"SELECT set_config('app.tenant_id','{member.TenantId}',true),set_config('app.store_id','{member.StoreId}',true)");
        return transaction;
    }
    private static T? Run<T>(NpgsqlConnection connection, string sql)
    { using var command = new NpgsqlCommand(sql, connection); return command.ExecuteScalar() is T value ? value : default; }

    [Fact]
    public void PostgresHidesEveryTableOfAnotherBusinessAndOfAnotherStore()
    {
        var first = Business("one"); var second = Business("two"); var sibling = Business("three", first.Owner.TenantId);
        var tables = Tables(); var populated = 0;
        Assert.True(tables.Count >= 17, string.Join(",", tables));
        using var connection = database.Open();
        foreach (var other in new[] { second.Owner, sibling.Owner })
            using (Scope(connection, first.Owner))
                foreach (var table in tables)
                {
                    var own = Run<long>(connection, $"SELECT count(*) FROM {table}");
                    Assert.Equal(database.Scalar<long>($"SELECT count(*) FROM {table} WHERE tenant_id='{first.Owner.TenantId}' AND store_id='{first.Owner.StoreId}'"), own);
                    Assert.Equal(0, Run<long>(connection, $"SELECT count(*) FROM {table} WHERE store_id='{other.StoreId}'"));
                    if (own > 0 && other == second.Owner) populated++;
                }
        Assert.True(populated >= 14, $"Solo {populated} tablas con datos; la prueba perdió cobertura.");
    }

    [Fact]
    public void ScopeOfOneStoreCannotChangeOrInsertRowsOfAnother()
    {
        var first = Business("one"); var second = Business("two");
        using var connection = database.Open();
        using (Scope(connection, first.Owner))
        {
            using var command = new NpgsqlCommand($"UPDATE cloud_products SET stock_base=0 WHERE store_id='{second.Owner.StoreId}'", connection);
            Assert.Equal(0, command.ExecuteNonQuery());
            command.CommandText = $"UPDATE cloud_memberships SET role='Viewer' WHERE store_id='{second.Owner.StoreId}'"; Assert.Equal(0, command.ExecuteNonQuery());
            command.CommandText = $"DELETE FROM cloud_product_images WHERE store_id='{second.Owner.StoreId}'"; Assert.Equal(0, command.ExecuteNonQuery());
        }
        foreach (var sql in new[]
        {
            $"INSERT INTO cloud_memberships(tenant_id,store_id,operator_id,uid,email,display_name,role,active,must_change,version) VALUES('{second.Owner.TenantId}','{second.Owner.StoreId}','{Guid.NewGuid()}','{first.Owner.Uid}','x@example.test','X','Admin',1,0,1)",
$"INSERT INTO cloud_account_audit(tenant_id,store_id,actor_uid,action,recorded_at,details_json) VALUES('{second.Owner.TenantId}','{second.Owner.StoreId}','x','Forged','x','{{}}')",
            $"INSERT INTO cloud_replication(tenant_id,store_id,head_cursor) VALUES('{second.Owner.TenantId}','{Guid.NewGuid()}',0)"
        })
            using (Scope(connection, first.Owner))
                Assert.Equal(Denied, Assert.Throws<PostgresException>(() => Run<object>(connection, sql)).SqlState);
        Assert.Throws<AccessDenied>(() => cloud.Pull(first.Device with { StoreId = second.Device.StoreId, TenantId = second.Device.TenantId }, 0, 100));
        Assert.Throws<AccessDenied>(() => cloud.Pull(first.Device with { StoreId = second.Device.StoreId }, 0, 100));
        Assert.Throws<AccessDenied>(() => cloud.Revoke(first.Owner with { TenantId = second.Owner.TenantId, StoreId = second.Owner.StoreId }, second.Device.DeviceId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReusedPooledConnectionStartsWithoutThePreviousScope(bool commit)
    {
        var first = Business("one").Owner; Business("two");
        var tables = Tables();
        using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = true, MaxPoolSize = 1 });
        int backend;
        using (var connection = source.OpenConnection())
        {
            backend = connection.ProcessID;
            using var transaction = Scope(connection, first);
            Assert.True(Run<long>(connection, "SELECT count(*) FROM cloud_sales") > 0);
            if (commit) transaction.Commit(); else transaction.Rollback();
        }
        using var reused = source.OpenConnection();
        Assert.Equal(backend, reused.ProcessID); // The same physical connection, not a clean one.
        foreach (var table in tables) Assert.Equal(0, Run<long>(reused, $"SELECT count(*) FROM {table}"));
        Assert.Equal(0, Run<long>(reused, "SELECT count(*) FROM cloud_identities"));
        // The application on the same physical connection sees only what each call scopes.
        var pooled = new CloudDirectory(source.OpenConnection, PostgresFixture.Issuer);
        reused.Dispose();
        Assert.Single(pooled.Discover("one-owner")); Assert.Single(pooled.Discover("two-owner")); Assert.Empty(pooled.Discover("nobody"));
    }

    [Fact]
    public void EveryTableHasRowSecurityAndRuntimeRoleCannotRemoveIt()
    {
        Assert.Equal(0, database.Scalar<long>("SELECT count(*) FROM pg_class WHERE relnamespace=current_schema()::regnamespace AND relkind IN ('r','p') AND NOT relrowsecurity"));
        Assert.Equal(0, database.Scalar<long>("SELECT count(*) FROM pg_class WHERE relnamespace=current_schema()::regnamespace AND relkind IN ('v','m')"));
        Assert.Equal(0, database.Scalar<long>("""
            SELECT count(*) FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) a
            WHERE c.relnamespace=current_schema()::regnamespace AND a.grantee NOT IN (c.relowner,'pos_app'::regrole)
            """));
        var owner = Business("one").Owner;
        foreach (var sql in new[]
        {
            "ALTER TABLE cloud_sales DISABLE ROW LEVEL SECURITY", "DROP POLICY store_scope ON cloud_sales", "CREATE TABLE stolen(id int)",
            "SET ROLE pos_owner", "SET ROLE postgres", "ALTER ROLE pos_app BYPASSRLS", "TRUNCATE cloud_events",
            "DELETE FROM cloud_events", "UPDATE cloud_events SET envelope_json='{}'", "UPDATE cloud_sales SET total_minor=0", "DELETE FROM cloud_sales",
            "UPDATE cloud_account_audit SET details_json='{}'", "DELETE FROM cloud_account_audit", "DELETE FROM cloud_device_audit", "DELETE FROM cloud_memberships",
            "UPDATE cloud_memberships SET uid='other'", "UPDATE cloud_memberships SET tenant_id='x'", "UPDATE cloud_identities SET principal='x'",
            "INSERT INTO cloud_stores VALUES('x','y')", "UPDATE cloud_schema_migrations SET sha256='x'",
            "SELECT * FROM auth.users", "SELECT * FROM storage.objects", "SELECT * FROM vault.secrets", "SELECT pg_read_file('/etc/passwd')"
        })
        {
            using var connection = database.Open(); using var transaction = Scope(connection, owner);
            var error = Assert.Throws<PostgresException>(() => Run<object>(connection, sql));
            Assert.True(error.SqlState is Denied or PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName, $"{sql}: {error.SqlState}");
        }
        using var strict = database.Open(); Run<object>(strict, "SET row_security=off");
        Assert.Equal(Denied, Assert.Throws<PostgresException>(() => Run<long>(strict, "SELECT count(*) FROM cloud_sales")).SqlState);
        using var privileged = database.OpenOwner();
        Assert.Throws<InvalidOperationException>(() => CloudSchema.Verify(privileged));
    }

    [Fact]
    public void OnePersonKeepsDifferentPermissionsInSeveralStoresAndBusinesses()
    {
        var first = Business("one").Owner; var second = Business("two").Owner; var sibling = Business("three", first.TenantId).Owner;
        var admin = database.Add(first, "shared", "shared@example.test", "Shared", "Admin", mustChange: false);
        database.Add(second, "shared", "shared@example.test", "Shared", "Viewer", mustChange: false);
        database.Add(sibling, "shared", "shared@example.test", "Shared", "Cashier", mustChange: false);
        var directory = database.Directory;
        Assert.Equal(["Admin", "Cashier", "Viewer"], directory.Discover("shared").Select(s => s.Role).Order());
        Assert.Equal(3, directory.MembershipCount("shared"));
        // The Admin role of one store gives nothing in the other two.
        foreach (var target in new[] { second, sibling })
        {
            var member = directory.Get(target.TenantId, target.StoreId, "shared")!;
            Assert.Throws<AccessDenied>(() => directory.List(member));
            Assert.Throws<AccessDenied>(() => directory.Update(member, target.Id, new("Viewer", false)));
            Assert.Throws<AccessDenied>(() => directory.List(admin with { TenantId = target.TenantId, StoreId = target.StoreId }));
            Assert.Throws<AccessDenied>(() => directory.Update(admin, target.Id, new("Viewer", false)));
            Assert.Throws<AccessDenied>(() => cloud.Register(member, new(Guid.NewGuid(), false, false, false, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))));
        }
        directory.Update(first, admin.Id, new("Viewer", false));
        Assert.Equal(2, directory.Discover("shared").Count);
        Assert.Equal(2, directory.List(first).Count);
    }

    [Fact]
    public void IdentityIsLinkedOnlyToAReservedPrincipalAndNeverReassigned()
    {
        var first = Business("one").Owner; var second = Business("two").Owner;
        using (var connection = database.Open())
            foreach (var principal in new[] { "two-owner", "one-owner", "invented" })
                using (Scope(connection, first))
                    Assert.Equal(Denied, Assert.Throws<PostgresException>(() => Run<object>(connection,
                        $"INSERT INTO cloud_identities(issuer,subject,principal) VALUES('{PostgresFixture.Issuer}','attacker','{principal}')")).SqlState);
        var directory = database.Directory;
        Assert.Null(directory.Principal("attacker"));
        Assert.Equal("one-owner", directory.Principal("subject-one-owner"));
        Assert.Null(new CloudDirectory(database.Open, "https://other-issuer.test/auth/v1").Principal("subject-one-owner"));
        Assert.Equal("subject-two-owner", directory.Subject(second));
        Assert.Null(directory.Subject(first with { Uid = "two-owner" })); // Scope of the first business.
        Assert.Throws<PostgresException>(() => database.Bootstrap("new-owner", "new@example.test", subject: "subject-one-owner"));
        Assert.Throws<PostgresException>(() => database.Operator.LinkExisting(first, "second-subject"));
    }

    [Fact]
    public void DatabaseOfThePreviousVersionKeepsEveryIdentifierSequenceAndCursor()
    {
        using var previous = new PostgresFixture(migrate: false);
        var assembly = typeof(CloudSchema).Assembly;
        previous.Execute("CREATE TABLE cloud_schema_migrations (version INTEGER PRIMARY KEY, sha256 TEXT NOT NULL, applied_at TIMESTAMPTZ NOT NULL DEFAULT now())");
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.Contains(".Migrations.00", StringComparison.Ordinal)).Order(StringComparer.Ordinal).Take(8))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!); var sql = reader.ReadToEnd(); previous.Execute(sql);
            var version = name[(name.IndexOf(".Migrations.", StringComparison.Ordinal) + 12)..][..3];
            previous.Execute($"INSERT INTO cloud_schema_migrations(version,sha256) VALUES({version},'{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)))}')");
        }
        // Copy real rows of two businesses into the version 8 schema, as an existing installation would hold them.
        var owners = new[] { Business("one"), Business("two") };
        var source = new NpgsqlConnectionStringBuilder(database.OwnerConnectionString).SearchPath; var tables = Tables();
        string[] parents = ["cloud_stores", "cloud_memberships", "cloud_replication", "cloud_devices", "cloud_events", "cloud_products", "cloud_cash_shifts", "cloud_sales"];
        foreach (var table in parents.Concat(tables.Except(parents)))
        {
            using var connection = previous.OpenOwner();
            var columns = Run<string>(connection, $"SELECT string_agg(quote_ident(column_name),',' ORDER BY ordinal_position) FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='{table}' AND is_generated='NEVER'");
            Run<object>(connection, $"INSERT INTO {table}({columns}) OVERRIDING SYSTEM VALUE SELECT {columns} FROM \"{source}\".{table}");
            // pg_dump restores the position of identity columns the same way.
            if (Run<string>(connection, $"SELECT column_name::text FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='{table}' AND is_identity='YES'") is { } serial)
                Run<object>(connection, $"SELECT setval(pg_get_serial_sequence('{table}','{serial}'),(SELECT COALESCE(max({serial}),0)+1 FROM {table}),false)");
        }
        string Digest(PostgresFixture value, string table) => value.Scalar<string>($"SELECT count(*)||':'||md5(COALESCE(string_agg(t::text,'|' ORDER BY t::text),'')) FROM {table} t");
        var before = tables.ToDictionary(t => t, t => Digest(previous, t));
        using (var connection = previous.OpenOwner()) { CloudSchema.Migrate(connection); CloudSchema.Migrate(connection); }
        using (var connection = previous.Open()) CloudSchema.Verify(connection);
        Assert.Equal(before, tables.ToDictionary(t => t, t => Digest(previous, t)));
        // The old accounts keep their principal but cannot enter until an operator links the new provider.
        Assert.Equal(2, previous.Operator.WithoutIdentity().Count);
        foreach (var member in previous.Operator.WithoutIdentity()) previous.Operator.LinkExisting(member, "supabase-" + member.Uid);
        Assert.Empty(previous.Operator.WithoutIdentity());
        Assert.Equal("one-owner", previous.Directory.Principal("supabase-one-owner"));
        // The migrated authority continues the same sequence and cursor.
        var replication = new CloudReplication(previous.Open); var device = owners[0].Device;
        var page = replication.Pull(device, 0, 100);
        Assert.Equal(cloud.Pull(device, 0, 100).Changes.Select(c => c.Envelope.EventId), page.Changes.Select(c => c.Envelope.EventId));
        Assert.Equal(page.Changes[^1].Envelope.EventId, replication.Accept(device, page.Changes[^1].Envelope).EventId);
        Assert.Equal(before["cloud_events"], Digest(previous, "cloud_events"));
    }
    public void Dispose() { database.Dispose(); if (Directory.Exists(path)) Directory.Delete(path, true); }
}
