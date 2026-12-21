using Agropecuaria.Infrastructure;

namespace Agropecuaria.LocalApi;

public sealed class BackupWorker(ServiceGate gate, AutomaticBackups backups, ILogger<BackupWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.WaitAsync(stoppingToken);
        if (!backups.Status.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(backups.Status.IntervalMinutes));
        do
        {
            try
            {
                var result = await backups.RunOnceAsync(false, stoppingToken);
                if (result.ErrorCode != null) log.LogWarning("Respaldo pendiente de revisión. Código {Code}", result.ErrorCode);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception) { log.LogError("No se pudo completar el respaldo automático. Se reintentará en el próximo ciclo."); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
