using System.Data;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Agropecuaria.Cloud.Infrastructure;

public static class CloudSchema
{
    private static IEnumerable<(int Version, string Sql, string Hash)> Migrations()
    {
        var assembly = typeof(CloudSchema).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.Contains(".Migrations.", StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var filename = resource[(resource.IndexOf(".Migrations.", StringComparison.Ordinal) + 12)..];
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            var sql = reader.ReadToEnd();
            yield return (int.Parse(filename[..filename.IndexOf('_')], CultureInfo.InvariantCulture), sql, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql))));
        }
    }

    // Ordinary startup never runs DDL. It refuses an unexpected schema and any login able to bypass row security.
    public static void Verify(NpgsqlConnection connection)
    {
        using var command = new NpgsqlCommand("""
            SELECT r.rolsuper OR r.rolbypassrls OR EXISTS (SELECT 1 FROM pg_class c
                WHERE c.relnamespace=current_schema()::regnamespace AND pg_has_role(current_user,c.relowner,'MEMBER'))
            FROM pg_roles r WHERE r.rolname=current_user
            """, connection);
        if (command.ExecuteScalar() is not false)
            throw new InvalidOperationException("ConnectionStrings:Cloud debe usar pos_app: sin propiedad de tablas, superusuario ni BYPASSRLS.");
        command.CommandText = "SELECT version,sha256 FROM cloud_schema_migrations ORDER BY version";
        using var reader = command.ExecuteReader(); var applied = new List<(int, string)>();
        while (reader.Read()) applied.Add((reader.GetInt32(0), reader.GetString(1)));
        if (!applied.SequenceEqual(Migrations().Select(m => (m.Version, m.Hash))))
            throw new InvalidOperationException("El esquema central no coincide con esta versión. Ejecute --migrate con pos_owner.");
    }

    public static void Migrate(NpgsqlConnection connection)
    {
        using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT pg_advisory_xact_lock(8437567291024);"; command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS cloud_schema_migrations (
                version INTEGER PRIMARY KEY, sha256 TEXT NOT NULL, applied_at TIMESTAMPTZ NOT NULL DEFAULT now());
            """;
        command.ExecuteNonQuery();
        var migrations = Migrations().ToArray();
        command.CommandText = "SELECT COALESCE(MAX(version),0) FROM cloud_schema_migrations";
        if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) > migrations.Length)
            throw new InvalidOperationException("Esquema cloud más reciente que este servidor.");
        foreach (var (version, sql, hash) in migrations)
        {
            command.Parameters.Clear(); command.CommandText = "SELECT sha256 FROM cloud_schema_migrations WHERE version=@version";
            var parameter = command.CreateParameter(); parameter.ParameterName = "version"; parameter.Value = version; command.Parameters.Add(parameter);
            if (command.ExecuteScalar() is string applied)
            {
                if (applied != hash) throw new InvalidOperationException("Migración aplicada alterada. Añada una nueva migración.");
                continue;
            }
            command.Parameters.Clear(); command.CommandText = sql; command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO cloud_schema_migrations(version,sha256) VALUES(@version,@hash)";
            parameter = command.CreateParameter(); parameter.ParameterName = "version"; parameter.Value = version; command.Parameters.Add(parameter);
            parameter = command.CreateParameter(); parameter.ParameterName = "hash"; parameter.Value = hash; command.Parameters.Add(parameter);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
