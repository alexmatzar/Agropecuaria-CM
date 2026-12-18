using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;

namespace Agropecuaria.Infrastructure;

// Both engines supply the same ordered result shape inside their current transaction.
// Read the original sale and its payment, never today's catalog price.
public static class ReceiptReader
{
    public static SaleDetails Read(Guid saleId, DbCommand original, DbCommand adjustments)
    {
        long total, discount;
        DiscountPlan? plan;
        CashEntry paid;
        List<SaleLineSnapshot> lines = [];
        using (var reader = original.ExecuteReader())
        {
            if (!reader.Read()) throw new OperationConflict("Venta inexistente o sin un cobro verificable.");
            total = reader.GetInt64(0);
            discount = reader.GetInt64(1);
            plan = reader.IsDBNull(2) ? null : JsonSerializer.Deserialize<DiscountPlan>(reader.GetString(2));
            paid = JsonSerializer.Deserialize<CashEntry>(reader.GetString(3))!;
            do
            {
                lines.Add(new(Guid.Parse(reader.GetString(4)), reader.GetString(5), reader.GetString(6),
                    decimal.Parse(reader.GetString(7), CultureInfo.InvariantCulture), reader.GetInt64(8),
                    reader.GetInt64(9), reader.GetInt64(10)));
            } while (reader.Read());
        }
        List<SaleAdjustment> history = [];
        using (var reader = adjustments.ExecuteReader())
            while (reader.Read()) history.Add(JsonSerializer.Deserialize<SaleAdjustment>(reader.GetString(0))!);
        return SaleAdjustments.Details(saleId, paid, total, discount, plan, lines, history);
    }
}
