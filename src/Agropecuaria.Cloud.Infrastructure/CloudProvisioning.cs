using System.Data;
using System.Security.Cryptography;
using System.Text;
using Agropecuaria.Application;
using Agropecuaria.Domain;
using Npgsql;

namespace Agropecuaria.Cloud.Infrastructure;

// Operator commands run with the pos_owner connection. The running API cannot create businesses or link
// identities outside a reserved provisioning request.
public sealed partial class CloudDirectory
{
    public static string OwnerPrincipal(Guid tenant, Guid store) => Reserve($"{tenant:N}:{store:N}:owner");
    private static string Reserve(string seed) => "cm2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..48];

    public bool HasMembers(Guid tenant, Guid store)
    {
        using var connection = open(); using var transaction = connection.BeginTransaction();
        return (long)Scalar(connection, transaction, "SELECT COUNT(*) FROM cloud_memberships WHERE tenant_id=@tenant AND store_id=@store",
            ("tenant", tenant.ToString()), ("store", store.ToString()))! != 0;
    }
    public Membership Bootstrap(Guid tenant, Guid store, string uid, string subject, string email, string displayName)
    {
        using var connection = open(); using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        Execute(connection, transaction, "INSERT INTO cloud_stores VALUES(@tenant,@store) ON CONFLICT DO NOTHING", ("tenant", tenant.ToString()), ("store", store.ToString()));
        LockStore(connection, transaction, tenant, store);
        if ((long)Scalar(connection, transaction, "SELECT COUNT(*) FROM cloud_memberships WHERE tenant_id=@tenant AND store_id=@store",
            ("tenant", tenant.ToString()), ("store", store.ToString()))! != 0) throw new OperationConflict("La inicialización del negocio ya se completó.");
        var member = new Membership(tenant, store, Guid.NewGuid(), uid, email, displayName, "Admin", true, false, 1);
        Insert(connection, transaction, member);
        Link(connection, transaction, subject, uid);
        AccountAudit(connection, transaction, new(tenant, store, member.Id, uid), "OwnerBootstrapped", member.Id, null, new { member.Role });
        transaction.Commit(); return member;
    }
    public Membership Administrator(Guid tenant, Guid store, string email)
    {
        using var connection = open(); using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, $"SELECT {Columns} FROM cloud_memberships WHERE tenant_id=@tenant AND store_id=@store AND lower(email)=@email AND role='Admin' AND active=1",
            ("tenant", tenant.ToString()), ("store", store.ToString()), ("email", email));
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : throw new RuleViolation("No hay un administrador activo con ese correo en la sucursal.");
    }
    // Members that existed before this provider keep their principal, role and history but have no login yet.
    public IReadOnlyList<Membership> WithoutIdentity()
    {
        using var connection = open(); using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, $"""
            SELECT DISTINCT ON (uid) {Columns} FROM cloud_memberships m
            WHERE NOT EXISTS (SELECT 1 FROM cloud_identities i WHERE i.issuer=@issuer AND i.principal=m.uid) ORDER BY uid,tenant_id,store_id
            """, ("issuer", issuer));
        using var reader = command.ExecuteReader(); var members = new List<Membership>();
        while (reader.Read()) members.Add(Read(reader));
        return members;
    }
    public void LinkExisting(Membership member, string subject)
    {
        using var connection = open(); using var transaction = connection.BeginTransaction();
        Link(connection, transaction, subject, member.Uid);
        AccountAudit(connection, transaction, new(member.TenantId, member.StoreId, member.Id, member.Uid), "IdentityLinked", member.Id, null, new { });
        transaction.Commit();
    }
}
