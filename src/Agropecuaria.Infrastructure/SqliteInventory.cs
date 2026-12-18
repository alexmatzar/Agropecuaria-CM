using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed partial class SqlitePosStore
{
    private static void InitializeInventory(SqliteConnection db, SqliteTransaction tx) => Execute(db, tx, """
        CREATE TABLE inventory_documents (
            sequence INTEGER PRIMARY KEY, operation_id TEXT NOT NULL UNIQUE, supplier_key TEXT, reference_key TEXT,
            document_json TEXT NOT NULL, UNIQUE(supplier_key,reference_key)
        ) STRICT;
        PRAGMA user_version=5;
        """);

    public InventoryDocument RecordInventory(InventoryRequest request, OperatorIdentity actor)
    {
        if (actor is not { Role: OperatorRole.Admin, MustChangePassword: false }) throw new AccessDenied();
        RequireId(request.OperationId);
        return Transact<InventoryDocument>(request.OperationId, Inventory.Event, request, (db, tx, now) =>
        {
            var doc = Inventory.Build(request, actor.Id, now, id => InventoryBalance(db, tx, id));
            SaveInventory(db, tx, doc);
            return (doc, doc);
        }, actor);
    }

    private static (ProductDimension, long) InventoryBalance(SqliteConnection db, SqliteTransaction tx, Guid id)
    {
        using var cmd = Command(db, tx, "SELECT dimension,stock_base FROM products WHERE id=$id", ("$id", id.ToString()));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new RuleViolation("Producto de inventario inexistente.");
        return (Parse<ProductDimension>(reader.GetString(0)), reader.GetInt64(1));
    }

    private static InventoryDocument ReplayInventory(SqliteConnection db, SqliteTransaction tx, SyncEnvelope envelope)
    {
        var doc = Inventory.Validate(envelope, id => InventoryBalance(db, tx, id));
        SaveInventory(db, tx, doc);
        return doc;
    }

    private static void SaveInventory(SqliteConnection db, SqliteTransaction tx, InventoryDocument doc)
    {
        if (Execute(db, tx, """
            INSERT INTO inventory_documents(operation_id,supplier_key,reference_key,document_json)
            VALUES($id,$supplier,$reference,$json) ON CONFLICT(supplier_key,reference_key) DO NOTHING
            """, ("$id", doc.OperationId.ToString()), ("$supplier", (object?)Inventory.PurchaseKey(doc.Supplier) ?? DBNull.Value),
            ("$reference", (object?)Inventory.PurchaseKey(doc.Reference) ?? DBNull.Value), ("$json", JsonSerializer.Serialize(doc))) != 1)
            throw new OperationConflict("La referencia ya está registrada para ese proveedor.");
        foreach (var line in doc.Lines)
        {
            if (Execute(db, tx, "UPDATE products SET stock_base=$after WHERE id=$id AND stock_base=$before",
                ("$after", line.AfterBase), ("$id", line.ProductId.ToString()), ("$before", line.BeforeBase)) != 1)
                throw new OperationConflict("El saldo cambió durante el movimiento.");
            Movement(db, tx, doc.OperationId, line.ProductId, line.DeltaBase, doc.Kind, doc.RecordedAtUtc);
        }
    }

    public IReadOnlyList<InventoryDocument> ListInventory(OperatorIdentity actor, int limit = 100)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        RequireAdmin(db, tx, actor);
        if (Scalar(db, tx, "SELECT ready FROM replication_state WHERE singleton=1") is 0L)
            throw new OperationConflict("Restauración de inventario pendiente.");
        using var cmd = Command(db, tx, "SELECT document_json FROM inventory_documents ORDER BY sequence DESC LIMIT $limit",
            ("$limit", Math.Clamp(limit, 1, 100)));
        using var reader = cmd.ExecuteReader();
        var result = new List<InventoryDocument>();
        while (reader.Read()) result.Add(JsonSerializer.Deserialize<InventoryDocument>(reader.GetString(0))!);
        return result;
    }
}
