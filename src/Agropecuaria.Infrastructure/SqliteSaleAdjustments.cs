using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed partial class SqlitePosStore
{
    private static void InitializeAdjustments(SqliteConnection db, SqliteTransaction tx) => Execute(db, tx, """
        ALTER TABLE operators ADD COLUMN max_discount_bps INTEGER NOT NULL DEFAULT 0 CHECK(max_discount_bps BETWEEN 0 AND 10000);
        ALTER TABLE sales ADD COLUMN discount_minor INTEGER NOT NULL DEFAULT 0 CHECK(discount_minor>=0);
        ALTER TABLE sales ADD COLUMN discount_json TEXT;
        CREATE TABLE sale_adjustments (
            sequence INTEGER PRIMARY KEY, operation_id TEXT NOT NULL UNIQUE REFERENCES cash_entries(operation_id),
            sale_id TEXT NOT NULL REFERENCES sales(id), document_json TEXT NOT NULL
        ) STRICT;
        CREATE INDEX ix_adjustments_sale ON sale_adjustments(sale_id,sequence);
        PRAGMA user_version=7;
        """);

    private static void SaveDiscount(SqliteConnection db, SqliteTransaction tx, SaleResult sale, DiscountPlan? discount)
    {
        if (discount == null) return;
        Execute(db, tx, "UPDATE sales SET discount_minor=$amount,discount_json=$json WHERE id=$id",
            ("$amount", sale.DiscountMinor), ("$json", JsonSerializer.Serialize(discount)), ("$id", sale.SaleId.ToString()));
    }

    private static SaleDetails Receipt(SqliteConnection db, SqliteTransaction tx, Guid saleId)
    {
        using var original = Command(db, tx, """
            SELECT s.total_minor,s.discount_minor,s.discount_json,e.entry_json,l.product_id,l.product_name,
                   l.unit,l.quantity,l.quantity_base,l.unit_price_minor,l.total_minor
            FROM sales s JOIN sale_lines l ON l.sale_id=s.id JOIN cash_entries e ON e.sale_id=s.id
            WHERE s.id=$id ORDER BY l.line_number
            """, ("$id", saleId.ToString()));
        using var history = Command(db, tx, """
            SELECT document_json FROM sale_adjustments WHERE sale_id=$id ORDER BY sequence
            """, ("$id", saleId.ToString()));
        return ReceiptReader.Read(saleId, original, history);
    }

    public SaleDetails SaleDetails(Guid saleId, OperatorIdentity actor)
    {
        RequireId(saleId);
        if (actor?.Role != OperatorRole.Admin) throw new AccessDenied();
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        RequireCashRead(db, tx, actor);
        return Receipt(db, tx, saleId);
    }

    public ReturnQuote QuoteReturn(Guid saleId, List<ReturnItem> lines, OperatorIdentity actor) =>
        SaleAdjustments.Quote(SaleDetails(saleId, actor), lines, false);

    public SaleAdjustment AdjustSale(Guid saleId, SaleAdjustmentRequest request, OperatorIdentity actor, bool voidSale)
    {
        if (actor?.Role != OperatorRole.Admin) throw new AccessDenied();
        RequireId(saleId); RequireId(request.OperationId); RequireId(request.ShiftId);
        var kind = voidSale ? SaleAdjustments.Voided : SaleAdjustments.Returned;
        return Transact<SaleAdjustment>(request.OperationId, kind, new { SaleId = saleId, Request = request }, (db, tx, now) =>
        {
            var doc = SaleAdjustments.Build(Receipt(db, tx, saleId), ActiveShift(db, tx), request, voidSale,
                actor.Id, actor.Role, now);
            SaveAdjustment(db, tx, doc);
            return (doc, doc);
        }, actor);
    }

    private static SaleAdjustment ReplayAdjustment(SqliteConnection db, SqliteTransaction tx, SyncEnvelope envelope)
    {
        var doc = SaleAdjustments.Validate(envelope, ActiveShift(db, tx), id => Receipt(db, tx, id), null);
        SaveAdjustment(db, tx, doc);
        return doc;
    }

    private static void SaveAdjustment(SqliteConnection db, SqliteTransaction tx, SaleAdjustment doc)
    {
        SaveCash(db, tx, doc.Cash);
        Execute(db, tx, """
            INSERT INTO sale_adjustments(operation_id,sale_id,document_json) VALUES($op,$sale,$json)
            """, ("$op", doc.Cash.OperationId.ToString()), ("$sale", doc.SaleId.ToString()), ("$json", JsonSerializer.Serialize(doc)));
        foreach (var line in doc.Lines.Where(l => l.Item.Restock))
        {
            if (Execute(db, tx, """
                UPDATE products SET stock_base=stock_base+$qty WHERE id=$id AND stock_base<=$max
                """, ("$qty", line.QuantityBase), ("$max", long.MaxValue - line.QuantityBase),
                ("$id", line.ProductId.ToString())) != 1)
                throw new OperationConflict("No se pudo reintegrar el producto al inventario.");
            Movement(db, tx, doc.Cash.OperationId, line.ProductId, line.QuantityBase, doc.Cash.Kind, doc.Cash.RecordedAtUtc);
        }
    }
}
