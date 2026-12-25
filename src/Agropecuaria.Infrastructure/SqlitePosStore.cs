using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

// Null keys are reserved for legacy/unit fixtures. LocalApi always supplies a key.
public sealed partial class SqlitePosStore(string databasePath, InstallationIdentity identity,
    byte[]? databaseKey = null, TimeProvider? timeProvider = null, bool existingOnly = false) : IPosStore, IOutbox, IOperatorAccounts, ICloudSessionCache
{
    // Raised after commit so a sale never waits for the network.
    public SyncSignal EventsCommitted { get; } = new();
    public SyncSignal PageApplied { get; } = new();
    private SqliteConnection Open() => SqliteDatabase.Open(databasePath, databaseKey, existingOnly: existingOnly);

    public void Initialize()
    {
        if (existingOnly) { RequireExistingInstallation(); LoadClock(); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        using var connection = Open();
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;";
            pragma.ExecuteNonQuery();
        }
        using var transaction = connection.BeginTransaction();
        var version = Convert.ToInt32(Scalar(connection, transaction, "PRAGMA user_version;"), CultureInfo.InvariantCulture);
        if (version > SchemaVersion) throw new InvalidOperationException("Esquema más reciente que esta aplicación.");
        if (version == 0)
        {
            Execute(connection, transaction, """
                CREATE TABLE installation (
                    singleton INTEGER PRIMARY KEY CHECK(singleton=1), identity_json TEXT NOT NULL
                ) STRICT;
                CREATE TABLE products (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, dimension TEXT NOT NULL,
                    stock_base INTEGER NOT NULL CHECK(stock_base>=0)
                ) STRICT;
                CREATE TABLE prices (
                    product_id TEXT NOT NULL REFERENCES products(id), unit TEXT NOT NULL,
                    unit_price_minor INTEGER NOT NULL CHECK(unit_price_minor>=0),
                    PRIMARY KEY(product_id,unit)
                ) STRICT;
                CREATE TABLE operations (
                    id TEXT PRIMARY KEY, kind TEXT NOT NULL, request_hash TEXT NOT NULL, result_json TEXT NOT NULL
                ) STRICT;
                CREATE TABLE sales (
                    id TEXT PRIMARY KEY, total_minor INTEGER NOT NULL CHECK(total_minor>=0),
                    currency TEXT NOT NULL, recorded_at TEXT NOT NULL
                ) STRICT;
                CREATE TABLE sale_lines (
                    sale_id TEXT NOT NULL REFERENCES sales(id), line_number INTEGER NOT NULL,
                    product_id TEXT NOT NULL REFERENCES products(id), product_name TEXT NOT NULL,
                    unit TEXT NOT NULL, quantity TEXT NOT NULL, quantity_base INTEGER NOT NULL CHECK(quantity_base>0),
                    unit_price_minor INTEGER NOT NULL CHECK(unit_price_minor>=0),
                    total_minor INTEGER NOT NULL CHECK(total_minor>=0), PRIMARY KEY(sale_id,line_number)
                ) STRICT;
                CREATE TABLE inventory_movements (
                    id TEXT PRIMARY KEY, operation_id TEXT NOT NULL, product_id TEXT NOT NULL REFERENCES products(id),
                    delta_base INTEGER NOT NULL CHECK(delta_base<>0), reason TEXT NOT NULL, recorded_at TEXT NOT NULL
                ) STRICT;
                CREATE TABLE outbox (
                    sequence INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT NOT NULL UNIQUE,
                    kind TEXT NOT NULL, payload TEXT NOT NULL, created_at TEXT NOT NULL, acknowledged_at TEXT
                ) STRICT;
                CREATE INDEX ix_outbox_pending ON outbox(sequence) WHERE acknowledged_at IS NULL;
                PRAGMA user_version=1;
                """);
            Execute(connection, transaction, "INSERT INTO installation VALUES(1,$identity)",
                ("$identity", JsonSerializer.Serialize(identity)));
        }
        var saved = (string)Scalar(connection, transaction, "SELECT identity_json FROM installation WHERE singleton=1")!;
        if (JsonSerializer.Deserialize<InstallationIdentity>(saved) != identity)
            throw new InvalidOperationException("La identidad de la instalación no coincide con la base de datos.");
        if (version < 2) InitializeSecurity(connection, transaction);
        if (version < 3) InitializeCloudSecurity(connection, transaction);
        if (version < 4) InitializeReplication(connection, transaction);
        if (version < 5) InitializeInventory(connection, transaction);
        if (version < 6) InitializeCash(connection, transaction);
        if (version < 7) InitializeAdjustments(connection, transaction);
        if (version < 8) InitializeRecovery(connection, transaction);
        if (version < 9) InitializeImages(connection, transaction);
        if (version < 10) InitializeReviews(connection, transaction);
        transaction.Commit(); LoadClock();
    }

    public ProductView CreateProduct(CreateProductRequest request, OperatorIdentity? actor = null)
    {
        RequireId(request.OperationId); RequireId(request.ProductId);
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200)
            throw new RuleViolation("Nombre de producto inválido.");
        var dimension = Parse<ProductDimension>(request.Dimension);
        Quantities.ToBase(dimension, Parse<SaleUnit>(request.OpeningUnit), 1);
        var stock = request.OpeningQuantity == 0 ? 0 : Quantities.ToBase(dimension, Parse<SaleUnit>(request.OpeningUnit), request.OpeningQuantity);
        BusinessEvents.ValidateDetails(request.Details);
        if (request.Prices is not { Count: > 0 and <= 6 }) throw new RuleViolation("Debe configurar precios de venta.");
        var prices = request.Prices.Select(p =>
        {
            if (p is null || p.UnitPriceMinor < 0) throw new RuleViolation("Precio inválido.");
            var unit = Parse<SaleUnit>(p.Unit);
            Quantities.ToBase(dimension, unit, 1);
            return new PriceInput(unit.ToString(), p.UnitPriceMinor);
        }).ToList();
        if (prices.Select(p => p.Unit).Distinct().Count() != prices.Count) throw new RuleViolation("Unidad de precio duplicada.");

        return Transact(request.OperationId, "ProductRegistered", request, (connection, transaction, now) =>
        {
            if (Scalar(connection, transaction, "SELECT id FROM products WHERE id=$id", ("$id", request.ProductId.ToString())) != null)
                throw new OperationConflict("El producto ya existe.");
            Execute(connection, transaction, "INSERT INTO products VALUES($id,$name,$dimension,$stock)",
                ("$id", request.ProductId.ToString()), ("$name", request.Name.Trim()),
                ("$dimension", dimension.ToString()), ("$stock", stock));
            foreach (var price in prices)
                Execute(connection, transaction, "INSERT INTO prices VALUES($id,$unit,$price)",
                    ("$id", request.ProductId.ToString()), ("$unit", price.Unit), ("$price", price.UnitPriceMinor));
            WriteDetails(connection, transaction, request.ProductId, request.Details);
            if (stock != 0) Movement(connection, transaction, request.OperationId, request.ProductId, stock, "Opening", now);
            var result = new ProductView(request.ProductId, request.Name.Trim(), dimension.ToString(),
                dimension == ProductDimension.Weight ? "micro-pound" : "piece", stock, prices, request.Details);
            return (result, (object)result);
        }, actor);
    }

    public IReadOnlyList<ProductView> ListProducts()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var products = new List<ProductView>();
        using (var command = Command(connection, transaction, "SELECT p.id,p.name,p.dimension,p.stock_base,d.product_id,d.barcode,d.type,d.brand,d.description FROM products p LEFT JOIN product_details d ON d.product_id=p.id ORDER BY p.name,p.id"))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                products.Add(new ProductView(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                    reader.GetString(2) == "Weight" ? "micro-pound" : "piece", reader.GetInt64(3), [], reader.IsDBNull(4) ? null :
                    new ProductDetails(reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                        reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8))));
        foreach (var product in products)
        {
            using var command = Command(connection, transaction, "SELECT unit,unit_price_minor FROM prices WHERE product_id=$id ORDER BY unit",
                ("$id", product.Id.ToString()));
            using var reader = command.ExecuteReader();
            while (reader.Read()) product.Prices.Add(new PriceInput(reader.GetString(0), reader.GetInt64(1)));
        }
        transaction.Commit();
        return products;
    }

    private static List<SaleLineSnapshot> PriceLines(SqliteConnection connection, SqliteTransaction transaction,
        List<SaleLineInput> inputLines)
    {
        if (inputLines is not { Count: > 0 and <= 100 }) throw new RuleViolation("La venta requiere entre 1 y 100 líneas.");
        var snapshots = new List<SaleLineSnapshot>();
        for (int index = 0; index < inputLines.Count; index++)
        {
            var input = inputLines[index];
            if (input is null) throw new RuleViolation("Línea inválida.");
            RequireId(input.ProductId);
            var unit = Parse<SaleUnit>(input.Unit);
            string name; ProductDimension dimension; long price;
            using (var command = Command(connection, transaction, """
                SELECT p.name,p.dimension,v.unit_price_minor FROM products p JOIN prices v ON v.product_id=p.id
                WHERE p.id=$id AND v.unit=$unit
                """, ("$id", input.ProductId.ToString()), ("$unit", unit.ToString())))
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read()) throw new RuleViolation("Producto o precio de venta no encontrado.");
                name = reader.GetString(0); dimension = Parse<ProductDimension>(reader.GetString(1)); price = reader.GetInt64(2);
            }
            var quantityBase = Quantities.ToBase(dimension, unit, input.Quantity);
            var lineTotal = Quantities.LineTotalMinor(price, input.Quantity);
            snapshots.Add(new(input.ProductId, name, unit.ToString(), input.Quantity, quantityBase, price, lineTotal));
        }
        return snapshots;
    }

    public SaleQuote QuoteSale(QuoteSaleRequest request, OperatorIdentity actor)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        RequireCashRead(db, tx, actor);
        var quote = SalePricing.Price(PriceLines(db, tx, request.Lines), request.Discount);
        SalePricing.Authorize(quote, request.Discount, actor.Role, actor.MaxDiscountBasisPoints);
        return quote;
    }

    public SaleResult CompleteSale(CreateSaleRequest request, OperatorIdentity actor)
    {
        RequireId(request.OperationId);
        if (actor == null) throw new AccessDenied();
        RequireId(request.ShiftId);
        if (request.Payment == null) throw new RuleViolation("Falta el pago de la venta.");
        return Transact(request.OperationId, CashLedger.Paid, request, (db, tx, now) =>
        {
            var snapshots = PriceLines(db, tx, request.Lines);
            var quote = SalePricing.Price(snapshots, request.Discount);
            SalePricing.Authorize(quote, request.Discount, actor.Role, actor.MaxDiscountBasisPoints);
            var saleId = Guid.NewGuid();
            var entry = CashLedger.Pay(ActiveShift(db, tx), request.ShiftId, request.OperationId,
                actor.Id, now, saleId, quote.TotalMinor, request.Payment, actor.Role, quote.DiscountMinor, actor.MaxDiscountBasisPoints);
            var result = new SaleResult(saleId, quote.TotalMinor, identity.Currency, now, request.ShiftId, entry.ChangeMinor, quote.DiscountMinor);
            Execute(db, tx, """
                INSERT INTO sales(id,total_minor,currency,recorded_at,operator_id,source_operator_id)
                VALUES($id,$total,$currency,$time,$actor,$actor)
                """, ("$id", saleId.ToString()), ("$total", quote.TotalMinor), ("$currency", identity.Currency),
                ("$time", Timestamp(now)), ("$actor", actor.Id.ToString()));
            SaveDiscount(db, tx, result, request.Discount);
            for (int index = 0; index < snapshots.Count; index++)
            {
                var line = snapshots[index];
                var rows = Execute(db, tx, "UPDATE products SET stock_base=stock_base-$quantity WHERE id=$id AND stock_base >= $quantity",
                    ("$quantity", line.QuantityBase), ("$id", line.ProductId.ToString()));
                if (rows != 1) throw new RuleViolation("Existencias insuficientes.");
                Execute(db, tx, """
                    INSERT INTO sale_lines VALUES($sale,$line,$product,$name,$unit,$quantity,$base,$price,$total)
                    """, ("$sale", saleId.ToString()), ("$line", index), ("$product", line.ProductId.ToString()),
                    ("$name", line.Name), ("$unit", line.Unit), ("$quantity", line.Quantity.ToString(CultureInfo.InvariantCulture)),
                    ("$base", line.QuantityBase), ("$price", line.UnitPriceMinor), ("$total", line.TotalMinor));
                Movement(db, tx, request.OperationId, line.ProductId, -line.QuantityBase, "Sale", now);
            }
            SaveCash(db, tx, entry);
            return (result, (object)new SaleCompletedPayload(result, actor.Id, snapshots, entry, request.Discount));
        }, actor);
    }

    private T Transact<T>(Guid operationId, string kind, object request,
        Func<SqliteConnection, SqliteTransaction, DateTimeOffset, (T Result, object Payload)> body, OperatorIdentity? actor)
    {
        var cash = kind is SaleAdjustments.Returned or SaleAdjustments.Voided or CashLedger.Opened or CashLedger.Paid or CashLedger.Counted or CashLedger.Closed or CashLedger.Moved;
        if (cash)
        {
            if (actor == null) throw new AccessDenied();
            request = new { ActorId = actor.Id, actor.Role, Request = request };
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request,
            new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }))));
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        RequireWritable(connection, transaction);
        if (cash) RequireCashSession(connection, transaction, actor!);
        else if (actor != null) RequireAdmin(connection, transaction, actor);
        using (var command = Command(connection, transaction, "SELECT kind,request_hash,result_json FROM operations WHERE id=$id", ("$id", operationId.ToString())))
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (reader.GetString(0) != kind || reader.GetString(1) != hash)
                    throw new OperationConflict("OperationId ya utilizado con otra solicitud.");
                return JsonSerializer.Deserialize<T>(reader.GetString(2))!;
            }
        }
        var now = Now;
        var (result, payload) = body(connection, transaction, now);
        if (actor != null) AuditWrite(connection, transaction, actor.Id, kind, operationId, now);
        Execute(connection, transaction, "INSERT INTO operations VALUES($id,$kind,$hash,$result)",
            ("$id", operationId.ToString()), ("$kind", kind), ("$hash", hash), ("$result", JsonSerializer.Serialize(result)));
        var eventPayload = JsonSerializer.SerializeToNode(payload)!;
        eventPayload["OperationRequestHash"] = hash;
        var serializedPayload = eventPayload.ToJsonString();
        BusinessEvents.ValidateEnvelope(new(operationId, identity.TenantId, identity.StoreId, identity.DeviceId, 1, 1, kind, serializedPayload, now));
        Execute(connection, transaction, "INSERT INTO outbox(event_id,kind,payload,created_at) VALUES($id,$kind,$payload,$time)",
            ("$id", operationId.ToString()), ("$kind", kind), ("$payload", serializedPayload), ("$time", now.ToString("O")));
        transaction.Commit();
        EventsCommitted.Raise();
        return result;
    }

    public IReadOnlyList<SyncEnvelope> ReadPending(int limit) => ReadOutbox("", limit);
    public IReadOnlyList<SyncEnvelope> ReadUnreceived(int limit) => ReadOutbox("AND event_id NOT IN (SELECT event_id FROM event_reviews)", limit);
    private IReadOnlyList<SyncEnvelope> ReadOutbox(string filter, int limit)
    {
        using var connection = Open();
        using var command = Command(connection, null, $"SELECT sequence,event_id,kind,payload,created_at FROM outbox WHERE acknowledged_at IS NULL {filter} ORDER BY sequence LIMIT $limit", ("$limit", limit));
        using var reader = command.ExecuteReader();
        var events = new List<SyncEnvelope>();
        while (reader.Read()) events.Add(new SyncEnvelope(Guid.Parse(reader.GetString(1)), identity.TenantId, identity.StoreId,
            identity.DeviceId, reader.GetInt64(0), 1, reader.GetString(2), reader.GetString(3), DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture)));
        return events;
    }

    public long PendingCount()
    {
        using var connection = Open();
        return CountPending(connection, null);
    }
    public DateTimeOffset? LastSuccessUtc()
    {
        using var connection = Open();
        var result = Scalar(connection, null, "SELECT MAX(acknowledged_at) FROM outbox");
        return result is string text ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture) : null;
    }

    private static void Movement(SqliteConnection connection, SqliteTransaction transaction, Guid operationId,
        Guid productId, long delta, string reason, DateTimeOffset now) =>
        Execute(connection, transaction, "INSERT INTO inventory_movements VALUES($id,$operation,$product,$delta,$reason,$time)",
            ("$id", Guid.NewGuid().ToString()), ("$operation", operationId.ToString()), ("$product", productId.ToString()),
            ("$delta", delta), ("$reason", reason), ("$time", now.ToString("O")));

    private static void RequireId(Guid id)
    {
        if (id == Guid.Empty) throw new RuleViolation("Identificador vacío.");
    }
    private static T Parse<T>(string value) where T : struct, Enum =>
        Enum.TryParse<T>(value, true, out var result) && Enum.IsDefined(result)
            ? result : throw new RuleViolation($"Valor inválido de {typeof(T).Name}.");

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters); return command.ExecuteNonQuery();
    }
    private static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters); return command.ExecuteScalar();
    }
}
