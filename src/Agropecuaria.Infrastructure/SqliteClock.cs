using System.Globalization;
using Agropecuaria.Application;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

// The proven time survives a restart, a power cut and a backup because it lives in the encrypted database (table clock_state).
public sealed partial class SqlitePosStore
{
    private readonly SessionClock clock = new(timeProvider ?? TimeProvider.System);
    private DateTimeOffset savedClock = DateTimeOffset.MinValue;
    private bool anomalyRecorded;
    private DateTimeOffset Now => clock.Read().Now;

    private void LoadClock()
    {
        using var db = Open();
        if (Scalar(db, null, "SELECT latest_utc FROM clock_state") is string saved)
            clock.Resume(savedClock = DateTimeOffset.Parse(saved, CultureInfo.InvariantCulture));
    }
    // At most one write a minute. What a power cut can lose is that minute.
    public void RecordClock()
    {
        var reading = clock.Read(); var anomaly = reading.WentBack && !anomalyRecorded;
        if (!anomaly && (!reading.Reliable || reading.Now - savedClock < TimeSpan.FromMinutes(1))) return;
        using var db = Open(); using var tx = db.BeginTransaction();
        if (anomaly) AuditWrite(db, tx, null, "ClockWentBack", null, reading.Now);
        if (reading.Reliable) SaveClock(db, tx, reading.Now);
        tx.Commit(); anomalyRecorded = reading.WentBack;
    }
    // The authority said what time it is and this computer agrees. It also undoes a date that was once wrongly ahead.
    private void TrustServerTime(SqliteConnection db, SqliteTransaction tx, DateTimeOffset utc) { clock.Trust(utc); SaveClock(db, tx, utc); }
    private void SaveClock(SqliteConnection db, SqliteTransaction tx, DateTimeOffset utc)
    {
        Execute(db, tx, "INSERT INTO clock_state VALUES(1,$now) ON CONFLICT(singleton) DO UPDATE SET latest_utc=$now", ("$now", Timestamp(utc)));
        savedClock = utc;
    }
}
