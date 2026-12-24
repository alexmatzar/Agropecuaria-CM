using System.Data;
using Npgsql;

namespace Agropecuaria.Cloud.Infrastructure;

// Every statement of the running API goes through one of these transactions. PostgreSQL discards the
// settings at commit or rollback, so a reused pooled connection never keeps the previous scope.
internal static class CloudScope
{
    public static NpgsqlTransaction Store(NpgsqlConnection connection, Guid tenant, Guid store, IsolationLevel level = IsolationLevel.ReadCommitted) =>
        Begin(connection, level, ("app.tenant_id", tenant.ToString()), ("app.store_id", store.ToString()));

    public static NpgsqlTransaction Begin(NpgsqlConnection connection, IsolationLevel level, params (string Name, string Value)[] settings)
    {
        var transaction = connection.BeginTransaction(level);
        using var command = new NpgsqlCommand("SELECT " + string.Join(",", settings.Select((_, i) => $"set_config(@n{i},@v{i},true)")), connection, transaction);
        for (var i = 0; i < settings.Length; i++)
        {
            command.Parameters.AddWithValue($"n{i}", settings[i].Name);
            command.Parameters.AddWithValue($"v{i}", settings[i].Value);
        }
        command.ExecuteNonQuery();
        return transaction;
    }
}
