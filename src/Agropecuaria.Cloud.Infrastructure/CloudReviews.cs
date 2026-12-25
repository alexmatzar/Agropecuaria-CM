using System.Security.Cryptography;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Npgsql;

namespace Agropecuaria.Cloud.Infrastructure;

// ADR 006. The books of a store are one ordered chain (stock, drawer revisions), so a held event keeps its place and
// the later ones wait behind it. Nothing is skipped or reordered; an administrator decides on each event by its id.
public sealed partial class CloudReplication
{
    // One page of the list. Applying it takes about 1.5 s here and the terminal waits 10 s for the answer.
    private const int MaxDecisions = 100;
    private const string Open = "('Waiting','RequiresReview','Decided','Blocked')";
    private sealed record Held(Guid EventId, Guid DeviceId, long Sequence, SyncEnvelope Original, byte[] Hash, string State, string? Code, string? Decision, int Steps)
    {
        public SyncEnvelope Envelope => Original with { DeviceId = DeviceId, Sequence = Sequence };
    }

    // What the terminal calls. Throws EventHeld when the event was kept but is not in the books.
    public SyncAcknowledgement Submit(DeviceIdentity actor, SyncEnvelope envelope)
    {
        try { return Accept(actor, envelope); }
        // A conflicting content or an unknown version is not an event that this store can keep.
        catch (Exception ex) when (Refusal(ex) is { } code && code is not (SyncCodes.ContentMismatch or SyncCodes.UnsupportedEvent)) { return Keep(actor, envelope); }
    }

    private SyncAcknowledgement Keep(DeviceIdentity actor, SyncEnvelope envelope)
    {
        using var db = open(); using var tx = CloudScope.Store(db, actor.TenantId, actor.StoreId);
        LockStore(db, tx, actor.TenantId, actor.StoreId);
        var (write, last) = Device(db, tx, actor);
        if (!write) throw new AccessDenied();
        if (Acknowledged(db, tx, envelope, out _) is { } receipt) return receipt;
        var scope = Scope(actor.TenantId, actor.StoreId);
        var known = Read(db, tx, scope, envelope.EventId);
        if (known != null && !CryptographicOperations.FixedTimeEquals(known.Hash, Content(envelope)))
        {
            if (Scalar(db, tx, "SELECT 1 FROM cloud_review_steps WHERE tenant_id=@tenant AND store_id=@store AND event_id=@event AND action='ContentConflict' LIMIT 1", [.. scope, ("event", envelope.EventId)]) == null)
            { Step(db, tx, scope, known, "ContentConflict", SyncCodes.ContentMismatch); tx.Commit(); }
            throw new OperationConflict("EventId ya recibido con otro contenido.", SyncCodes.ContentMismatch);
        }
        if (known == null || (known.DeviceId, known.Sequence) != (envelope.DeviceId, envelope.Sequence))
        {
            // The queue of this writer has no gaps: the next event is the one after the last kept or accepted.
            var tail = Scalar(db, tx, $"SELECT max(sequence) FROM cloud_reviews WHERE tenant_id=@tenant AND store_id=@store AND device_id=@device AND state IN {Open}",
                [.. scope, ("device", actor.DeviceId)]) as long? ?? last;
            if (envelope.Sequence != checked(Math.Max(tail, last) + 1)) throw new OperationConflict("Falta un evento anterior o se reutilizó una secuencia.", SyncCodes.SequenceConflict);
        }
        if (known == null) known = Insert(db, tx, scope, envelope);
        else if (known.DeviceId != envelope.DeviceId)
        {
            // Restored on another terminal. The original, its author and any decision stay; only its place in the queue is new.
            // One that a person closed as lost is not applied without asking again.
            var reopen = !ReviewStates.IsOpen(known.State);
            known = known with { DeviceId = envelope.DeviceId, Sequence = envelope.Sequence, State = reopen ? ReviewStates.RequiresReview : known.State, Decision = reopen ? null : known.Decision };
            known = Step(db, tx, scope, known, reopen ? "Reopened" : "MovedToNewWriter", known.Code);
        }
        Settle(db, tx, scope, actor.DeviceId, last);
        var now = Read(db, tx, scope, envelope.EventId)!;
        tx.Commit();
        return ReviewStates.IsOpen(now.State) ? throw new EventHeld(now.State, now.Code) : new(envelope.EventId, Review: now.State);
    }

    private static Held Insert(NpgsqlConnection db, NpgsqlTransaction tx, (string, object?)[] scope, SyncEnvelope envelope)
    {
        var (person, objection) = Objection(db, tx, envelope);
        var state = objection == null ? ReviewStates.Waiting : SyncCodes.NeedsDecision(objection) ? ReviewStates.RequiresReview : ReviewStates.Blocked;
        Execute(db, tx, """
            INSERT INTO cloud_reviews(tenant_id,store_id,event_id,source_device_id,device_id,sequence,kind,operator_id,envelope_json,content_hash,state,code)
            VALUES(@tenant,@store,@event,@device,@device,@sequence,@kind,@person,@json,@hash,@state,@code)
            """, [.. scope, ("event", envelope.EventId), ("device", envelope.DeviceId), ("sequence", envelope.Sequence), ("kind", envelope.Kind),
            ("person", person), ("json", JsonSerializer.Serialize(envelope)), ("hash", Content(envelope)), ("state", state), ("code", objection)]);
        return Step(db, tx, scope, Read(db, tx, scope, envelope.EventId)!, "Received", objection);
    }

    // Applies the queue in order until something needs a person. Each event has a savepoint, so a refusal leaves no trace in the books.
    private static void Settle(NpgsqlConnection db, NpgsqlTransaction tx, (string, object?)[] scope, Guid device, long last)
    {
        for (var i = 0; i < MaxDecisions && Next(db, tx, scope, device, last + 1) is { } next; i++)
        {
            tx.Save("review");
            string state; string? code = null;
            try
            {
                Apply(db, tx, next.Envelope, next.Decision != null);
                state = next.Decision switch { null => ReviewStates.Accepted, ReviewActions.Contest => ReviewStates.Contested, _ => ReviewStates.Regularized };
                last++;
            }
            catch (Exception ex) when (Refusal(ex) is { } refusal)
            {
                tx.Rollback("review");
                code = refusal; state = SyncCodes.NeedsDecision(refusal) ? ReviewStates.RequiresReview : ReviewStates.Blocked;
                if ((state, code) == (next.State, next.Code)) return; // Asked again: nothing new to write.
            }
            Step(db, tx, scope, next with { State = state, Code = code ?? next.Code }, code == null ? "Applied" : "Refused", code);
            if (code != null) return;
        }
    }

    public ReviewPage Decide(Membership admin, ReviewDecision request)
    {
        try { return Apply(admin, request); }
        catch (OperationConflict ex)
        {
            // The refused attempt was rolled back, so its trace needs its own transaction.
            using var db = open(); using var tx = CloudScope.Store(db, admin.TenantId, admin.StoreId);
            Trace(db, tx, admin, "ReviewRefused", request, new { ex.Code, Events = request.EventIds.Count }); tx.Commit();
            throw;
        }
    }

    private static void Trace(NpgsqlConnection db, NpgsqlTransaction tx, Membership admin, string action, ReviewDecision request, object details) =>
        CloudDirectory.AccountAudit(db, tx, new(admin.TenantId, admin.StoreId, admin.Id, admin.Uid), action, null, request.OperationId, details);

    private ReviewPage Apply(Membership admin, ReviewDecision request)
    {
        if (request is null || request.OperationId == Guid.Empty || request.EventIds is not { Count: > 0 and <= MaxDecisions } ids || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Count ||
            request.Action is not (ReviewActions.Examine or ReviewActions.Regularize or ReviewActions.Contest or ReviewActions.Close))
            throw new RuleViolation($"Decisión de conciliación inválida. Admite de 1 a {MaxDecisions} operaciones distintas.");
        if (request.ReferenceEventId != null && (request.Action != ReviewActions.Close || ids.Count != 1)) throw new RuleViolation("La referencia compensatoria se registra al cerrar una sola operación.");
        CashLedger.Reason(request.Reason, true);
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request with { EventIds = [.. ids.Order()] }));
        using var db = open(); using var tx = CloudScope.Store(db, admin.TenantId, admin.StoreId);
        LockStore(db, tx, admin.TenantId, admin.StoreId); RequireAdmin(db, tx, admin);
        var scope = Scope(admin.TenantId, admin.StoreId);
        using (var prior = Command(db, tx, "SELECT request_hash,actor_id FROM cloud_review_steps WHERE tenant_id=@tenant AND store_id=@store AND operation_id=@op LIMIT 1", [.. scope, ("op", request.OperationId)]))
        using (var reader = prior.ExecuteReader())
            if (reader.Read())
            {
                if (!CryptographicOperations.FixedTimeEquals((byte[])reader.GetValue(0), hash) || reader.GetGuid(1) != admin.Id)
                    throw new OperationConflict("OperationId ya utilizado con otra decisión.", SyncCodes.ContentMismatch);
                reader.Close();
                Trace(db, tx, admin, "ReviewRepeated", request, new { Events = ids.Count });
                var done = Items(db, tx, scope, "event_id=ANY(@ids)", ids.Count, ("ids", ids.ToArray()));
                tx.Commit();
                return new(done, null); // Already done: no new effect.
            }
        var (writer, last) = Writer(db, tx, scope);
        if (request.ReferenceEventId is { } reference) RequireCompensation(db, tx, scope, ids[0], reference);
        foreach (var held in ids.Select(id => Read(db, tx, scope, id) ?? throw new RuleViolation("La operación no está en conciliación.")).OrderBy(h => h.Sequence))
        {
            var lost = ReviewStates.IsOpen(held.State) && held.DeviceId != writer;
            var next = request.Action switch
            {
                ReviewActions.Examine when ReviewStates.IsOpen(held.State) || held.State == ReviewStates.Contested => held,
                ReviewActions.Regularize or ReviewActions.Contest when held is { State: ReviewStates.RequiresReview, Decision: null } =>
                    held with { State = ReviewStates.Decided, Decision = request.Action },
                ReviewActions.Close when held.State == ReviewStates.Contested || lost =>
                    held with { State = request.ReferenceEventId == null ? ReviewStates.Closed : ReviewStates.Compensated },
                _ => throw new OperationConflict(held.State == ReviewStates.Blocked
                    ? "La operación no concilia con los libros. Ninguna decisión puede aplicarla con seguridad; permanece conservada."
                    : "La operación ya fue resuelta o todavía no requiere esta decisión. Actualice la lista.", held.State == ReviewStates.Blocked ? held.Code : SyncCodes.AlreadyResolved)
            };
            Step(db, tx, scope, next, request.Action, held.Code, admin, request, hash);
        }
        Trace(db, tx, admin, "Review" + request.Action, request, new { Events = ids.Count });
        if (writer is { } device) Settle(db, tx, scope, device, last);
        var items = Items(db, tx, scope, "event_id=ANY(@ids)", ids.Count, ("ids", ids.ToArray()));
        tx.Commit();
        return new(items, null);
    }
    // A compensation is a later operation of this store that is already in the books and really moves money or goods back.
    private static void RequireCompensation(NpgsqlConnection db, NpgsqlTransaction tx, (string, object?)[] scope, Guid original, Guid reference)
    {
        using var command = Command(db, tx, """
            SELECT r.envelope_json,c.envelope_json FROM cloud_reviews r JOIN cloud_events c ON (c.tenant_id,c.store_id)=(r.tenant_id,r.store_id)
            LEFT JOIN cloud_events o ON (o.tenant_id,o.store_id,o.event_id)=(r.tenant_id,r.store_id,r.event_id)
            WHERE r.tenant_id=@tenant AND r.store_id=@store AND r.event_id=@event AND c.event_id=@reference AND c.cursor>COALESCE(o.cursor,0)
            """, [.. scope, ("event", original), ("reference", reference)]);
        using var reader = command.ExecuteReader();
        var valid = reader.Read();
        if (valid)
        {
            var first = Facts(JsonSerializer.Deserialize<SyncEnvelope>(reader.GetString(0))!); var second = JsonSerializer.Deserialize<SyncEnvelope>(reader.GetString(1))!;
            valid = second.Kind switch
            {
                SaleAdjustments.Returned or SaleAdjustments.Voided => first.Sale != null && first.Sale == Facts(second).Sale,
                CashLedger.Moved or Inventory.Event => true,
                _ => false
            };
        }
        if (!valid) throw new RuleViolation("La referencia debe ser una devolución, anulación o ajuste posterior ya aceptado y, si es de una venta, de la misma venta.");
    }

    public ReviewPage Reviews(Membership admin, bool all, long after, int limit = 100)
    {
        if (after < 0) throw new RuleViolation("Página inválida.");
        using var db = open(); using var tx = CloudScope.Store(db, admin.TenantId, admin.StoreId, System.Data.IsolationLevel.RepeatableRead);
        RequireAdmin(db, tx, admin);
        var items = Items(db, tx, Scope(admin.TenantId, admin.StoreId),
            "number>@after" + (all ? "" : $" AND (state='Contested' OR state IN {Open})"), limit, ("after", after));
        return new(items, items.Count == limit ? items[^1].Number : null);
    }
    public ReviewHealth Health(Membership admin)
    {
        using var db = open(); using var tx = CloudScope.Store(db, admin.TenantId, admin.StoreId, System.Data.IsolationLevel.RepeatableRead);
        RequireAdmin(db, tx, admin);
        using var command = Command(db, tx, $"""
            SELECT count(*) FILTER (WHERE state IN {Open}), count(*) FILTER (WHERE state='RequiresReview'), count(*) FILTER (WHERE state='Blocked'),
                count(*) FILTER (WHERE state='Contested'), min(received_at) FILTER (WHERE state IN {Open}),
                (SELECT max(accepted_at) FROM cloud_events WHERE tenant_id=@tenant AND store_id=@store), (SELECT count(*) FROM cloud_events WHERE tenant_id=@tenant AND store_id=@store),
                (SELECT count(DISTINCT operation_id) FROM cloud_review_steps WHERE tenant_id=@tenant AND store_id=@store)
            FROM cloud_reviews WHERE tenant_id=@tenant AND store_id=@store
            """, Scope(admin.TenantId, admin.StoreId));
        using var reader = command.ExecuteReader(); reader.Read();
        DateTimeOffset? Time(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), Time(4), Time(5), reader.GetInt64(6), reader.GetInt64(7));
    }

    private static List<ReviewItem> Items(NpgsqlConnection db, NpgsqlTransaction tx, (string, object?)[] scope, string filter, int limit, params (string, object?)[] values)
    {
        var history = new Dictionary<Guid, List<ReviewStep>>(); var rows = new List<ReviewItem>();
        using (var command = Command(db, tx, $"""
            SELECT r.number,r.event_id,r.state,r.code,r.operator_id,m.display_name,r.source_device_id,COALESCE(d.active AND d.can_write,false),r.sequence,r.received_at,r.envelope_json,
                (SELECT max(a.recorded_at) FROM cloud_account_audit a WHERE a.tenant_id=r.tenant_id AND a.store_id=r.store_id AND a.subject_id=r.operator_id::text
                    AND a.action IN ('UserRoleOrStatusChanged','PasswordChangeRequired')),
                (SELECT p.event_id FROM cloud_reviews p WHERE p.tenant_id=r.tenant_id AND p.store_id=r.store_id AND p.device_id=r.device_id AND p.sequence=r.sequence-1 AND p.state IN {Open}),
                (SELECT count(*) FROM cloud_reviews n WHERE n.tenant_id=r.tenant_id AND n.store_id=r.store_id AND n.device_id=r.device_id AND n.sequence>r.sequence AND n.state IN {Open})
            FROM (SELECT * FROM cloud_reviews WHERE tenant_id=@tenant AND store_id=@store AND {filter} ORDER BY number LIMIT @limit) r
            JOIN cloud_devices d ON (d.tenant_id,d.store_id,d.device_id)=(r.tenant_id,r.store_id,r.device_id)
            LEFT JOIN cloud_memberships m ON (m.tenant_id,m.store_id,m.operator_id)=(r.tenant_id,r.store_id,r.operator_id::text) ORDER BY r.number
            """, [.. scope, ("limit", limit), .. values]))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var envelope = JsonSerializer.Deserialize<SyncEnvelope>(reader.GetString(10))!; var facts = Facts(envelope); var state = reader.GetString(2);
                var steps = history[reader.GetGuid(1)] = [];
                rows.Add(new(reader.GetInt64(0), envelope.EventId, envelope.Kind, state, reader.IsDBNull(3) ? null : reader.GetString(3), Explain(reader.IsDBNull(3) ? null : reader.GetString(3), ReviewStates.IsOpen(state) && !reader.GetBoolean(7)),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(11) ? null : DateTimeOffset.Parse(reader.GetString(11), System.Globalization.CultureInfo.InvariantCulture), reader.GetGuid(6), reader.GetBoolean(7), reader.GetInt64(8),
                    envelope.CreatedAtUtc, reader.GetFieldValue<DateTimeOffset>(9), facts.Amount, "GTQ", facts.Shift, facts.Sale, facts.Products, facts.Payment, facts.Refund,
                    reader.IsDBNull(12) ? null : reader.GetGuid(12), ReviewStates.IsOpen(state) ? reader.GetInt64(13) : 0, steps));
            }
        using (var command = Command(db, tx, """
            SELECT s.event_id,s.step,s.action,s.actor_id,m.display_name,s.code,s.reason,s.operation_id,s.reference_event_id,s.at_utc FROM cloud_review_steps s
            LEFT JOIN cloud_memberships m ON (m.tenant_id,m.store_id,m.operator_id)=(s.tenant_id,s.store_id,s.actor_id::text)
            WHERE s.tenant_id=@tenant AND s.store_id=@store AND s.event_id=ANY(@ids) ORDER BY s.step
            """, [.. scope, ("ids", history.Keys.ToArray())]))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                history[reader.GetGuid(0)].Add(new(reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetGuid(7),
                    reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.GetFieldValue<DateTimeOffset>(9)));
        return rows;
    }

    private sealed record Fact(Guid? Person, long? Amount, Guid? Shift, Guid? Sale, List<ReviewProduct> Products, PaymentInput? Payment, RefundInput? Refund, CashEntry? Cash);
    // Only for people to read. The books are always computed from the event by the ordinary validation.
    private static Fact Facts(SyncEnvelope envelope)
    {
        try
        {
            switch (envelope.Kind)
            {
                case "SaleCompleted" or CashLedger.Paid:
                    var sale = BusinessEvents.Payload<SaleCompletedPayload>(envelope);
                    return new(sale.OperatorId, sale.Sale.TotalMinor, sale.Sale.ShiftId, sale.Sale.SaleId,
                        [.. sale.Lines.Select(l => new ReviewProduct(l.ProductId, l.Name, l.Unit, l.Quantity, -l.QuantityBase, l.TotalMinor))], sale.Cash?.Payment, null, sale.Cash);
                case SaleAdjustments.Returned or SaleAdjustments.Voided:
                    var back = BusinessEvents.Payload<SaleAdjustment>(envelope);
                    return new(back.Cash.OperatorId, back.TotalMinor, back.Cash.Shift.ShiftId, back.SaleId,
                        [.. back.Lines.Select(l => new ReviewProduct(l.ProductId, null, l.Item.Unit, l.Item.Quantity, l.Item.Restock ? l.QuantityBase : 0, l.RefundMinor))], null, back.Cash.Refund?.Amounts, back.Cash);
                case CashLedger.Opened or CashLedger.Counted or CashLedger.Closed or CashLedger.Moved:
                    var cash = BusinessEvents.Payload<CashEntry>(envelope);
                    return new(cash.OperatorId, cash.Movement?.AmountMinor ?? cash.Count?.CountedMinor ?? cash.Shift.OpeningMinor, cash.Shift.ShiftId, null, [], null, null, cash);
                case Inventory.Event:
                    var doc = BusinessEvents.Payload<InventoryDocument>(envelope);
                    return new(doc.OperatorId, doc.TotalCostMinor, null, null, [.. doc.Lines.Select(l => new ReviewProduct(l.ProductId, null, l.Unit, l.Quantity, l.DeltaBase, l.CostMinor))], null, null, null);
                case ProductImages.Event:
                    var image = ProductImages.Read(envelope);
                    return new(image.OperatorId, null, null, null, [new(image.ProductId, null, null, 0, 0, null)], null, null, null);
                case "ProductRegistered":
                    var product = BusinessEvents.Payload<ProductView>(envelope);
                    return new(null, null, null, null, [new(product.Id, product.Name, product.BaseUnit, 0, product.StockBase, null)], null, null, null);
            }
        }
        catch (Exception ex) when (ex is RuleViolation or OperationConflict or NullReferenceException or ArgumentNullException) { } // Shown without details; it cannot be applied either.
        return new(null, null, null, null, [], null, null, null);
    }
    // Tells the administrator beforehand which events behind the first one will also need a decision. The real check happens when it is applied.
    private static (Guid? Person, string? Code) Objection(NpgsqlConnection db, NpgsqlTransaction tx, SyncEnvelope envelope)
    {
        var facts = Facts(envelope);
        if (facts.Person is not { } person) return (null, null);
        try
        {
            var current = Permission(db, tx, envelope, person);
            if (envelope.Kind is Inventory.Event or ProductImages.Event or SaleAdjustments.Returned or SaleAdjustments.Voided)
            { if (current.Role != OperatorRole.Admin) return (person, SyncCodes.RoleChanged); }
            else if (facts.Cash != null)
                CashLedger.RequireCurrent(envelope.Kind, facts.Cash, envelope.Kind == CashLedger.Paid ? BusinessEvents.Payload<SaleCompletedPayload>(envelope) : null, current);
            return (person, null);
        }
        catch (OperationConflict ex) when (ex.Code != null) { return (person, ex.Code); }
        catch (Exception ex) when (Refusal(ex) != null) { return (person, null); }
    }

    // The identity of an operation is its business content. The terminal and its counter change when a backup is recovered.
    private static byte[] Content(SyncEnvelope envelope) => BusinessEvents.Hash(envelope with { DeviceId = Guid.Empty, Sequence = 0 });
    private static string? Refusal(Exception ex) => ex switch
    {
        OperationConflict conflict => conflict.Code ?? SyncCodes.LedgerMismatch,
        RuleViolation rule => rule.Code ?? SyncCodes.LedgerMismatch,
        OverflowException or JsonException or PostgresException { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation } => SyncCodes.LedgerMismatch,
        _ => null
    };
    private static string? Explain(string? code, bool lost) => lost ? "El equipo que la envió ya no es el escritor de la sucursal. Recupere su respaldo o ciérrela con justificación." : code switch
    {
        SyncCodes.OperatorRevoked => "Quien la registró está desactivado.",
        SyncCodes.PasswordPending => "Quien la registró debe cambiar su contraseña.",
        SyncCodes.RoleChanged => "El rol actual de quien la registró no permite esta operación.",
        SyncCodes.DiscountLimit => "El descuento supera el límite actual de quien la registró.",
        SyncCodes.OperatorUnknown => "Quien la registró nunca perteneció a esta sucursal. No se puede regularizar.",
        SyncCodes.LedgerMismatch => "Los importes, existencias o movimientos no concilian con los libros. No se puede regularizar.",
        _ => null
    };

    private static (Guid? Device, long Last) Writer(NpgsqlConnection db, NpgsqlTransaction tx, (string, object?)[] scope)
    {
        using var command = Command(db, tx, "SELECT device_id,last_sequence FROM cloud_devices WHERE tenant_id=@tenant AND store_id=@store AND active AND can_write", scope);
        using var reader = command.ExecuteReader(); return reader.Read() ? (reader.GetGuid(0), reader.GetInt64(1)) : (null, 0);
    }
    private static Held? Read(NpgsqlConnection db, NpgsqlTransaction tx, (string, object?)[] scope, Guid id) =>
        ReadHeld(db, tx, "event_id=@event", [.. scope, ("event", id)]);
    private static Held? Next(NpgsqlConnection db, NpgsqlTransaction tx, (string, object?)[] scope, Guid device, long sequence) =>
        ReadHeld(db, tx, $"device_id=@device AND sequence=@sequence AND state IN {Open}", [.. scope, ("device", device), ("sequence", sequence)]);
    private static Held? ReadHeld(NpgsqlConnection db, NpgsqlTransaction tx, string filter, (string, object?)[] values)
    {
        using var command = Command(db, tx, "SELECT event_id,device_id,sequence,envelope_json,content_hash,state,code,decision,steps FROM cloud_reviews WHERE tenant_id=@tenant AND store_id=@store AND " + filter, values);
        using var reader = command.ExecuteReader();
        return !reader.Read() ? null : new(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), JsonSerializer.Deserialize<SyncEnvelope>(reader.GetString(3))!, (byte[])reader.GetValue(4),
            reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt32(8));
    }
    // One transition: the row and its history line. The primary key of the line rejects a second writer of the same step.
    private static Held Step(NpgsqlConnection db, NpgsqlTransaction tx, (string, object?)[] scope, Held held, string action, string? code,
        Membership? admin = null, ReviewDecision? request = null, byte[]? hash = null)
    {
        held = held with { Steps = held.Steps + 1 };
        Execute(db, tx, """
            INSERT INTO cloud_review_steps(tenant_id,store_id,event_id,step,action,actor_id,actor_uid,code,reason,operation_id,request_hash,reference_event_id)
            VALUES(@tenant,@store,@event,@step,@action,@actor,@uid,@code,@reason,@op,@hash,@reference)
            """, [.. scope, ("event", held.EventId), ("step", held.Steps), ("action", action), ("actor", admin?.Id), ("uid", admin?.Uid), ("code", code),
            ("reason", request?.Reason), ("op", request?.OperationId), ("hash", hash), ("reference", request?.ReferenceEventId)]);
        if (Execute(db, tx, """
            UPDATE cloud_reviews SET device_id=@device,sequence=@sequence,state=@state,code=@code,decision=@decision,steps=@step
            WHERE tenant_id=@tenant AND store_id=@store AND event_id=@event AND steps=@step-1
            """, [.. scope, ("event", held.EventId), ("device", held.DeviceId), ("sequence", held.Sequence), ("state", held.State), ("code", held.Code), ("decision", held.Decision), ("step", held.Steps)]) != 1)
            throw new OperationConflict("La conciliación cambió. Actualice la lista.", SyncCodes.AlreadyResolved);
        return held;
    }
}
