using Agropecuaria.Contracts;
using Agropecuaria.Domain;

namespace Agropecuaria.Application;

public static class SalePricing
{
    // Exact positive ratios with half-cent ties rounded up. The intermediate product fits Int128.
    internal static long Share(long value, long numerator, long denominator) =>
        checked((long)(((Int128)value * numerator + denominator / 2) / denominator));

    private static long Amount(DiscountValue? value, long gross)
    {
        if (value == null || value.AmountMinor < 0 || value.BasisPoints is < 0 or >= 10000 ||
            (value.AmountMinor > 0) == (value.BasisPoints > 0))
            throw new RuleViolation("Indique un descuento por monto o por puntos básicos.");
        var amount = value.AmountMinor > 0 ? value.AmountMinor : Share(gross, value.BasisPoints, 10000);
        if (amount <= 0 || amount >= gross) throw new RuleViolation("Descuento fuera de rango para el importe.");
        return amount;
    }

    public static SaleQuote Price(List<SaleLineSnapshot> lines, DiscountPlan? plan)
    {
        var gross = lines.Sum(l => l.TotalMinor);
        var discounts = new long[lines.Count];
        if (plan != null)
        {
            CashLedger.Reason(plan.Reason, true);
            if (plan.Order == null && plan.Lines is not { Count: > 0 } || plan.Lines is { Count: > 100 })
                throw new RuleViolation("Faltan descuentos válidos.");
            foreach (var item in plan.Lines ?? [])
            {
                if (item == null || item.LineNumber < 1 || item.LineNumber > lines.Count || discounts[item.LineNumber - 1] != 0)
                    throw new RuleViolation("Línea de descuento inválida o repetida.");
                var index = item.LineNumber - 1;
                discounts[index] = Amount(item.Value, lines[index].TotalMinor);
            }
            if (plan.Order != null)
            {
                var subtotal = checked(gross - discounts.Sum());
                var order = Amount(plan.Order, subtotal);
                // Largest remainders, breaking ties by receipt order. Never lose a cent.
                var remainders = new long[lines.Count];
                var left = order;
                for (var i = 0; i < lines.Count; i++)
                {
                    var product = (Int128)(lines[i].TotalMinor - discounts[i]) * order;
                    var part = (long)(product / subtotal);
                    discounts[i] = checked(discounts[i] + part);
                    remainders[i] = (long)(product % subtotal);
                    left -= part;
                }
                foreach (var index in Enumerable.Range(0, lines.Count).OrderByDescending(i => remainders[i]).Take(checked((int)left)))
                    discounts[index]++;
            }
        }
        var priced = lines.Select((line, i) => new PricedLine(i + 1, line, discounts[i], line.TotalMinor - discounts[i])).ToList();
        if (priced.Any(line => line.DiscountMinor > 0 && line.NetMinor <= 0))
            throw new RuleViolation("El descuento deja una línea sin importe.");
        var discount = discounts.Sum();
        return new(gross, discount, checked(gross - discount), priced);
    }

    public static int UpdatedLimit(UserView current, UpdateUserRequest update)
    {
        if (update.MaxDiscountBasisPoints != null && update.ExpectedVersion == null)
            throw new RuleViolation("Se requiere la versión actual del usuario para asignar el límite.");
        if (update.ExpectedVersion != null && update.ExpectedVersion != current.Version)
            throw new OperationConflict("Otro administrador modificó el usuario. Revise los permisos vigentes.");
        if (update.MaxDiscountBasisPoints is < 0 or > 10000 ||
            update.MaxDiscountBasisPoints != null && (update.Role != "Cashier" || !update.IsActive))
            throw new RuleViolation("Solo un cajero activo admite un límite entre 0 y 10000 puntos básicos.");
        if (update.Role != "Cashier" || !update.IsActive) return 0;
        return update.MaxDiscountBasisPoints ?? (current.Role == "Cashier" && current.IsActive ? current.MaxDiscountBasisPoints : 0);
    }

    public static void Authorize(SaleQuote quote, DiscountPlan? plan, OperatorRole role, int limit)
    {
        if (role == OperatorRole.Admin) return;
        if (role != OperatorRole.Cashier || limit is < 0 or > 10000) throw new AccessDenied();
        if (quote.DiscountMinor == 0) return;
        // Enforce both requested rates and the actual combined centavo reduction per receipt line.
        if (limit == 0 || plan?.Order?.BasisPoints > limit || plan?.Lines?.Any(line => line.Value.BasisPoints > limit) == true ||
            quote.Lines.Any(l => (Int128)l.DiscountMinor * 10000 > (Int128)l.Item.TotalMinor * limit))
            throw new AccessDenied();
    }
}
