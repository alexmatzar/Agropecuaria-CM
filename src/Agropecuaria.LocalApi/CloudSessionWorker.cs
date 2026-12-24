using System.Net.NetworkInformation;
using Agropecuaria.Application;

namespace Agropecuaria.LocalApi;

// PullReportsMembers: an active commercial pull already announces role changes and revocations every minute.
public sealed record IdentityMode(bool LegacyDevelopment, bool PullReportsMembers = false);
public sealed class CloudSessionWorker(ServiceGate gate, CloudOperatorService cloud, SyncCoordinator sync, IdentityMode mode, ILogger<CloudSessionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.WaitAsync(stoppingToken);
        if (mode.LegacyDevelopment) return;
        var schedule = new SyncSchedule(sync.MembersChanged);
        NetworkChange.NetworkAvailabilityChanged += (_, e) => { if (e.IsAvailable) schedule.Network.Raise(); };
        TimeSpan? idle = mode.PullReportsMembers ? TimeSpan.FromMinutes(15) : null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var run = new SyncRun(false);
            try { run = await cloud.RevalidateAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Falló la revalidación de identidad; no se extenderá la autorización sin conexión."); }
            try { await schedule.WaitAsync(run, stoppingToken, idle); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }
}
