using System.Data;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Npgsql;

namespace Agropecuaria.Cloud.Infrastructure;

// Uid is the internal principal. The identity provider's subject is linked to it in cloud_identities.
public sealed record Membership(Guid TenantId, Guid StoreId, Guid Id, string Uid, string Email,
    string DisplayName, string Role, bool Active, bool MustChange, long Version, int MaxDiscountBasisPoints = 0)
{
    public UserView View => new(Id, Email, DisplayName, Role, Active, MustChange, MaxDiscountBasisPoints, Version);
}

// Memberships live on the cloud side, never in provider metadata or a POS password file.
public sealed partial class CloudDirectory(Func<NpgsqlConnection> open, string issuer)
{
    private const string Columns = "tenant_id,store_id,operator_id,uid,email,display_name,role,active,must_change,version,max_discount_bps";

    public string? Principal(string subject)
    {
        using var connection = open();
        using var transaction = CloudScope.Begin(connection, IsolationLevel.ReadCommitted, ("app.issuer", issuer), ("app.subject", subject));
        return Scalar(connection, transaction, "SELECT principal FROM cloud_identities WHERE issuer=@issuer AND subject=@subject",
            ("issuer", issuer), ("subject", subject)) as string;
    }
    public string? Subject(Membership member)
    {
        using var connection = open(); using var transaction = CloudScope.Store(connection, member.TenantId, member.StoreId);
        return Scalar(connection, transaction, "SELECT subject FROM cloud_identities WHERE issuer=@issuer AND principal=@uid",
            ("issuer", issuer), ("uid", member.Uid)) as string;
    }
    // The store scope is granted only by this row: the principal can read its own memberships and nothing else.
    public Membership? Get(Guid tenant, Guid store, string uid)
    {
        using var connection = open(); using var transaction = Self(connection, uid);
        using var command = Command(connection, transaction, $"SELECT {Columns} FROM cloud_memberships WHERE tenant_id=@tenant AND store_id=@store AND uid=@uid",
            ("tenant", tenant.ToString()), ("store", store.ToString()), ("uid", uid));
        using var reader = command.ExecuteReader(); return reader.Read() ? Read(reader) : null;
    }
    public IReadOnlyList<StoreAccess> Discover(string uid)
    {
        using var connection = open(); using var transaction = Self(connection, uid);
        using var command = Command(connection, transaction, "SELECT tenant_id,store_id,role FROM cloud_memberships WHERE uid=@uid AND active=1 ORDER BY tenant_id,store_id", ("uid", uid));
        using var reader = command.ExecuteReader(); var stores = new List<StoreAccess>();
        while (reader.Read()) stores.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2)));
        return stores;
    }
    public long MembershipCount(string uid)
    {
        using var connection = open(); using var transaction = Self(connection, uid);
        return (long)Scalar(connection, transaction, "SELECT COUNT(*) FROM cloud_memberships WHERE uid=@uid", ("uid", uid))!;
    }
    public Membership? GetById(Guid tenant, Guid store, Guid id)
    {
        using var connection = open(); using var transaction = CloudScope.Store(connection, tenant, store);
        using var command = Command(connection, transaction, $"SELECT {Columns} FROM cloud_memberships WHERE tenant_id=@tenant AND store_id=@store AND operator_id=@id",
            ("tenant", tenant.ToString()), ("store", store.ToString()), ("id", id.ToString()));
        using var reader = command.ExecuteReader(); return reader.Read() ? Read(reader) : null;
    }
    public IReadOnlyList<UserView> List(Membership actor)
    {
        using var connection = open(); using var transaction = CloudScope.Store(connection, actor.TenantId, actor.StoreId);
        RequireAdmin(connection, transaction, actor);
        using var command = Command(connection, transaction, $"SELECT {Columns} FROM cloud_memberships WHERE tenant_id=@tenant AND store_id=@store ORDER BY email",
            ("tenant", actor.TenantId.ToString()), ("store", actor.StoreId.ToString()));
        using var reader = command.ExecuteReader(); var users = new List<UserView>();
        while (reader.Read()) users.Add(Read(reader).View);
        return users;
    }
    public Membership Update(Membership actor, Guid id, UpdateUserRequest update)
    {
        ValidateRole(update.Role);
        using var connection = open(); using var transaction = CloudScope.Store(connection, actor.TenantId, actor.StoreId);
        LockStore(connection, transaction, actor.TenantId, actor.StoreId); RequireAdmin(connection, transaction, actor);
        var target = ReadTarget(connection, transaction, actor, id);
        var limit = SalePricing.UpdatedLimit(target.View, update);
        if (target.Role == "Admin" && target.Active && (!update.IsActive || update.Role != "Admin"))
        {
            var admins = (long)Scalar(connection, transaction,
                "SELECT COUNT(*) FROM cloud_memberships WHERE tenant_id=@tenant AND store_id=@store AND role='Admin' AND active=1",
                ("tenant", actor.TenantId.ToString()), ("store", actor.StoreId.ToString()))!;
            if (admins <= 1) throw new OperationConflict("No se puede desactivar o degradar al último administrador.");
        }
        Execute(connection, transaction, """
            UPDATE cloud_memberships SET role=@role,active=@active,max_discount_bps=@limit,version=version+1
            WHERE tenant_id=@tenant AND store_id=@store AND operator_id=@id
            """, ("role", update.Role), ("active", update.IsActive ? 1 : 0), ("limit", limit), ("tenant", actor.TenantId.ToString()), ("store", actor.StoreId.ToString()), ("id", id.ToString()));
        AccountAudit(connection, transaction, new(actor.TenantId, actor.StoreId, actor.Id, actor.Uid), "UserRoleOrStatusChanged", target.Id, null,
            new { OldRole = target.Role, NewRole = update.Role, WasActive = target.Active, IsActive = update.IsActive,
                OldMaxDiscountBasisPoints = target.MaxDiscountBasisPoints, MaxDiscountBasisPoints = limit });
        transaction.Commit(); return target with { Role = update.Role, Active = update.IsActive, MaxDiscountBasisPoints = limit, Version = target.Version + 1 };
    }
    public void SetPasswordChange(Membership actor, Guid targetId, bool required)
    {
        using var connection = open(); using var transaction = CloudScope.Store(connection, actor.TenantId, actor.StoreId);
        LockStore(connection, transaction, actor.TenantId, actor.StoreId);
        if (actor.Id != targetId) RequireAdmin(connection, transaction, actor);
        ReadTarget(connection, transaction, actor, targetId);
        Execute(connection, transaction, "UPDATE cloud_memberships SET must_change=@change,version=version+1 WHERE tenant_id=@tenant AND store_id=@store AND operator_id=@id",
            ("change", required ? 1 : 0), ("tenant", actor.TenantId.ToString()), ("store", actor.StoreId.ToString()), ("id", targetId.ToString()));
        AccountAudit(connection, transaction, new(actor.TenantId, actor.StoreId, actor.Id, actor.Uid), required ? "PasswordChangeRequired" : "PasswordChangeRequirementCleared", targetId, null, new { });
        transaction.Commit();
    }
    // An administrator's authenticator counts after its owner proved, in one session, access to the mailbox as well.
    // The proof names the exact authenticators, so a new one, or one registered after a reset, needs its own.
    public bool ConfirmFactors(Membership member, string factors, bool mailbox)
    {
        using var connection = open(); using var transaction = CloudScope.Store(connection, member.TenantId, member.StoreId);
        (string, object)[] key = [("tenant", member.TenantId.ToString()), ("store", member.StoreId.ToString()), ("id", member.Id.ToString())];
        if (factors.Length == 0) return false;
        if (Scalar(connection, transaction, "SELECT factors FROM cloud_admin_factors WHERE tenant_id=@tenant AND store_id=@store AND operator_id=@id", key) as string == factors) return true;
        if (!mailbox) return false;
        Execute(connection, transaction, """
            INSERT INTO cloud_admin_factors(tenant_id,store_id,operator_id,factors) VALUES(@tenant,@store,@id,@factors)
            ON CONFLICT(tenant_id,store_id,operator_id) DO UPDATE SET factors=EXCLUDED.factors,confirmed_at=now()
            """, [.. key, ("factors", factors)]);
        AccountAudit(connection, transaction, new(member.TenantId, member.StoreId, member.Id, member.Uid), "AdminFactorConfirmed", member.Id, null, new { });
        transaction.Commit(); return true;
    }
    private static NpgsqlTransaction Self(NpgsqlConnection connection, string uid) =>
        CloudScope.Begin(connection, IsolationLevel.ReadCommitted, ("app.principal_id", uid));
    private static void ValidateRole(string role)
    { if (role is not ("Admin" or "Cashier" or "Viewer")) throw new RuleViolation("Rol inválido."); }
    private static void LockStore(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenant, Guid store)
    {
        if (Scalar(connection, transaction, "SELECT store_id FROM cloud_stores WHERE tenant_id=@tenant AND store_id=@store FOR UPDATE",
            ("tenant", tenant.ToString()), ("store", store.ToString())) == null) throw new AccessDenied();
    }
    private static void RequireAdmin(NpgsqlConnection connection, NpgsqlTransaction transaction, Membership actor)
    {
        var current = ReadTarget(connection, transaction, actor, actor.Id);
        if (!current.Active || current.Role != "Admin" || current.MustChange || current.Uid != actor.Uid) throw new AccessDenied();
    }
    private static Membership ReadTarget(NpgsqlConnection connection, NpgsqlTransaction transaction, Membership scope, Guid id)
    {
        using var command = Command(connection, transaction, $"SELECT {Columns} FROM cloud_memberships WHERE tenant_id=@tenant AND store_id=@store AND operator_id=@id",
            ("tenant", scope.TenantId.ToString()), ("store", scope.StoreId.ToString()), ("id", id.ToString()));
        using var reader = command.ExecuteReader(); if (!reader.Read()) throw new AccessDenied(); return Read(reader);
    }
    private static Membership Read(NpgsqlDataReader reader) => new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)),
        reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetInt32(7) == 1, reader.GetInt32(8) == 1, reader.GetInt64(9), reader.GetInt32(10));
    private static void Insert(NpgsqlConnection connection, NpgsqlTransaction transaction, Membership member) => Execute(connection, transaction,
        "INSERT INTO cloud_memberships(tenant_id,store_id,operator_id,uid,email,display_name,role,active,must_change,version) VALUES(@tenant,@store,@id,@uid,@email,@name,@role,@active,@change,@version)",
        ("tenant", member.TenantId.ToString()), ("store", member.StoreId.ToString()), ("id", member.Id.ToString()), ("uid", member.Uid), ("email", member.Email),
        ("name", member.DisplayName), ("role", member.Role), ("active", member.Active ? 1 : 0), ("change", member.MustChange ? 1 : 0), ("version", member.Version));
    // One subject and one principal per issuer. An existing different link is a conflict, never an overwrite.
    private void Link(NpgsqlConnection connection, NpgsqlTransaction transaction, string subject, string principal) => Execute(connection, transaction,
        "INSERT INTO cloud_identities(issuer,subject,principal) VALUES(@issuer,@subject,@uid)", ("issuer", issuer), ("subject", subject), ("uid", principal));
    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }
    private static object? Scalar(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] values)
    { using var command = Command(connection, transaction, sql, values); return command.ExecuteScalar(); }
    private static void Execute(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] values)
    { using var command = Command(connection, transaction, sql, values); command.ExecuteNonQuery(); }
}
