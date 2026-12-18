using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed partial class SqlitePosStore
{
    private static void InitializeCash(SqliteConnection db, SqliteTransaction tx) => Execute(db, tx, """
        CREATE TABLE cash_shifts (
            id TEXT PRIMARY KEY, cashier_id TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision>0),
            closed INTEGER NOT NULL CHECK(closed IN (0,1))
        ) STRICT;
        CREATE UNIQUE INDEX ux_cash_open ON cash_shifts(closed) WHERE closed=0;
        CREATE INDEX ix_shift_owner ON cash_shifts(cashier_id);
        CREATE TABLE cash_entries (
            shift_id TEXT NOT NULL REFERENCES cash_shifts(id), revision INTEGER NOT NULL CHECK(revision>0),
            operation_id TEXT NOT NULL UNIQUE, operator_id TEXT NOT NULL, kind TEXT NOT NULL,
            sale_id TEXT UNIQUE REFERENCES sales(id), change_minor INTEGER CHECK(change_minor>=0),
            card_ref TEXT UNIQUE, transfer_ref TEXT UNIQUE, entry_json TEXT NOT NULL,
            PRIMARY KEY(shift_id,revision), CHECK((kind='SalePaid')=(sale_id IS NOT NULL)),
            CHECK((sale_id IS NULL)=(change_minor IS NULL))
        ) STRICT;
        PRAGMA user_version=6;
        """);

    private void RequireCashSession(SqliteConnection db, SqliteTransaction tx, OperatorIdentity actor)
    {
        if (actor is not { Role: OperatorRole.Admin or OperatorRole.Cashier }) throw new AccessDenied();
        RequireSession(db, tx, actor);
    }

    private void RequireSession(SqliteConnection db, SqliteTransaction tx, OperatorIdentity actor)
    {
        if (actor is not { MustChangePassword: false, SessionHash: not null }) throw new AccessDenied();
        var row = RequireOperator(db, tx, actor);
        if (row.MustChange || row.MaxDiscountBasisPoints != actor.MaxDiscountBasisPoints || row.Version != actor.Version ||
            Scalar(db, tx, """
                SELECT 1 FROM sessions WHERE token_hash=$hash AND operator_id=$actor
                AND expires_at>$now AND idle_expires_at>$now
                """, ("$hash", actor.SessionHash), ("$actor", actor.Id.ToString()), ("$now", Timestamp(Now))) == null)
            throw new AccessDenied();
    }

    private static CashShift? ActiveShift(SqliteConnection db, SqliteTransaction tx)
    {
        var json = Scalar(db, tx, """
            SELECT (SELECT entry_json FROM cash_entries WHERE shift_id=s.id AND revision=s.revision)
            FROM cash_shifts s WHERE closed=0
            """);
        return json == null ? null : ParseEntry((string)json).Shift;
    }

    private static CashEntry ParseEntry(string json) =>
        JsonSerializer.Deserialize<CashEntry>(json) ?? throw new OperationConflict("Diario de caja incompleto.");

    public CashEntry OpenShift(OpenShiftRequest request, OperatorIdentity actor) =>
        PostCash(request.OperationId, CashLedger.Opened, request, actor,
            (active, now) => CashLedger.Open(active, request, actor.Id, now, actor.Role));

    public CashEntry CountCash(CashCountRequest request, OperatorIdentity actor, bool close) =>
        PostCash(request.OperationId, close ? CashLedger.Closed : CashLedger.Counted, request, actor,
            (active, now) => CashLedger.Count(active, request, actor.Id, now, close, actor.Role));

    public CashEntry MoveCash(CashMovementRequest request, OperatorIdentity actor) =>
        PostCash(request.OperationId, CashLedger.Moved, request, actor,
            (active, now) => CashLedger.Move(active, request, actor.Id, now, actor.Role));

    private CashEntry PostCash(Guid id, string kind, object request, OperatorIdentity actor,
        Func<CashShift?, DateTimeOffset, CashEntry> transition)
    {
        RequireId(id);
        if (actor == null) throw new AccessDenied();
        return Transact<CashEntry>(id, kind, request, (db, tx, now) =>
        {
            var entry = transition(ActiveShift(db, tx), now);
            SaveCash(db, tx, entry);
            return (entry, entry);
        }, actor);
    }

    private static void SaveCash(SqliteConnection db, SqliteTransaction tx, CashEntry entry)
    {
        var state = entry.Shift;
        var id = state.ShiftId.ToString();
        if (entry.Kind == CashLedger.Opened)
            Execute(db, tx, "INSERT INTO cash_shifts VALUES($id,$owner,1,0)",
                ("$id", id), ("$owner", state.CashierId.ToString()));
        else if (Execute(db, tx, """
            UPDATE cash_shifts SET revision=revision+1,closed=$closed
            WHERE id=$id AND revision=$previous AND closed=0
            """, ("$closed", state.ClosedAtUtc != null ? 1 : 0), ("$id", id), ("$previous", state.Revision - 1)) != 1)
            throw new OperationConflict("La caja cambió.");
        if (Execute(db, tx, """
            INSERT INTO cash_entries(shift_id,revision,operation_id,operator_id,kind,sale_id,change_minor,card_ref,transfer_ref,entry_json)
            VALUES($shift,$revision,$op,$actor,$kind,$sale,$change,$card,$transfer,$json) ON CONFLICT DO NOTHING
            """, ("$shift", id), ("$revision", state.Revision), ("$op", entry.OperationId.ToString()),
            ("$actor", entry.OperatorId.ToString()), ("$kind", entry.Kind), ("$sale", (object?)entry.SaleId?.ToString() ?? DBNull.Value),
            ("$change", (object?)entry.ChangeMinor ?? DBNull.Value), ("$card", (object?)entry.Payment?.CardReference ?? (object?)entry.Refund?.Amounts.CardReference ?? DBNull.Value),
            ("$transfer", (object?)entry.Payment?.TransferReference ?? (object?)entry.Refund?.Amounts.TransferReference ?? DBNull.Value), ("$json", JsonSerializer.Serialize(entry))) != 1)
            throw new OperationConflict("Movimiento o folio de pago ya registrado.");
    }

    // Restores consume the already authorized cloud history. Current local roles may be different.
    private static CashEntry ReplayCash(SqliteConnection db, SqliteTransaction tx, SyncEnvelope envelope, SaleCompletedPayload? sale = null)
    {
        var entry = CashLedger.Validate(envelope, ActiveShift(db, tx), sale, null);
        SaveCash(db, tx, entry);
        return entry;
    }

    private void RequireCashRead(SqliteConnection db, SqliteTransaction tx, OperatorIdentity actor)
    {
        RequireCashSession(db, tx, actor);
        if ((long)Scalar(db, tx, "SELECT ready FROM replication_state WHERE singleton=1")! != 1)
            throw new OperationConflict("Restauración de caja pendiente.");
    }

    public CashHistory CashHistory(OperatorIdentity actor)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        RequireCashRead(db, tx, actor);
        var occupied = ActiveShift(db, tx) != null;
        using var cmd = Command(db, tx, """
            SELECT e.entry_json FROM cash_shifts s JOIN cash_entries e ON e.shift_id=s.id AND e.revision=s.revision
            WHERE ($admin=1 OR s.cashier_id=$actor) ORDER BY s.rowid DESC LIMIT 100
            """, ("$admin", actor.Role == OperatorRole.Admin ? 1 : 0), ("$actor", actor.Id.ToString()));
        using var reader = cmd.ExecuteReader();
        List<CashShift> shifts = [];
        while (reader.Read()) shifts.Add(ParseEntry(reader.GetString(0)).Shift);
        return new(occupied, shifts);
    }

    public IReadOnlyList<CashEntry> CashEntries(Guid shiftId, long afterRevision, OperatorIdentity actor)
    {
        RequireId(shiftId);
        if (afterRevision < 0) throw new RuleViolation("Revisión inválida.");
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        RequireCashRead(db, tx, actor);
        var owner = Scalar(db, tx, "SELECT cashier_id FROM cash_shifts WHERE id=$id", ("$id", shiftId.ToString())) as string;
        if (owner == null || (owner != actor.Id.ToString() && actor.Role != OperatorRole.Admin)) throw new AccessDenied();
        using var cmd = Command(db, tx, """
            SELECT entry_json FROM cash_entries WHERE shift_id=$id AND revision>$after ORDER BY revision LIMIT 100
            """, ("$id", shiftId.ToString()), ("$after", afterRevision));
        using var reader = cmd.ExecuteReader();
        List<CashEntry> entries = [];
        while (reader.Read()) entries.Add(ParseEntry(reader.GetString(0)));
        return entries;
    }
}
