using System.Net.NetworkInformation;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Infrastructure;

namespace Agropecuaria.LocalApi;

public sealed class ImageWorker(ServiceGate gate, SqlitePosStore store, IImageTransport transport, ILogger<ImageWorker> log) : BackgroundService
{
    private volatile string state = "NotConfigured";
    public ImageTransferStatus Status
    {
        get
        {
            var status = store.ImageStatus(state);
            return status.State == "UpToDate" && status.PendingDownloads + status.PendingUploads > 0
                ? status with { State = "Pending" } : status;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.WaitAsync(stoppingToken);
        var schedule = new SyncSchedule(store.PageApplied);
        NetworkChange.NetworkAvailabilityChanged += (_, e) => { if (e.IsAvailable) schedule.Network.Raise(); };
        while (!stoppingToken.IsCancellationRequested)
        {
            var run = new SyncRun(true);
            TimeSpan? idle = null;
            string? current = null;
            try
            {
                if (!transport.IsConfigured) state = "NotConfigured";
                else
                {
                    // Each photo is tried once per cycle, even if its deferral expires meanwhile.
                    var tried = new HashSet<string>();
                    while (store.NextImage() is { } next && tried.Add(next.Hash))
                    {
                        current = next.Hash;
                        state = "Syncing";
                        if (next.Bytes != null)
                        {
                            await transport.UploadAsync(current, next.Bytes, stoppingToken);
                            store.ConfirmImage(current, null);
                        }
                        else
                        {
                            var content = await transport.DownloadAsync(current, stoppingToken);
                            if (content == null) store.DeferImage(current);
                            else store.ConfirmImage(current, content);
                        }
                        current = null;
                    }
                    var counts = store.ImageStatus(state);
                    state = counts.PendingUploads + counts.PendingDownloads > 0 ? "Pending" : "UpToDate";
                    // A photo that its till has not uploaded yet waits for the next pull; it must not poll the cloud.
                    if (counts.PendingUploads > 0) idle = TimeSpan.FromSeconds(10); // DeferImage uses the same delay.
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                state = ex is CloudUnavailable ? "Offline" : "AttentionRequired";
                log.LogWarning("Transferencia de imágenes pendiente ({State}). Se reintentará.", state);
                if (current != null)
                {
                    try { store.DeferImage(current); }
                    catch (Exception) { log.LogWarning("No se pudo reprogramar la imagen."); }
                }
                run = new(false, (ex as CloudUnavailable)?.RetryAfter);
            }
            await schedule.WaitAsync(run, stoppingToken, idle);
        }
    }
}
