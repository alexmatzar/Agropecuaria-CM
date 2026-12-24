using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

// Real store, coordinator and cloud transport against an in-memory HTTP feed.
public sealed class SyncSchedulingTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "agro-pace-" + Guid.NewGuid().ToString("N"));
    private readonly InstallationIdentity identity = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
    private readonly FakeCloud cloud = new();
    private readonly SqlitePosStore store;
    private readonly SyncCoordinator sync;

    public SyncSchedulingTests() { store = Enrolled(identity, 0); sync = Coordinator(store, identity); }

    private SqlitePosStore Enrolled(InstallationIdentity id, long head)
    {
        var created = new SqlitePosStore(Path.Combine(path, id.DeviceId + ".db"), id, RandomNumberGenerator.GetBytes(32));
        created.Initialize();
        created.EnrollDevice(new(id.DeviceId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), true, head));
        return created;
    }
    private SyncCoordinator Coordinator(SqlitePosStore target, InstallationIdentity id) =>
        new(target, new CloudSyncTransport(new HttpClient(cloud), new Uri("https://example.test"), id, target), target);
    private CreateProductRequest Product(string name = "Maíz") =>
        new(Guid.NewGuid(), Guid.NewGuid(), name, "Count", "Piece", 1, [new("Piece", 100)]);

    [Fact]
    public async Task IdleCycleMakesExactlyOneCall()
    {
        Assert.True((await sync.RunOnceAsync()).Healthy);
        Assert.Equal("UpToDate", sync.Status.State);
        Assert.Equal(["GET"], cloud.Calls);
    }

    [Fact]
    public async Task OneCycleDrainsEveryPageInOrderAndAnotherDeviceCatchesUpInOneCycleWithoutEcho()
    {
        for (var i = 0; i < 120; i++) store.CreateProduct(Product("Producto " + i));
        await sync.RunOnceAsync();
        Assert.Equal("UpToDate", sync.Status.State);
        Assert.Equal(0, store.PendingCount());
        Assert.Equal(Enumerable.Range(1, 120).Select(i => (long)i), cloud.Events.Select(e => e.Sequence));

        cloud.Calls.Clear();
        var other = identity with { DeviceId = Guid.NewGuid() };
        var replica = Enrolled(other, 120);
        var restore = Coordinator(replica, other);
        await restore.RunOnceAsync();
        Assert.Equal("UpToDate", restore.Status.State);
        Assert.Equal(["GET", "GET", "GET"], cloud.Calls); // 50 + 50 + 20
        Assert.Equal(120, replica.ListProducts().Count);
        Assert.Equal(0, replica.PendingCount());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoredBackupIsReadyAfterOneCycleEvenIfItsPendingEventHadArrived(bool delivered)
    {
        string File(string name) => Path.Combine(path, name);
        var key = KeyVault.Create(File("keyring.json"), File("private.key"), "Test only recovery phrase 93892!");
        var old = new SqlitePosStore(File("old.db"), identity, key);
        old.Initialize();
        old.EnrollDevice(new(identity.DeviceId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), true, 0));
        old.CreateProduct(Product());
        await Coordinator(old, identity).RunOnceAsync();
        old.CreateProduct(Product("Pendiente"));
        if (delivered) { cloud.LoseNextAck = true; await Coordinator(old, identity).RunOnceAsync(); }
        var backup = BackupArchive.Create(File("old.db"), File("keyring.json"), key, File("archive"), identity);

        var other = identity with { DeviceId = Guid.NewGuid() };
        var restored = new SqlitePosStore(File("new.db"), other, RandomNumberGenerator.GetBytes(32));
        restored.Initialize();
        restored.StageRestore(File("archive"), File("private.key"));
        var request = restored.PrepareEnrollment(true, true, backup.Id);
        restored.EnrollDevice(new(other.DeviceId, request.Secret, true, cloud.Events.Count, backup.Id));
        await Coordinator(restored, other).RunOnceAsync();
        Assert.True(restored.IsReady());
        Assert.Equal(2, cloud.Events.Count);
        Assert.Equal(0, restored.PendingCount());
    }

    [Fact]
    public async Task ServerThatAsksForTimeIsHonouredWithoutLosingTheEvent()
    {
        store.CreateProduct(Product());
        cloud.Fail = _ => Busy(HttpStatusCode.TooManyRequests, new(TimeSpan.FromSeconds(90)));
        Assert.Equal(new SyncRun(false, TimeSpan.FromSeconds(90)), await sync.RunOnceAsync());
        Assert.Equal(["POST"], cloud.Calls); // Stops at the first refusal.
        Assert.Equal("Offline", sync.Status.State);

        cloud.Fail = _ => Busy(HttpStatusCode.ServiceUnavailable, new(DateTimeOffset.UtcNow.AddSeconds(90)));
        Assert.InRange((await sync.RunOnceAsync()).RetryAfter!.Value.TotalSeconds, 60, 90);
        Assert.Equal(1, store.PendingCount());
    }

    [Fact]
    public async Task ServerErrorAndTimeoutKeepEveryEvent()
    {
        for (var i = 0; i < 3; i++) store.CreateProduct(Product("Producto " + i));
        cloud.Fail = _ => new(HttpStatusCode.InternalServerError);
        Assert.Equal(new SyncRun(false), await sync.RunOnceAsync());
        cloud.Fail = _ => throw new TaskCanceledException("timeout");
        Assert.Equal(new SyncRun(false), await sync.RunOnceAsync());
        Assert.Equal(3, store.PendingCount());

        cloud.Fail = null;
        Assert.True((await sync.RunOnceAsync()).Healthy);
        Assert.Equal([1L, 2L, 3L], cloud.Events.Select(e => e.Sequence));
        Assert.Equal(0, store.PendingCount());
    }

    [Fact]
    public async Task LostAcknowledgementResendsTheSameEvent()
    {
        store.CreateProduct(Product());
        cloud.LoseNextAck = true;
        Assert.False((await sync.RunOnceAsync()).Healthy);
        Assert.Equal(1, store.PendingCount());
        await sync.RunOnceAsync();
        Assert.Equal(["POST", "POST", "GET"], cloud.Calls);
        Assert.Single(cloud.Events); // The fake rejects the same id with different content.
        Assert.Equal(0, store.PendingCount());
    }

    [Fact]
    public async Task ConcurrentCyclesAreSerialized()
    {
        for (var i = 0; i < 5; i++) store.CreateProduct(Product("Producto " + i));
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => sync.RunOnceAsync())));
        Assert.Equal(1, cloud.MaxInFlight);
        Assert.Equal(5, cloud.Calls.Count(c => c == "POST"));
        Assert.Equal(0, store.PendingCount());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, null, "<html>Blocked by firewall</html>")]
    [InlineData(HttpStatusCode.Forbidden, null, "{\"code\":\"other\"}")]
    [InlineData(HttpStatusCode.Unauthorized, "Basic", "")]
    public async Task IntermediaryDenialIsAnOutageAndTheStoreKeepsSelling(HttpStatusCode status, string? scheme, string body)
    {
        store.CreateProduct(Product());
        cloud.Fail = _ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
            if (scheme != null) response.Headers.WwwAuthenticate.Add(new(scheme));
            return response;
        };
        await sync.RunOnceAsync();
        Assert.Equal(("Offline", "authority_unavailable"), (sync.Status.State, sync.Status.ErrorCode));
        store.CreateProduct(Product("Otro")); Assert.True(store.IsReady()); Assert.Equal(2, store.PendingCount());
        // The authority's own mark is still a confirmed revocation.
        cloud.Fail = _ => { var response = new HttpResponseMessage(HttpStatusCode.Unauthorized); response.Headers.WwwAuthenticate.Add(new("Device")); return response; };
        await sync.RunOnceAsync();
        Assert.Equal(("AttentionRequired", "device_revoked"), (sync.Status.State, sync.Status.ErrorCode));
        Assert.Throws<OperationConflict>(() => store.CreateProduct(Product("Tercero"))); Assert.Equal(2, store.PendingCount());
    }

    [Fact]
    public async Task RejectedOrMisacknowledgedEventStaysPendingAndAsksAboutTheOperatorAtOnce()
    {
        store.CreateProduct(Product());
        HttpContent Page() { var page = new StringContent("<html>"); page.Headers.ContentType!.CharSet = "unknown"; return page; }
        foreach (var answer in new Func<HttpResponseMessage>[]
        {
            () => new(HttpStatusCode.Conflict), // For example, the authority no longer accepts the operator of this sale.
            () => new(HttpStatusCode.OK) { Content = JsonContent.Create(new SyncAcknowledgement(Guid.NewGuid())) },
            () => new(HttpStatusCode.OK) { Content = Page() }
        })
        {
            cloud.Fail = _ => answer();
            Assert.Equal(new SyncRun(false), await sync.RunOnceAsync());
            Assert.Equal(("AttentionRequired", "sync_rejected", 1L), (sync.Status.State, sync.Status.ErrorCode, sync.Status.PendingCount));
            Assert.True(await sync.MembersChanged.WaitAsync(TimeSpan.Zero, default));
        }
        Assert.Null(sync.Status.LastSuccessUtc);
        cloud.Fail = null; await sync.RunOnceAsync();
        Assert.Equal(0, store.PendingCount()); Assert.Single(cloud.Events);
        cloud.Fail = _ => new(HttpStatusCode.OK) { Content = Page() }; await sync.RunOnceAsync(); // The same page instead of the feed.
        Assert.Equal(("AttentionRequired", "sync_rejected"), (sync.Status.State, sync.Status.ErrorCode));
    }

    [Fact]
    public async Task FeedWithAnInvalidEventIsAnIntegrityErrorAndChangesNothing()
    {
        store.CreateProduct(Product());
        await sync.RunOnceAsync(); await sync.MembersChanged.WaitAsync(TimeSpan.Zero, default);
        var cursor = store.CloudCursor();
        cloud.Events.Add(cloud.Events[0] with { EventId = Guid.NewGuid(), DeviceId = Guid.NewGuid(), Payload = "{}" });
        Assert.Equal(new SyncRun(false), await sync.RunOnceAsync());
        Assert.Equal(("AttentionRequired", "integrity_error"), (sync.Status.State, sync.Status.ErrorCode));
        Assert.Equal(cursor, store.CloudCursor()); Assert.Single(store.ListProducts());
        Assert.True(await sync.MembersChanged.WaitAsync(TimeSpan.Zero, default));
    }

    [Fact]
    public async Task FeedThatDoesNotAdvanceStopsInsteadOfSpinning()
    {
        store.CreateProduct(Product());
        await sync.RunOnceAsync();
        var repeated = new CloudChangePage(0, 1, 2, [new(1, cloud.Events[0])]);
        cloud.Fail = _ => new(HttpStatusCode.OK) { Content = JsonContent.Create(repeated) };
        cloud.Calls.Clear();
        Assert.False((await sync.RunOnceAsync()).Healthy);
        Assert.Equal(["GET"], cloud.Calls);
        Assert.Equal("sync_rejected", sync.Status.ErrorCode);
    }

    [Fact]
    public async Task OnlyACommittedChangeWakesAnIdleWorker()
    {
        Assert.True(await store.EventsCommitted.WaitAsync(TimeSpan.Zero, default)); // Enrollment.
        var waiting = new SyncSchedule(store.EventsCommitted).WaitAsync(new(true), default);
        Assert.False(waiting.IsCompleted);
        var request = Product();
        store.CreateProduct(request);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5)); // The idle interval is 60 seconds.

        store.CreateProduct(request); // Idempotent retry: nothing new to send.
        Assert.Throws<OperationConflict>(() => store.CreateProduct(request with { Name = "Otro" }));
        Assert.Throws<RuleViolation>(() => store.CreateProduct(Product() with { Prices = [] }));
        Assert.False(await store.EventsCommitted.WaitAsync(TimeSpan.Zero, default));

        for (var i = 0; i < 3; i++) store.CreateProduct(Product("Producto " + i));
        Assert.True(await store.EventsCommitted.WaitAsync(TimeSpan.Zero, default));
        Assert.False(await store.EventsCommitted.WaitAsync(TimeSpan.Zero, default)); // Coalesced.
    }

    [Fact]
    public async Task SalesDoNotShortenABackoffAndOnlyTheNetworkDoesUnlessTheServerAskedToWait()
    {
        var work = new SyncSignal();
        var schedule = new SyncSchedule(work);
        var waiting = schedule.WaitAsync(new(false), default); // Between 2 and 4 seconds.
        work.Raise();
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        schedule.Network.Raise();
        await waiting.WaitAsync(TimeSpan.FromSeconds(1.5));

        using var stop = new CancellationTokenSource();
        waiting = schedule.WaitAsync(new(false, TimeSpan.FromSeconds(30)), stop.Token);
        work.Raise(); schedule.Network.Raise();
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public void PaceNeverAveragesBelowOneMinuteIdleAndCapsEveryRetry()
    {
        foreach (var random in new[] { 0, 0.5, 0.999 })
        {
            Assert.InRange(SyncPace.Idle(random).TotalSeconds, 60, 66);
            Assert.InRange(SyncPace.Retry(1, null, random).TotalSeconds, 2, 4);
            Assert.InRange(SyncPace.Retry(2, null, random).TotalSeconds, 4, 8);
            Assert.InRange(SyncPace.Retry(1000, null, random).TotalSeconds, 30, 60);
            Assert.InRange(SyncPace.Retry(1, TimeSpan.FromSeconds(120), random).TotalSeconds, 120, 132);
            Assert.InRange(SyncPace.Retry(1, TimeSpan.FromDays(9), random).TotalSeconds, 300, 330);
            Assert.InRange(SyncPace.Retry(1, TimeSpan.FromSeconds(-5), random).TotalSeconds, 2, 4);
        }
    }

    public void Dispose() { cloud.Dispose(); Directory.Delete(path, true); }

    private static HttpResponseMessage Busy(HttpStatusCode status, RetryConditionHeaderValue wait)
    { var response = new HttpResponseMessage(status); response.Headers.RetryAfter = wait; return response; }

    private sealed class FakeCloud : HttpMessageHandler
    {
        private int inFlight;
        public List<string> Calls { get; } = [];
        public List<SyncEnvelope> Events { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage>? Fail { get; set; }
        public bool LoseNextAck { get; set; }
        public int MaxInFlight { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            MaxInFlight = Math.Max(MaxInFlight, Interlocked.Increment(ref inFlight));
            try
            {
                await Task.Yield();
                Calls.Add(request.Method.Method);
                if (Fail != null) return Fail(request);
                if (request.Method == HttpMethod.Get)
                {
                    var after = int.Parse(request.RequestUri!.Query.Split("after=")[1].Split('&')[0]);
                    var changes = Events.Skip(after).Take(50).Select((e, i) => new CloudChange(after + i + 1, e)).ToList();
                    return Ok(new CloudChangePage(after, after + changes.Count, Events.Count, changes));
                }
                var envelope = (await request.Content!.ReadFromJsonAsync<SyncEnvelope>(ct))!;
                var known = Events.Find(e => e.EventId == envelope.EventId);
                if (known == null) Events.Add(envelope);
                else if (known != envelope) return new(HttpStatusCode.Conflict);
                if (LoseNextAck) { LoseNextAck = false; throw new HttpRequestException("Lost response"); }
                return Ok(new SyncAcknowledgement(envelope.EventId));
            }
            finally { Interlocked.Decrement(ref inFlight); }
        }
        private static HttpResponseMessage Ok<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
