using System.Globalization;
using System.Security.Cryptography;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed partial class SqlitePosStore
{
    // firebase_uid is the historical column name of the internal principal. Renaming it would change the schema
    // that installed services and existing backups require, without changing any data.
    private static void InitializeCloudSecurity(SqliteConnection connection, SqliteTransaction transaction) => Execute(connection, transaction, """
        ALTER TABLE operators ADD COLUMN firebase_uid TEXT;
        ALTER TABLE operators ADD COLUMN cloud_version INTEGER NOT NULL DEFAULT 0;
        CREATE UNIQUE INDEX ix_operators_firebase ON operators(firebase_uid) WHERE firebase_uid IS NOT NULL;
        CREATE TABLE cloud_sessions (
            token_hash TEXT PRIMARY KEY REFERENCES sessions(token_hash) ON DELETE CASCADE,
            uid TEXT NOT NULL, refresh_token TEXT NOT NULL, last_validated_at TEXT NOT NULL
        ) STRICT;
        PRAGMA user_version=3;
        """);

    public LoginResult BeginCloudSession(CloudGrant grant, string refreshToken)
    {
        ValidateGrant(grant);
        if (!ClockAgrees(grant)) throw WrongClock();
        using var connection = Open(); using var transaction = connection.BeginTransaction();
        CacheGrant(connection, transaction, grant); TrustServerTime(connection, transaction, grant.ValidatedAtUtc);
        // One interactive operator per terminal: only a successful online login switches the account.
        Execute(connection, transaction, "DELETE FROM sessions");
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)); var hash = TokenHash(token);
        Execute(connection, transaction, "INSERT INTO sessions VALUES($token,$user,$expiry,$expiry)",
            ("$token", hash), ("$user", grant.User.Id.ToString()), ("$expiry", Timestamp(grant.OfflineUntilUtc)));
        Execute(connection, transaction, "INSERT INTO cloud_sessions VALUES($hash,$uid,$refresh,$validated)",
            ("$hash", hash), ("$uid", grant.PrincipalId), ("$refresh", refreshToken), ("$validated", Timestamp(grant.ValidatedAtUtc)));
        AuditWrite(connection, transaction, grant.User.Id, "CloudLoginSucceeded", grant.User.Id, Now);
        transaction.Commit(); return new(token, grant.OfflineUntilUtc, grant.User);
    }
    public OperatorIdentity? AuthenticateCloudSession(string token)
    {
        RecordClock();
        return clock.Read().Reliable ? Session(token) : null;
    }
    // The lease may still be valid, but this computer cannot prove how much of it is left. Only the authority can.
    public bool NeedsRevalidation(string token) => !clock.Read().Reliable && Session(token) != null;
    private OperatorIdentity? Session(string token)
    {
        if (token.Length is < 40 or > 100) return null;
        using var connection = Open(); using var transaction = connection.BeginTransaction(deferred: true);
        var id = Scalar(connection, transaction, """
            SELECT s.operator_id FROM sessions s JOIN cloud_sessions c ON c.token_hash=s.token_hash
            WHERE s.token_hash=$hash AND s.expires_at>$now
            """, ("$hash", TokenHash(token)), ("$now", Timestamp(Now))) as string;
        if (id == null) return null;
        var row = FindOperator(connection, transaction, "id", id);
        return row is not { Active: true } ? null : new(row.Id, row.Username, row.DisplayName, row.Role, row.MustChange, row.MaxDiscountBasisPoints, row.Version) { SessionHash = TokenHash(token) };
    }
    // A revoked session leaves no row; an expired one does until the next login.
    public bool HasExpired(string token)
    {
        using var connection = Open();
        return Scalar(connection, null, "SELECT 1 FROM sessions WHERE token_hash=$hash AND expires_at<=$now", ("$hash", TokenHash(token)), ("$now", Timestamp(Now))) != null;
    }
    public CachedCloudSession? GetCloudSession(string token)
    {
        if (Session(token) == null) return null;
        return ActiveCloudSessions().SingleOrDefault(s => s.TokenHash == TokenHash(token));
    }
    public IReadOnlyList<CachedCloudSession> ActiveCloudSessions()
    {
        using var connection = Open(); using var command = Command(connection, null, """
            SELECT c.token_hash,c.uid,c.refresh_token FROM cloud_sessions c JOIN sessions s ON s.token_hash=c.token_hash
            WHERE s.expires_at>$now
            """, ("$now", Timestamp(Now)));
        using var reader = command.ExecuteReader(); var result = new List<CachedCloudSession>();
        while (reader.Read()) result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return result;
    }
    public void SaveRefreshToken(CachedCloudSession session, string refreshToken)
    {
        using var connection = Open(); Execute(connection, null, "UPDATE cloud_sessions SET refresh_token=$refresh WHERE token_hash=$hash",
            ("$refresh", refreshToken), ("$hash", session.TokenHash));
    }
    public void RenewCloudSession(CachedCloudSession session, CloudGrant grant)
    {
        ValidateGrant(grant);
        if (session.Uid != grant.PrincipalId) throw new CloudIdentityRejected();
        using var connection = Open(); using var transaction = connection.BeginTransaction();
        if (Scalar(connection, transaction, "SELECT token_hash FROM cloud_sessions WHERE token_hash=$hash", ("$hash", session.TokenHash)) == null) return;
        CacheGrant(connection, transaction, grant);
        if (!ClockAgrees(grant)) { transaction.Commit(); throw WrongClock(); } // The current role applies; the lease keeps its end.
        TrustServerTime(connection, transaction, grant.ValidatedAtUtc);
        Execute(connection, transaction, "UPDATE sessions SET expires_at=$expires,idle_expires_at=$expires WHERE token_hash=$hash",
            ("$expires", Timestamp(grant.OfflineUntilUtc)), ("$hash", session.TokenHash));
        Execute(connection, transaction, "UPDATE cloud_sessions SET last_validated_at=$validated WHERE token_hash=$hash",
            ("$validated", Timestamp(grant.ValidatedAtUtc)), ("$hash", session.TokenHash));
        transaction.Commit();
    }
    public void RevokeCloudUser(Guid userId)
    {
        using var connection = Open(); using var transaction = connection.BeginTransaction();
        RevokeSessions(connection, transaction, userId); AuditWrite(connection, transaction, null, "CloudSessionRevoked", userId, Now);
        transaction.Commit();
    }
    public void RevokeCloudSession(CachedCloudSession session)
    {
        using var connection = Open(); Execute(connection, null, "DELETE FROM sessions WHERE token_hash=$hash", ("$hash", session.TokenHash));
    }
    private void ValidateGrant(CloudGrant grant)
    {
        if (grant.TenantId != identity.TenantId || grant.StoreId != identity.StoreId || string.IsNullOrWhiteSpace(grant.PrincipalId) ||
            grant.User.MaxDiscountBasisPoints is < 0 or > 10000 ||
            grant.User.Role != "Cashier" && grant.User.MaxDiscountBasisPoints != 0 ||
            grant.User.Id == Guid.Empty || !grant.User.IsActive || grant.MembershipVersion < 1 ||
            grant.OfflineUntilUtc > grant.ValidatedAtUtc.AddHours(24)) throw new CloudIdentityRejected();
        Parse<OperatorRole>(grant.User.Role);
    }
    // A wrong date on this computer says nothing about the account, so it never ends a session. It never grants or extends one either.
    private bool ClockAgrees(CloudGrant grant) =>
        (timeProvider ?? TimeProvider.System).GetUtcNow() is var wall &&
        grant.OfflineUntilUtc > wall && grant.ValidatedAtUtc <= wall.AddMinutes(2) && grant.ValidatedAtUtc >= wall.AddMinutes(-2);
    private static CloudUnavailable WrongClock() =>
        new("La fecha u hora de este equipo no coincide con la nube. Corríjala y reintente.", code: CloudUnavailable.Clock);
    private static void CacheGrant(SqliteConnection connection, SqliteTransaction transaction, CloudGrant grant)
    {
        var savedUid = Scalar(connection, transaction, "SELECT firebase_uid FROM operators WHERE id=$id", ("$id", grant.User.Id.ToString()));
        if (savedUid != null && (savedUid is not string || (string)savedUid != grant.PrincipalId)) throw new CloudIdentityRejected();
        var current = Scalar(connection, transaction, "SELECT cloud_version FROM operators WHERE firebase_uid=$uid", ("$uid", grant.PrincipalId));
        if (current is long version && version > grant.MembershipVersion) throw new CloudIdentityRejected();
        Execute(connection, transaction, """
            INSERT INTO operators(id,username,display_name,role,password_hash,active,must_change,firebase_uid,cloud_version,max_discount_bps)
            VALUES($id,$username,$name,$role,'',1,$change,$uid,$version,$limit)
            ON CONFLICT(id) DO UPDATE SET username=$username,display_name=$name,role=$role,active=1,must_change=$change,cloud_version=$version,max_discount_bps=$limit
            """, ("$id", grant.User.Id.ToString()), ("$username", grant.User.Username), ("$name", grant.User.DisplayName),
            ("$role", grant.User.Role), ("$change", grant.User.MustChangePassword ? 1 : 0), ("$uid", grant.PrincipalId), ("$version", grant.MembershipVersion),
            ("$limit", grant.User.MaxDiscountBasisPoints));
    }
}
