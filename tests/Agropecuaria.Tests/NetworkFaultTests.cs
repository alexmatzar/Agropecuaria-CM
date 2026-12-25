using System.Net;
using System.Net.Http.Json;
using Agropecuaria.Contracts;
using Xunit;

namespace Agropecuaria.Tests;

// Real processes, real services, broken network. A separate class so it runs beside the other integration tests.
[Trait("Category", "Supabase")]
public sealed class NetworkFaultTests
{
    [Fact]
    public async Task HundredOfflineSalesSurviveACrashAndArriveOnceEach()
    {
        using var demo = new IdentityIntegrationTests.Demo(); await demo.BootstrapAsync(); demo.StartAuthority();
        var (till, product, shift) = await OpenTill(demo);
        demo.StopAuthority();
        async Task Sell(int count)
        {
            for (var i = 0; i < count; i++)
                (await till.Http.PostAsJsonAsync("api/sales", new CreateSaleRequest(Guid.NewGuid(), [new(product, "Piece", 1)], shift, new(100)))).EnsureSuccessStatusCode();
        }
        await Sell(60);
        // The session outlives the process: the operator keeps the token and never needs the network.
        var token = till.Http.DefaultRequestHeaders.Authorization;
        till = demo.Crash(till); till.Http.DefaultRequestHeaders.Authorization = token; await demo.ReadyAsync(till.Http);
        await Sell(40);
        Assert.Equal(100, (await till.Http.GetFromJsonAsync<SyncStatus>("api/sync/status"))!.PendingCount);
        demo.StartAuthority();
        // Die again in the middle of the delivery.
        await IdentityIntegrationTests.Eventually(() => Task.FromResult(demo.Database.Scalar<long>("SELECT count(*) FROM cloud_sales") > 0), 90);
        till = demo.Crash(till); till.Http.DefaultRequestHeaders.Authorization = token; await demo.ReadyAsync(till.Http);
        using (till)
        {
            await CloudIntegrationTests.AutomaticallySynchronized(till.Http);
            Assert.Equal((100L, 900L, 10000L), (demo.Database.Scalar<long>("SELECT count(*) FROM cloud_sales"),
                demo.Database.Scalar<long>("SELECT stock_base FROM cloud_products"), demo.Database.Scalar<long>("SELECT sum(total_minor)::bigint FROM cloud_sales")));
            Assert.Equal(900, Assert.Single((await till.Http.GetFromJsonAsync<List<ProductView>>("api/products"))!).StockBase);
        }
    }

    // Lost replies and refusals happen between two real processes, not in a simulated transport.
    [Fact]
    public async Task EveryNetworkFaultEndsInOneSaleAndNeverSuspendsTheTill()
    {
        using var demo = new IdentityIntegrationTests.Demo(); await demo.BootstrapAsync(); demo.StartAuthority();
        using var network = new FaultyNetwork(demo.AuthorityUrl); demo.Route = network.Url;
        var (till, product, shift) = await OpenTill(demo); using var _ = till;
        foreach (var fault in new[] { Fault.LoseReply, Fault.TooMany, Fault.ServerError, Fault.Proxy, Fault.Silence })
        {
            network.Next = fault;
            (await till.Http.PostAsJsonAsync("api/sales", new CreateSaleRequest(Guid.NewGuid(), [new(product, "Piece", 1)], shift, new(100)))).EnsureSuccessStatusCode();
            await IdentityIntegrationTests.Eventually(() => Task.FromResult(network.Next == null));
            await CloudIntegrationTests.AutomaticallySynchronized(till.Http);
        }
        Assert.Equal((5L, 995L), (demo.Database.Scalar<long>("SELECT count(*) FROM cloud_sales"), demo.Database.Scalar<long>("SELECT stock_base FROM cloud_products")));
    }

    internal static async Task<(IdentityIntegrationTests.Demo.Terminal Till, Guid Product, Guid Shift)> OpenTill(IdentityIntegrationTests.Demo demo)
    {
        var till = demo.StartTerminal(commercial: true); await demo.ReadyAsync(till.Http); await demo.WaitForAuthorityAsync(); await demo.LoginOwnerAsync(till.Http);
        (await till.Http.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(true, false))).EnsureSuccessStatusCode();
        var product = new CreateProductRequest(Guid.NewGuid(), Guid.NewGuid(), "Producto", "Count", "Piece", 1000, [new("Piece", 100)]);
        (await till.Http.PostAsJsonAsync("api/products", product)).EnsureSuccessStatusCode();
        var shift = new OpenShiftRequest(Guid.NewGuid(), 0); (await till.Http.PostAsJsonAsync("api/cash/open", shift)).EnsureSuccessStatusCode();
        await CloudIntegrationTests.AutomaticallySynchronized(till.Http);
        return (till, product.ProductId, shift.OperationId);
    }

    internal enum Fault { LoseReply, TooMany, ServerError, Proxy, Silence }
    // Breaks the next event delivery in the chosen way and forwards everything else.
    internal sealed class FaultyNetwork : IDisposable
    {
        private readonly HttpListener listener = new();
        private readonly HttpClient upstream = new(new HttpClientHandler { AllowAutoRedirect = false });
        private readonly string target;
        private readonly Lock gate = new();
        private Fault? next;
        public string Url { get; } = $"http://127.0.0.1:{IdentityIntegrationTests.Demo.Port()}/";
        public volatile bool Down; // The connection of this store is cut. The authority is well.
        public Fault? Next { get { lock (gate) return next; } set { lock (gate) next = value; } }
        public FaultyNetwork(string target)
        {
            this.target = target; listener.Prefixes.Add(Url); listener.Start();
            Task.Run(async () => { while (true) { var context = await listener.GetContextAsync(); _ = Task.Run(() => Handle(context)); } });
        }
        private async Task Handle(HttpListenerContext context)
        {
            if (Down) { context.Response.Abort(); return; }
            Fault? fault = null;
            if (context.Request.RawUrl!.EndsWith("/events", StringComparison.Ordinal)) lock (gate) (fault, next) = (next, null);
            if (fault is null or Fault.LoseReply)
            {
                using var request = new HttpRequestMessage(new(context.Request.HttpMethod), new Uri(new Uri(target), context.Request.RawUrl));
                if (context.Request.HasEntityBody) request.Content = new StreamContent(context.Request.InputStream);
                foreach (var name in context.Request.Headers.AllKeys.Where(n => n != "Host"))
                    if (!request.Headers.TryAddWithoutValidation(name!, context.Request.Headers[name])) request.Content?.Headers.TryAddWithoutValidation(name!, context.Request.Headers[name]);
                try
                {
                    using var reply = await upstream.SendAsync(request); var body = await reply.Content.ReadAsByteArrayAsync();
                    if (fault == Fault.LoseReply) { context.Response.Abort(); return; } // The authority already committed.
                    context.Response.StatusCode = (int)reply.StatusCode; context.Response.ContentType = reply.Content.Headers.ContentType?.ToString();
                    foreach (var challenge in reply.Headers.WwwAuthenticate) context.Response.AppendHeader("WWW-Authenticate", challenge.ToString());
                    context.Response.Close(body, false);
                }
                catch (HttpRequestException) { context.Response.Abort(); }
                return;
            }
            if (fault == Fault.Silence) { await Task.Delay(TimeSpan.FromSeconds(17)); context.Response.Abort(); return; } // Longer than the client waits.
            if (fault == Fault.TooMany) context.Response.AppendHeader("Retry-After", "2");
            context.Response.StatusCode = fault switch { Fault.TooMany => 429, Fault.ServerError => 500, _ => 403 };
            context.Response.ContentType = "text/html"; context.Response.Close("<html>intermediary</html>"u8.ToArray(), false);
        }
        public void Dispose() { listener.Close(); upstream.Dispose(); }
    }
}
