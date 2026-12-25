using System.Net.NetworkInformation;
using Agropecuaria.Application;
using Agropecuaria.Infrastructure;

namespace Agropecuaria.LocalApi;

public sealed class SyncWorker(ServiceGate gate, SyncCoordinator coordinator, SqlitePosStore store, ILogger<SyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.WaitAsync(stoppingToken);
        var schedule = new SyncSchedule(store.EventsCommitted);
        NetworkChange.NetworkAvailabilityChanged += (_, e) => { if (e.IsAvailable) schedule.Network.Raise(); };
        while (!stoppingToken.IsCancellationRequested)
        {
            var run = new SyncRun(false);
            try { store.RecordClock(); run = await coordinator.RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // Keep the local POS running; never discard a pending event.
                logger.LogError(ex, "Error interno de sincronización; los pendientes permanecen en SQLite.");
            }
            try { await schedule.WaitAsync(run, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }
}
