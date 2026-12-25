using System.Security.Cryptography;
using System.Text;
using Agropecuaria.Cloud.Infrastructure;
using Npgsql;

namespace Agropecuaria.Tests;

// The disposable Supabase stack of scripts/supabase-local.sh --test. Its secrets are random and exist only in .data.
internal static class TestStack
{
    private static readonly Lazy<Dictionary<string, string>> settings = new(() =>
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Agropecuaria.slnx"))) root = root.Parent!;
        var file = Path.Combine(root.FullName, ".data", "supabase", "test", "stack.env");
        if (!File.Exists(file)) throw new InvalidOperationException("Falta Supabase de pruebas: bash scripts/supabase-local.sh --test init && bash scripts/supabase-local.sh --test start");
        return File.ReadAllLines(file).Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1].Trim('\''));
    });
    public static string Get(string name) => settings.Value[name];
    public static string Url => $"http://127.0.0.1:{Get("API_PORT")}/";
    public static string MailUrl => $"http://127.0.0.1:{Get("MAIL_PORT")}/";
}

// One temporary schema per test. pos_owner creates and inspects it; the code under test always runs as pos_app.
internal sealed class PostgresFixture : IDisposable
{
    private readonly string schema = "agro_test_" + Guid.NewGuid().ToString("N");
    public const string Issuer = "https://identity.test/auth/v1";
    public string ConnectionString { get; }
    public string OwnerConnectionString { get; }
    public CloudDirectory Directory { get; }
    public CloudDirectory Operator { get; }
    public PostgresFixture(bool migrate = true, string issuer = Issuer)
    {
        OwnerConnectionString = Connection("pos_owner", "POS_OWNER_PASSWORD", schema);
        ConnectionString = Connection("pos_app", "POS_APP_PASSWORD", schema);
        using var connection = OpenOwner();
        using var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection); command.ExecuteNonQuery();
        if (migrate) CloudSchema.Migrate(connection);
        Directory = new(Open, issuer); Operator = new(OpenOwner, issuer);
    }
    private static string Connection(string user, string password, string schema) => new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1", Port = int.Parse(TestStack.Get("DB_PORT"), System.Globalization.CultureInfo.InvariantCulture), Database = "postgres",
        Username = user, Password = TestStack.Get(password), SearchPath = schema, SslMode = SslMode.Disable,
        Pooling = false, Timeout = 5, CommandTimeout = 15, IncludeErrorDetail = false
    }.ConnectionString;
    public NpgsqlConnection Open() => Open(ConnectionString);
    public NpgsqlConnection OpenOwner() => Open(OwnerConnectionString);
    private static NpgsqlConnection Open(string value) { var connection = new NpgsqlConnection(value); connection.Open(); return connection; }
    public T Scalar<T>(string sql)
    { using var connection = OpenOwner(); using var command = new NpgsqlCommand(sql, connection); return (T)command.ExecuteScalar()!; }
    public void Execute(string sql)
    { using var connection = OpenOwner(); using var command = new NpgsqlCommand(sql, connection); command.ExecuteNonQuery(); }
    // A schema of a released version: only its first migrations, exactly as they are embedded.
    public void MigrateTo(int version)
    {
        var assembly = typeof(CloudSchema).Assembly;
        Execute("CREATE TABLE cloud_schema_migrations (version INTEGER PRIMARY KEY, sha256 TEXT NOT NULL, applied_at TIMESTAMPTZ NOT NULL DEFAULT now())");
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.Contains(".Migrations.", StringComparison.Ordinal)).Order(StringComparer.Ordinal).Take(version))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!); var sql = reader.ReadToEnd(); Execute(sql);
            Execute($"INSERT INTO cloud_schema_migrations(version,sha256) VALUES({name[(name.IndexOf(".Migrations.", StringComparison.Ordinal) + 12)..][..3]},'{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)))}')");
        }
    }
    public Membership Bootstrap(string uid = "owner-uid", string email = "owner@example.test", Guid? tenant = null, Guid? store = null, string? subject = null) =>
        Operator.Bootstrap(tenant ?? Guid.NewGuid(), store ?? Guid.NewGuid(), uid, subject ?? "subject-" + uid, email, "Owner");
    // Fixture data only. Real accounts always go through the provisioning journal.
    public Membership Add(Membership owner, string uid, string email, string name, string role, bool mustChange = true)
    {
        var member = new Membership(owner.TenantId, owner.StoreId, Guid.NewGuid(), uid, email, name, role, true, mustChange, 1);
        using var connection = OpenOwner();
        using var command = new NpgsqlCommand("""
            INSERT INTO cloud_memberships(tenant_id,store_id,operator_id,uid,email,display_name,role,active,must_change,version)
            VALUES(@tenant,@store,@id,@uid,@email,@name,@role,1,@change,1)
            """, connection);
        foreach (var (key, value) in new (string, object)[] { ("tenant", member.TenantId.ToString()), ("store", member.StoreId.ToString()),
            ("id", member.Id.ToString()), ("uid", uid), ("email", email), ("name", name), ("role", role), ("change", mustChange ? 1 : 0) })
            command.Parameters.AddWithValue(key, value);
        command.ExecuteNonQuery(); return member;
    }
    public void Dispose()
    {
        using var connection = OpenOwner();
        using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", connection); command.ExecuteNonQuery();
    }
}
