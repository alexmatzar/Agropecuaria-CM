using System.Net;
using System.Net.Http.Json;
using Agropecuaria.Contracts;
using Agropecuaria.Application;
using Xunit;
using Xunit.Abstractions;
using static Agropecuaria.Tests.IdentityIntegrationTests;

namespace Agropecuaria.Tests;

// The main acceptance of ADR 006 with separate processes: LocalApi, SQLite, outbox, Cloud.Api, Supabase Auth and PostgreSQL.
// The expected values come from a paper ledger kept here in plain arithmetic; the obtained ones, from SQL over the books.
[Trait("Category", "Supabase")]
public sealed class FinancialAcceptanceTests(ITestOutputHelper output)
{
    private sealed class Paper(string name)
    {
        public string Name => name;
        public long HalfPounds, Feeders, Sales, Sold, Discounts, Cash, Card, Transfer, Change, RefundCash, RefundCard;
    }
    private sealed record Store(Paper Paper, Guid Tenant, Guid Id, HttpClient Http, Guid Corn, Guid Feeder)
    { public Guid Shift { get; set; } }

    private static async Task<T> Send<T>(HttpClient http, string path, object body)
    {
        using var response = await http.PostAsJsonAsync(path, body);
        Assert.True(response.IsSuccessStatusCode, path + ": " + (int)response.StatusCode + " " + await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private static Task<SyncStatus> Status(HttpClient http) => http.GetFromJsonAsync<SyncStatus>("api/sync/status")!;
    private static async Task<List<ReviewItem>> Reviews(HttpClient admin, bool all = false)
    {
        var items = new List<ReviewItem>();
        for (long? after = 0; after != null;) { var page = (await admin.GetFromJsonAsync<ReviewPage>($"api/admin/reviews?all={all}&after={after}"))!; items.AddRange(page.Items); after = page.Next; }
        return items;
    }

    // Twenty quintals of corn and two hundred feeders, plus a purchase of three quintals and fifty feeders.
    private static async Task<Store> Stock(Demo demo, Paper paper, Demo.Terminal till, Guid tenant, Guid store)
    {
        await Send<object>(till.Http, "api/admin/sync/enroll", new EnrollSyncRequest(true, false));
        var corn = Guid.NewGuid(); var feeder = Guid.NewGuid();
        await Send<ProductView>(till.Http, "api/products", new CreateProductRequest(Guid.NewGuid(), corn, "Maíz", "Weight", "Quintal", 20, [new("Pound", 500)]));
        await Send<ProductView>(till.Http, "api/products", new CreateProductRequest(Guid.NewGuid(), feeder, "Comedero", "Count", "Piece", 200, [new("Piece", 1250)]));
        await Send<InventoryDocument>(till.Http, "api/admin/inventory", new InventoryRequest(Guid.NewGuid(), "Purchase", [new(corn, "Quintal", 3, 40_000), new(feeder, "Piece", 50, 800)], "Proveedor ficticio", "F-001"));
        paper.HalfPounds = 4600; paper.Feeders = 250;
        return new(paper, tenant, store, till.Http, corn, feeder);
    }
    private static async Task<SaleResult> Sell(Store store, int number)
    {
        var p = store.Paper; CreateSaleRequest sale;
        if (number % 25 == 24) // Four pounds, 10 % off, exact cash.
        { sale = new(Guid.NewGuid(), [new(store.Corn, "Pound", 4)], store.Shift, new(1800), new("Cliente frecuente", new(BasisPoints: 1000))); p.HalfPounds -= 8; p.Sold += 1800; p.Discounts += 200; p.Cash += 1800; }
        else if (number % 4 == 3) // One feeder and one pound: card, transfer and cash with change.
        { sale = new(Guid.NewGuid(), [new(store.Feeder, "Piece", 1), new(store.Corn, "Pound", 1)], store.Shift, new(1000, 500, 300, $"VOU{p.Sales:000}", $"TRF{p.Sales:000}")); p.HalfPounds -= 2; p.Feeders -= 1; p.Sold += 1750; p.Card += 500; p.Transfer += 300; p.Cash += 950; p.Change += 50; }
        else // Two and a half pounds in cash.
        { sale = new(Guid.NewGuid(), [new(store.Corn, "Pound", 2.5m)], store.Shift, new(2000)); p.HalfPounds -= 5; p.Sold += 1250; p.Cash += 1250; p.Change += 750; }
        p.Sales++;
        return await Send<SaleResult>(store.Http, "api/sales", sale);
    }

    [Fact]
    public async Task ThreeStoresOneOutageOneRevokedCashierAndNothingLostRepeatedOrUnexplained()
    {
        using var demo = new Demo(); var place = demo.Identity;
        var branch = place with { StoreId = Guid.NewGuid() }; var rival = new InstallationIdentity(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
        string branchOwner = $"branch-{Guid.NewGuid():N}@example.test", rivalOwner = $"rival-{Guid.NewGuid():N}@example.test";
        await demo.BootstrapAsync(); await demo.BootstrapAsync(branch, branchOwner); await demo.BootstrapAsync(rival, rivalOwner);
        demo.StartAuthority(); await demo.WaitForAuthorityAsync();
        using var network = new NetworkFaultTests.FaultyNetwork(demo.AuthorityUrl);
        using var office = demo.StartTerminal(); using var second = demo.StartTerminal();
        using var branchTill = demo.StartTerminal(branch.StoreId, true); using var rivalTill = demo.StartTerminal(rival.StoreId, true, tenant: rival.TenantId);
        demo.Route = network.Url; var till = demo.StartTerminal(commercial: true);
        try
        {
            await Task.WhenAll(new[] { office, second, branchTill, rivalTill, till }.Select(t => demo.ReadyAsync(t.Http)));
            await demo.LoginOwnerAsync(office.Http); await demo.LoginOwnerAsync(till.Http);
            foreach (var (terminal, email) in new[] { (branchTill, branchOwner), (rivalTill, rivalOwner) })
                await Login(terminal.Http, email, demo.Password, TestIdentity.Totp(await Demo.EnrollAsync(terminal.Http, email, demo.Password)));
            const string changed = "Changed fictitious password 9!";
            async Task<(string Email, UserView User)> Hire(string name, string role)
            {
                var email = $"{name}-{Guid.NewGuid():N}@example.test";
                return (email, await Send<UserView>(office.Http, "api/admin/users", new CreateUserRequest(email, name, role, demo.Password, Guid.NewGuid())));
            }
            async Task FirstLogin(HttpClient http, string email)
            {
                await Login(http, email, demo.Password);
                (await http.PostAsJsonAsync("api/auth/password", new ChangePasswordRequest(demo.Password, changed))).EnsureSuccessStatusCode();
                await Login(http, email, changed);
            }
            var partner = await Hire("partner", "Admin"); var secret = await Demo.EnrollAsync(second.Http, partner.Email, demo.Password);
            await Login(second.Http, partner.Email, demo.Password, TestIdentity.Totp(secret));
            (await second.Http.PostAsJsonAsync("api/auth/password", new ChangePasswordRequest(demo.Password, changed))).EnsureSuccessStatusCode();
            await Login(second.Http, partner.Email, changed, TestIdentity.Totp(secret));

            // Three drawers open. Only the first store has ordinary cashiers; in the others the owner sells.
            var main = await Stock(demo, new("Negocio A, sucursal 1"), till, place.TenantId, place.StoreId);
            var other = await Stock(demo, new("Negocio A, sucursal 2"), branchTill, branch.TenantId, branch.StoreId);
            var foreign = await Stock(demo, new("Negocio B"), rivalTill, rival.TenantId, rival.StoreId);
            var first = await Hire("first", "Cashier"); var late = await Hire("late", "Cashier");
            using (var limit = await office.Http.PatchAsJsonAsync($"api/admin/users/{first.User.Id}", new UpdateUserRequest("Cashier", true, 1000, first.User.Version))) limit.EnsureSuccessStatusCode();
            await FirstLogin(till.Http, first.Email);
            foreach (var store in new[] { main, other, foreign }) store.Shift = (await Send<CashEntry>(store.Http, "api/cash/open", new OpenShiftRequest(Guid.NewGuid(), 20_000))).Shift.ShiftId;
            for (var i = 0; i < 8; i++) await Sell(main, i);
            await CloudIntegrationTests.AutomaticallySynchronized(till.Http);

            // The first store loses its connection and keeps selling. Its cashier is dismissed meanwhile, and nobody there can know.
            network.Down = true; var offline = new List<SaleResult>();
            for (var i = 0; i < 120; i++) offline.Add(await Sell(main, i));
            Assert.Equal(120, (await Status(till.Http)).PendingCount);
            using (var dismissal = await office.Http.PatchAsJsonAsync($"api/admin/users/{first.User.Id}", new UpdateUserRequest("Cashier", false))) dismissal.EnsureSuccessStatusCode();
            for (var i = 0; i < 12; i++) { await Sell(other, i); await Sell(foreign, i); }

            // The connection returns while the terminal itself was restarted. Everything arrives and nothing is applied.
            var token = till.Http.DefaultRequestHeaders.Authorization; till = demo.Crash(till); main = main with { Http = till.Http };
            till.Http.DefaultRequestHeaders.Authorization = token; await demo.ReadyAsync(till.Http); network.Down = false;
            await Eventually(async () => (await Reviews(office.Http)).Count == 120);
            await demo.LoginOwnerAsync(till.Http);
            await Eventually(async () => await Status(till.Http) is { State: "AttentionRequired", ErrorCode: SyncCodes.OperatorRevoked, PendingCount: 120 });
            var held = await Reviews(office.Http);
            Assert.Equal(8, demo.Database.Scalar<long>($"SELECT count(*) FROM cloud_sales WHERE store_id='{main.Id}'"));
            Assert.Equal(offline.Select(s => (Guid?)s.SaleId), held.Select(h => h.SaleId)); Assert.Equal(offline.Sum(s => s.TotalMinor), held.Sum(h => h.AmountMinor));
            // The other stores did not wait, and their administrators neither see nor decide any of this.
            foreach (var store in new[] { other, foreign })
            {
                await CloudIntegrationTests.AutomaticallySynchronized(store.Http); Assert.Empty(await Reviews(store.Http, all: true));
                using var attempt = await store.Http.PostAsJsonAsync("api/admin/reviews/decisions", new ReviewDecision(Guid.NewGuid(), ReviewActions.Regularize, [held[0].EventId], "Intento desde otro negocio"));
                Assert.Equal(HttpStatusCode.BadRequest, attempt.StatusCode);
            }

            // Two administrators decide on the same forty sales at once; then the authority restarts and the winner repeats the request.
            var batch = new ReviewDecision(Guid.NewGuid(), ReviewActions.Regularize, held.Take(40).Select(h => h.EventId).ToList(), "Ventas confirmadas con el rollo de caja");
            var rivalry = batch with { OperationId = Guid.NewGuid() };
            var answers = await Task.WhenAll(office.Http.PostAsJsonAsync("api/admin/reviews/decisions", batch), second.Http.PostAsJsonAsync("api/admin/reviews/decisions", rivalry));
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
            var (winner, decided) = answers[0].IsSuccessStatusCode ? (office.Http, batch) : (second.Http, rivalry);
            demo.StopAuthority(); demo.StartAuthority(); await demo.WaitForAuthorityAsync();
            Assert.All((await Send<ReviewPage>(winner, "api/admin/reviews/decisions", decided)).Items, i => Assert.Equal(ReviewStates.Regularized, i.State));
            Assert.Equal(48, demo.Database.Scalar<long>($"SELECT count(*) FROM cloud_sales WHERE store_id='{main.Id}'"));
            // One sale is contested, the rest are accepted, and an answer to the terminal is lost on the way.
            network.Next = NetworkFaultTests.Fault.LoseReply;
            await Send<ReviewPage>(office.Http, "api/admin/reviews/decisions", new ReviewDecision(Guid.NewGuid(), ReviewActions.Contest, [held[40].EventId], "El cliente niega esta compra"));
            await Send<ReviewPage>(office.Http, "api/admin/reviews/decisions", new ReviewDecision(Guid.NewGuid(), ReviewActions.Regularize, held.Skip(41).Take(50).Select(h => h.EventId).ToList(), "Ventas confirmadas con el rollo de caja"));
            await Send<ReviewPage>(office.Http, "api/admin/reviews/decisions", new ReviewDecision(Guid.NewGuid(), ReviewActions.Regularize, held.Skip(91).Select(h => h.EventId).ToList(), "Ventas confirmadas con el rollo de caja"));
            token = till.Http.DefaultRequestHeaders.Authorization; till = demo.Crash(till); main = main with { Http = till.Http };
            till.Http.DefaultRequestHeaders.Authorization = token; await demo.ReadyAsync(till.Http);
            await CloudIntegrationTests.AutomaticallySynchronized(till.Http); Assert.Null(network.Next);

            // The owner closes the abandoned drawer, returns the contested sale in cash and references it.
            async Task<CashShift> Drawer(Store store) => (await store.Http.GetFromJsonAsync<CashHistory>("api/cash/shifts"))!.Shifts.Single(s => s.ShiftId == store.Shift);
            var paper = main.Paper; const long opening = 20_000;
            var closing = await Send<CashEntry>(till.Http, "api/cash/close", new CashCountRequest(Guid.NewGuid(), main.Shift, (await Drawer(main)).Revision, opening + paper.Cash, "Cajero dado de baja"));
            Assert.Equal(0, closing.Count!.DifferenceMinor);
            var evening = main with { Shift = (await Send<CashEntry>(till.Http, "api/cash/open", new OpenShiftRequest(Guid.NewGuid(), 10_000))).Shift.ShiftId };
            var refund = await Send<SaleAdjustment>(till.Http, $"api/admin/sales/{offline[40].SaleId}/returns",
                new SaleAdjustmentRequest(Guid.NewGuid(), evening.Shift, 1, "El cliente niega esta compra", new(1250), [new(1, "Pound", 2.5m, true)]));
            paper.HalfPounds += 5; paper.RefundCash += 1250;
            // An ordinary return, by its original payment methods: the feeder comes back to the shelf.
            await Send<SaleAdjustment>(till.Http, $"api/admin/sales/{offline[3].SaleId}/returns",
                new SaleAdjustmentRequest(Guid.NewGuid(), evening.Shift, 2, "Comedero dañado", new(750, 500, CardReference: "DEV003"), [new(1, "Piece", 1, true)]));
            paper.Feeders++; paper.RefundCash += 750; paper.RefundCard += 500;
            await CloudIntegrationTests.AutomaticallySynchronized(till.Http);
            Assert.Equal(ReviewStates.Compensated, Assert.Single((await Send<ReviewPage>(office.Http, "api/admin/reviews/decisions",
                new ReviewDecision(Guid.NewGuid(), ReviewActions.Close, [held[40].EventId], "Devuelto al cliente", refund.Cash.OperationId))).Items).State);
            await Send<CashEntry>(till.Http, "api/cash/close", new CashCountRequest(Guid.NewGuid(), evening.Shift, 3, 8_000));
            // The other cashier starts an ordinary shift on the same terminal.
            await FirstLogin(till.Http, late.Email);
            var night = main with { Shift = (await Send<CashEntry>(till.Http, "api/cash/open", new OpenShiftRequest(Guid.NewGuid(), 5_000))).Shift.ShiftId };
            var earlier = paper.Cash; for (var i = 0; i < 3; i++) await Sell(night, i);
            await Send<CashEntry>(till.Http, "api/cash/close", new CashCountRequest(Guid.NewGuid(), night.Shift, 4, 5_000 + paper.Cash - earlier));
            foreach (var store in new[] { other, foreign })
                await Send<CashEntry>(store.Http, "api/cash/close", new CashCountRequest(Guid.NewGuid(), store.Shift, 13, opening + store.Paper.Cash));
            foreach (var store in new[] { main, other, foreign }) await CloudIntegrationTests.AutomaticallySynchronized(store.Http);

            var rows = new List<(string Store, string What, string Expected, string Actual)>();
            foreach (var store in new[] { main, other, foreign })
            {
                var p = store.Paper; var isMain = store == main; var where = $"tenant_id='{store.Tenant}' AND store_id='{store.Id}'";
                long Sql(string sql) => demo.Database.Scalar<long>(sql.Replace("{here}", where, StringComparison.Ordinal));
                void Row(string what, long expected, long actual) => rows.Add((p.Name, what, expected.ToString(System.Globalization.CultureInfo.InvariantCulture), actual.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                long Shifts(string part) => Sql($"SELECT COALESCE(sum((e.entry_json->'Shift'->>'{part}')::bigint),0)::bigint FROM cloud_cash_entries e JOIN cloud_cash_shifts s USING(tenant_id,store_id) WHERE {{here}} AND e.shift_id=s.id AND e.revision=s.revision");
                Row("Ventas registradas", p.Sales, Sql("SELECT count(*) FROM cloud_sales WHERE {here}"));
                Row("Ventas distintas", p.Sales, Sql("SELECT count(DISTINCT sale_id) FROM cloud_cash_entries WHERE {here} AND kind='SalePaid'"));
                Row("Total vendido (centavos)", p.Sold, Sql("SELECT sum(total_minor)::bigint FROM cloud_sales WHERE {here}"));
                Row("Descuentos", p.Discounts, Sql("SELECT sum(discount_minor)::bigint FROM cloud_sales WHERE {here}"));
                Row("Efectivo neto cobrado", p.Cash, Shifts("NetCashMinor")); Row("Cambio entregado", p.Change, Shifts("ChangeMinor"));
                Row("Tarjeta", p.Card, Shifts("CardMinor")); Row("Transferencia", p.Transfer, Shifts("TransferMinor"));
                Row("Reintegros en efectivo", p.RefundCash, Shifts("RefundedCashMinor")); Row("Reintegros en tarjeta", p.RefundCard, Shifts("RefundedCardMinor"));
                Row("Efectivo esperado en turnos", (isMain ? 35_000 : opening) + p.Cash - p.RefundCash, Shifts("ExpectedMinor"));
                Row("Diferencia de arqueos", 0, Sql("SELECT sum(abs((entry_json->'Shift'->'Closing'->>'DifferenceMinor')::bigint))::bigint FROM cloud_cash_entries WHERE {here} AND kind='CashClosed'"));
                Row("Maíz (microlibras)", p.HalfPounds * 500_000, Sql($"SELECT stock_base FROM cloud_products WHERE {{here}} AND id='{store.Corn}'"));
                Row("Maíz según movimientos", p.HalfPounds * 500_000, Sql($"SELECT sum(delta_base)::bigint FROM cloud_inventory_movements WHERE {{here}} AND product_id='{store.Corn}'"));
                Row("Comederos", p.Feeders, Sql($"SELECT stock_base FROM cloud_products WHERE {{here}} AND id='{store.Feeder}'"));
                // Two products, one purchase, the shifts with their closes, the sales and, in the first store, two returns.
                var events = 3 + (isMain ? 6 + 2 : 2) + p.Sales;
                Row("Eventos centrales", events, Sql("SELECT count(*) FROM cloud_events WHERE {here}"));
                Row("Identificadores repetidos", 0, Sql("SELECT count(*)-count(DISTINCT event_id) FROM cloud_events WHERE {here}"));
                Row("Último cursor", events, Sql("SELECT head_cursor FROM cloud_replication WHERE {here}"));
                Row("Pendientes en la caja", 0, (await Status(store.Http)).PendingCount);
                Row("Conciliaciones abiertas", 0, Sql("SELECT count(*) FROM cloud_reviews WHERE {here} AND state NOT IN ('Accepted','Regularized','Compensated','Closed')"));
                Row("Operaciones conciliadas", isMain ? 120 : 0, Sql("SELECT count(*) FROM cloud_reviews WHERE {here}"));
                Row("Decisiones con autor y motivo", isMain ? 121 : 0, Sql("SELECT count(*) FROM cloud_review_steps WHERE {here} AND actor_id IS NOT NULL AND reason<>''"));
                foreach (var product in (await store.Http.GetFromJsonAsync<List<ProductView>>("api/products"))!)
                    Row("Existencia en la caja: " + product.Name, product.Id == store.Corn ? p.HalfPounds * 500_000 : p.Feeders, product.StockBase);
            }
            output.WriteLine("| Sucursal | Comprobación | Esperado | Obtenido |\n| --- | --- | ---: | ---: |");
            foreach (var row in rows) output.WriteLine($"| {row.Store} | {row.What} | {row.Expected} | {row.Actual} |");
            Assert.DoesNotContain(rows, r => r.Expected != r.Actual);
            // The dismissed cashier is still the author of every sale of the shift, before and after the dismissal.
            Assert.Equal(128, demo.Database.Scalar<long>($"SELECT count(*) FROM cloud_sales WHERE operator_id='{first.User.Id}'"));
            var logs = demo.AllLogs(); foreach (var secretText in new[] { demo.Password, changed, secret, "eyJ", "sb_secret_" }) Assert.DoesNotContain(secretText, logs);
            // Every refusal can be related to its request.
            Assert.Matches($@"Rechazo 409 {SyncCodes.ReviewRequired} en POST \S+events\. Seguimiento 00-[0-9a-f]{{32}}-", logs);
        }
        finally { till.Dispose(); }
    }
}
