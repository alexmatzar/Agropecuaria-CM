using System.Globalization;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed partial class SqlitePosStore
{
    // Additive only: no earlier table changes, so a copy of version 9 stays readable.
    private static void InitializeReviews(SqliteConnection db, SqliteTransaction tx) => Execute(db, tx, """
        CREATE TABLE IF NOT EXISTS event_reviews (
            event_id TEXT PRIMARY KEY, state TEXT NOT NULL, code TEXT, updated_at TEXT NOT NULL
        ) STRICT;
        CREATE TABLE IF NOT EXISTS clock_state (
            singleton INTEGER PRIMARY KEY CHECK(singleton=1), latest_utc TEXT NOT NULL
        ) STRICT;
        PRAGMA user_version=10;
        """);

    public void Acknowledge(Guid eventId, DateTimeOffset atUtc, string? review = null)
    {
        using var db = Open(); using var tx = db.BeginTransaction();
        Execute(db, tx, "UPDATE outbox SET acknowledged_at=$time WHERE event_id=$id AND acknowledged_at IS NULL",
            ("$time", atUtc.ToString("O")), ("$id", eventId.ToString()));
        if (review != null) SaveReview(db, tx, eventId, review, null);
        tx.Commit();
    }
    public void Hold(Guid eventId, string state, string? code)
    {
        using var db = Open(); using var tx = db.BeginTransaction();
        if (Scalar(db, tx, "SELECT 1 FROM event_reviews WHERE event_id=$id AND state=$state AND code IS $code",
            ("$id", eventId.ToString()), ("$state", state), ("$code", (object?)code ?? DBNull.Value)) != null) return; // Asked again: same answer.
        SaveReview(db, tx, eventId, state, code);
        tx.Commit();
    }
    private void SaveReview(SqliteConnection db, SqliteTransaction tx, Guid id, string state, string? code) => Execute(db, tx, """
        INSERT INTO event_reviews VALUES($id,$state,$code,$now) ON CONFLICT(event_id) DO UPDATE SET state=$state,code=$code,updated_at=$now
        """, ("$id", id.ToString()), ("$state", state), ("$code", (object?)code ?? DBNull.Value), ("$now", Timestamp(Now)));

    public (long Held, DateTimeOffset? OldestPendingUtc) PendingReview()
    {
        using var db = Open();
        using var command = Command(db, null, """
            SELECT count(r.event_id),min(o.created_at) FROM outbox o LEFT JOIN event_reviews r ON r.event_id=o.event_id WHERE o.acknowledged_at IS NULL
            """);
        using var reader = command.ExecuteReader(); reader.Read();
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture));
    }
    // What a screen needs without knowing this database. "Received" is not an acceptance.
    public IReadOnlyList<SyncOperation> SyncOperations(OperatorIdentity viewer, int limit = 200)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        RequireSession(db, tx, viewer);
        using var command = Command(db, tx, """
            SELECT o.event_id,o.sequence,o.kind,o.created_at,o.acknowledged_at IS NOT NULL,r.state,r.code FROM outbox o LEFT JOIN event_reviews r ON r.event_id=o.event_id
            ORDER BY o.acknowledged_at IS NOT NULL,CASE WHEN o.acknowledged_at IS NULL THEN o.sequence ELSE -o.sequence END LIMIT $limit
            """, ("$limit", limit));
        using var reader = command.ExecuteReader(); var rows = new List<SyncOperation>();
        while (reader.Read())
        {
            var state = reader.IsDBNull(5) ? null : reader.GetString(5);
            var known = (reader.GetInt64(4) == 1, state) switch
            {
                (true, ReviewStates.Regularized or ReviewStates.Contested) => state!,
                (true, _) => ReviewStates.Accepted,
                (false, null) => "Local",
                (false, ReviewStates.RequiresReview or ReviewStates.Blocked) => state!,
                _ => "Received"
            };
            rows.Add(new(Guid.Parse(reader.GetString(0)), reader.GetInt64(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                known, reader.IsDBNull(6) || known == ReviewStates.Accepted ? null : reader.GetString(6)));
        }
        return rows;
    }
}
