using System.Text.Json;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Npgsql;

namespace Agropecuaria.Cloud.Infrastructure;

public sealed partial class CloudReplication
{
    private static SaleDetails Receipt(NpgsqlConnection db, NpgsqlTransaction tx, SyncEnvelope envelope, Guid saleId)
    {
        var scope = Scope(envelope.TenantId, envelope.StoreId);
        using var original = Command(db, tx, """
            SELECT s.total_minor,s.discount_minor,s.discount_json,e.entry_json::text,l.product_id::text,l.product_name,
                   l.unit,l.quantity::text,l.quantity_base,l.unit_price_minor,l.total_minor
            FROM cloud_sales s JOIN cloud_sale_lines l
            ON (l.tenant_id,l.store_id,l.sale_id)=(s.tenant_id,s.store_id,s.id)
            JOIN cloud_cash_entries e ON (e.tenant_id,e.store_id,e.sale_id)=(s.tenant_id,s.store_id,s.id)
            WHERE s.tenant_id=@tenant AND s.store_id=@store AND s.id=@id ORDER BY l.line_number
            """, [.. scope, ("id", saleId)]);
        using var history = Command(db, tx, """
            SELECT document_json::text FROM cloud_sale_adjustments
            WHERE tenant_id=@tenant AND store_id=@store AND sale_id=@id ORDER BY sequence
            """, [.. scope, ("id", saleId)]);
        return ReceiptReader.Read(saleId, original, history);
    }

    private static void SaveAdjustment(NpgsqlConnection db, NpgsqlTransaction tx, SyncEnvelope envelope, SaleAdjustment doc)
    {
        var scope = Scope(envelope.TenantId, envelope.StoreId);
        Execute(db, tx, """
            INSERT INTO cloud_sale_adjustments(tenant_id,store_id,operation_id,sale_id,document_json)
            VALUES(@tenant,@store,@op,@sale,CAST(@json AS jsonb))
            """, [.. scope, ("op", envelope.EventId), ("sale", doc.SaleId), ("json", JsonSerializer.Serialize(doc))]);
        for (var i = 0; i < doc.Lines.Count; i++)
        {
            var line = doc.Lines[i];
            if (!line.Item.Restock) continue;
            if (Execute(db, tx, """
                UPDATE cloud_products SET stock_base=stock_base+@qty
                WHERE tenant_id=@tenant AND store_id=@store AND id=@id AND stock_base<=@max
                """, [.. scope, ("qty", line.QuantityBase), ("max", long.MaxValue - line.QuantityBase), ("id", line.ProductId)]) != 1)
                throw new OperationConflict("No se pudo reintegrar el producto al inventario.");
            Movement(db, tx, envelope, i, line.ProductId, line.QuantityBase, envelope.Kind);
        }
    }
}
