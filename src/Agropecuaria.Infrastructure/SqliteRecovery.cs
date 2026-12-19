using System.Globalization;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed partial class SqlitePosStore
{
    private static void InitializeRecovery(SqliteConnection db, SqliteTransaction tx) => Execute(db, tx, """
        CREATE TABLE recovery_state (
            singleton INTEGER PRIMARY KEY CHECK(singleton=1), checkpoint TEXT NOT NULL,
            stage TEXT NOT NULL CHECK(stage IN ('AwaitingAdmin','Comparing','Uploading','Complete')),
            registration_head INTEGER NOT NULL DEFAULT 0 CHECK(registration_head>=0),
            matched INTEGER NOT NULL DEFAULT 0 CHECK(matched>=0), queued INTEGER NOT NULL DEFAULT 0 CHECK(queued>=0)
        ) STRICT;
        CREATE TABLE recovery_events (
            sequence INTEGER PRIMARY KEY CHECK(sequence>0), event_id TEXT UNIQUE NOT NULL,
            kind TEXT NOT NULL, payload TEXT NOT NULL, created_at TEXT NOT NULL
        ) STRICT;
        PRAGMA user_version=8;
        """);

    private sealed record Recovery(RecoveryCheckpoint Point, string Stage, long Matched, long Queued, long RegistrationHead)
    {
        public long LastMatched => checked(Point.IncludedSequence + Matched);
        public bool HasCandidate => LastMatched < Point.LastSequence;
        public long Missing => Point.LastSequence - LastMatched;
    }

    private static Recovery? ReadRecovery(SqliteConnection db, SqliteTransaction? tx)
    {
        using var command = Command(db, tx, "SELECT checkpoint,stage,matched,queued,registration_head FROM recovery_state WHERE singleton=1");
        using var reader = command.ExecuteReader();
        return !reader.Read() ? null : new(JsonSerializer.Deserialize<RecoveryCheckpoint>(reader.GetString(0))!,
            reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }

    private static long CountPending(SqliteConnection db, SqliteTransaction? tx) =>
        (long)Scalar(db, tx, """
            SELECT (SELECT count(*) FROM outbox WHERE acknowledged_at IS NULL) +
                COALESCE((SELECT max(0,json_extract(checkpoint,'$.LastSequence') -
                    max(json_extract(checkpoint,'$.AcknowledgedSequence'),json_extract(checkpoint,'$.IncludedSequence')+matched))
                    FROM recovery_state WHERE stage IN ('AwaitingAdmin','Comparing')),0)
            """)!;

    public RecoveryProgress? RecoveryStatus()
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        var r = ReadRecovery(db, tx);
        if (r == null) return null;
        return new(r.Point.RecoveryId, r.Stage, r.Point.LastSequence - r.Point.AcknowledgedSequence,
            Math.Max(0, r.LastMatched - r.Point.AcknowledgedSequence), r.Queued, r.Stage == "Complete" ? 0 : CountPending(db, tx));
    }

    private static RecoveryCheckpoint? RecoveryForRegistration(SqliteConnection db, SqliteTransaction tx,
        bool write, bool replace, Guid? id)
    {
        var state = ReadRecovery(db, tx);
        if (state == null && id == null) return null;
        if (state is not { Stage: "AwaitingAdmin" } || id != state.Point.RecoveryId || !write || !replace)
            throw new OperationConflict("Confirme expresamente el respaldo y el reemplazo del equipo escritor.");
        return state.Point;
    }

    private static void MatchCandidate(SqliteConnection db, SqliteTransaction tx, Recovery state, SyncEnvelope remote, string hash)
    {
        using var cmd = Command(db, tx, "SELECT event_id,kind,payload,created_at FROM recovery_events WHERE sequence=$seq",
            ("$seq", state.LastMatched + 1));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new ReplicationRejected();
        var expected = new SyncEnvelope(Guid.Parse(reader.GetString(0)), remote.TenantId, remote.StoreId, state.Point.SourceDeviceId,
            state.LastMatched + 1, 1, reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture));
        if (!string.Equals(Convert.ToHexString(BusinessEvents.Hash(expected)), hash, StringComparison.Ordinal))
            throw new OperationConflict("El evento confirmado no coincide con el respaldo. Revise la conciliación.");
    }

    private static bool FinishPage(SqliteConnection db, SqliteTransaction tx, Recovery? state, bool atHead)
    {
        if (state == null || state.Stage == "Complete") return atHead;
        if (state.Stage == "AwaitingAdmin") throw new ReplicationRejected();
        if (state.Stage == "Comparing")
        {
            Execute(db, tx, "UPDATE recovery_state SET matched=$matched", ("$matched", state.Matched));
            if (!atHead) return false;
            if (state.LastMatched < state.Point.AcknowledgedSequence) throw new ReplicationRejected();
            if (state.HasCandidate)
            {
                // The snapshot already contains these effects. Reissue only the absent suffix under the new writer.
                var rows = Execute(db, tx, """
                    INSERT INTO outbox(event_id,kind,payload,created_at)
                    SELECT event_id,kind,payload,created_at FROM recovery_events WHERE sequence>$last ORDER BY sequence
                    """, ("$last", state.LastMatched));
                if (rows != state.Missing) throw new ReplicationRejected();
                Execute(db, tx, "UPDATE recovery_state SET stage='Uploading',queued=$rows", ("$rows", rows));
                return false;
            }
        }
        else
        {
            if (!atHead || CountPending(db, tx) != 0) return false;
            if ((long)Scalar(db, tx, """
                SELECT count(*) FROM outbox o JOIN replication_inbox i ON i.event_id=o.event_id
                """)! != state.Queued) throw new ReplicationRejected();
        }
        Execute(db, tx, "UPDATE recovery_state SET stage='Complete'");
        return true;
    }
}
