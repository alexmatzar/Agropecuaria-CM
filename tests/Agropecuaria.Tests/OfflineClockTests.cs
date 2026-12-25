using System.Security.Cryptography;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

// Group C. The computer of the test has a wall clock that anybody can change and a counter that only moves forward.
// Nothing here waits for real time or touches the date of this machine.
public sealed class OfflineClockTests : IDisposable
{
    private sealed class Computer : TimeProvider
    {
        private long ticks;
        public DateTimeOffset Real = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);
        public TimeSpan Error; // What somebody added to the date. The authority always knows the real time.
        public override DateTimeOffset GetUtcNow() => Real + Error;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Run(TimeSpan time) { Real += time; ticks += time.Ticks; }
        public void Off(TimeSpan time) { Real += time; ticks = Random.Shared.Next(1000); } // The counter starts again.
    }
    private readonly string path = Path.Combine(Path.GetTempPath(), "agropecuaria-clock-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly InstallationIdentity installation = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
    private readonly UserView user = new(Guid.NewGuid(), "owner@example.test", "Owner", "Admin", true, false);
    private readonly Computer computer = new();
    private SqlitePosStore store;
    public OfflineClockTests() => store = Start();
    public void Dispose() => Directory.Delete(path, true);
    private SqlitePosStore Start() { var value = new SqlitePosStore(Path.Combine(path, "secure.db"), installation, key, computer); value.Initialize(); return value; }
    private CloudGrant Grant() => new(installation.TenantId, installation.StoreId, "uid", user, 1, computer.Real, computer.Real.AddHours(24));
    private string Login() => store.BeginCloudSession(Grant(), "refresh").AccessToken;
    private bool Works(string token) => store.AuthenticateCloudSession(token) != null;
    private int Anomalies() { var admin = store.AuthenticateCloudSession(Login())!; return store.Audit(admin).Count(a => a.Action == "ClockWentBack"); }

    [Fact]
    public void LeaseEndsExactlyTwentyFourHoursAfterTheLastValidation()
    {
        var token = Login(); computer.Run(new(23, 59, 0)); Assert.True(Works(token));
        computer.Run(TimeSpan.FromSeconds(59)); Assert.True(Works(token));
        computer.Run(TimeSpan.FromSeconds(1)); Assert.False(Works(token)); Assert.True(store.HasExpired(token)); // Exactly 24 hours is already over.
        computer.Run(TimeSpan.FromDays(3)); Assert.False(Works(token)); Assert.Empty(store.ActiveCloudSessions());
        Assert.True(Works(Login())); // A new online login, and only that, opens the register again.
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-20)]
    [InlineData(-24 * 400)]
    public void SettingTheClockBackWhileItRunsNeverAddsASecond(int hours)
    {
        var token = Login(); computer.Run(TimeSpan.FromHours(10)); computer.Error = TimeSpan.FromHours(hours);
        Assert.True(Works(token)); // Nothing was lost: the counter still proves how long it has been.
        computer.Run(TimeSpan.FromHours(14) - TimeSpan.FromSeconds(1)); Assert.True(Works(token));
        computer.Run(TimeSpan.FromSeconds(1)); Assert.False(Works(token)); Assert.True(store.HasExpired(token));
        computer.Error = TimeSpan.Zero; Assert.Equal(1, Anomalies());
    }

    [Fact]
    public void RestartWithAnEarlierDateNeedsTheAuthorityAndCanRecover()
    {
        var token = Login(); computer.Run(TimeSpan.FromHours(5)); Assert.True(Works(token));
        computer.Off(TimeSpan.FromHours(30)); computer.Error = TimeSpan.FromHours(-34); // It shows one hour after the login.
        store = Start();
        Assert.False(Works(token)); Assert.True(store.NeedsRevalidation(token)); Assert.False(store.HasExpired(token));
        computer.Run(TimeSpan.FromHours(1)); Assert.False(Works(token)); // Waiting does not prove anything.
        store = Start(); Assert.False(Works(token)); // Neither does another restart.
        var session = Assert.Single(store.ActiveCloudSessions()); // The worker can still ask on its behalf.
        Assert.Equal(CloudUnavailable.Clock, Assert.Throws<CloudUnavailable>(() => store.RenewCloudSession(session, Grant())).Code); // The date is still wrong.
        Assert.False(Works(token));
        computer.Error = TimeSpan.Zero; store.RenewCloudSession(session, Grant()); Assert.True(Works(token));
        computer.Run(TimeSpan.FromHours(24)); Assert.False(Works(token));
    }

    [Fact]
    public void OrdinaryRestartsRebootsAndSmallCorrectionsKeepTheSession()
    {
        var token = Login(); computer.Run(TimeSpan.FromHours(2)); Assert.True(Works(token));
        store = Start(); Assert.True(Works(token)); // The service restarted.
        computer.Off(TimeSpan.FromHours(8)); store = Start(); Assert.True(Works(token)); // The computer was off all night.
        computer.Error = TimeSpan.FromMinutes(-4); store = Start(); Assert.True(Works(token)); // The clock was synchronized.
        computer.Run(TimeSpan.FromHours(14)); Assert.False(Works(token)); // And the end did not move.
    }

    [Fact]
    public void SuspensionCountsBecauseTheLeaseMeasuresRealHours()
    {
        var token = Login(); computer.Run(TimeSpan.FromHours(1)); Assert.True(Works(token));
        computer.Real += TimeSpan.FromHours(22); Assert.True(Works(token)); // The counter may stop during suspension; the date does not.
        computer.Real += TimeSpan.FromHours(1); Assert.False(Works(token));
    }

    [Fact]
    public void ADateWronglyAheadEndsTheLeaseEarlyAndOnlyTheAuthorityUndoesIt()
    {
        var token = Login(); computer.Error = TimeSpan.FromDays(2); Assert.False(Works(token)); Assert.True(store.HasExpired(token));
        Assert.Equal(CloudUnavailable.Clock, Assert.Throws<CloudUnavailable>(() => store.BeginCloudSession(Grant(), "refresh")).Code);
        computer.Error = TimeSpan.Zero; Assert.False(Works(token)); // Going back does not return what was spent.
        var renewed = Login(); Assert.True(Works(renewed));
        store = Start(); Assert.True(Works(renewed)); // The saved time was corrected too.
    }

    [Fact]
    public void TimeZonesDoNotMatterBecauseEveryInstantIsUtc()
    {
        var token = Login(); computer.Run(TimeSpan.FromHours(23));
        computer.Real = computer.Real.ToOffset(TimeSpan.FromHours(-6)); Assert.True(Works(token));
        computer.Real = computer.Real.ToOffset(TimeSpan.FromHours(14)); Assert.True(Works(token));
        computer.Run(TimeSpan.FromHours(1)); Assert.False(Works(token));
    }

    [Fact]
    public void ConfirmedRevocationEndsAccessWithAnyClock()
    {
        var token = Login(); computer.Run(TimeSpan.FromHours(3)); store.RecordClock(); computer.Error = TimeSpan.FromHours(-2); store = Start();
        Assert.True(store.NeedsRevalidation(token));
        store.RevokeCloudUser(user.Id); computer.Error = TimeSpan.Zero;
        Assert.False(Works(token)); Assert.False(store.NeedsRevalidation(token)); Assert.False(store.HasExpired(token)); Assert.Empty(store.ActiveCloudSessions());
    }

    [Fact]
    public void ARestoredBackupBringsNoSessionToReuse()
    {
        var ring = Path.Combine(path, "keyring.json"); var recovery = Path.Combine(path, "recovery.key");
        var secret = KeyVault.Create(ring, recovery, "Clock test master passphrase");
        var source = new SqlitePosStore(Path.Combine(path, "source.db"), installation, secret, computer); source.Initialize();
        var token = source.BeginCloudSession(Grant(), "refresh").AccessToken;
        BackupArchive.Create(Path.Combine(path, "source.db"), ring, secret, Path.Combine(path, "archive"), installation);
        var target = new SqlitePosStore(Path.Combine(path, "target.db"), installation with { DeviceId = Guid.NewGuid() }, key, computer); target.Initialize();
        target.StageRestore(Path.Combine(path, "archive"), recovery);
        Assert.Null(target.AuthenticateCloudSession(token)); Assert.False(target.NeedsRevalidation(token)); Assert.Empty(target.ActiveCloudSessions());
    }

    [Fact]
    public void AStoppedServiceLosesAtMostTheLastMinute()
    {
        var token = Login();
        for (var i = 0; i < 180; i++) { computer.Run(TimeSpan.FromSeconds(20)); Assert.True(Works(token)); }
        computer.Error = TimeSpan.FromMinutes(-7); store = Start(); // One hour in use, and a date seven minutes earlier.
        Assert.False(Works(token)); Assert.True(store.NeedsRevalidation(token));
    }
}
