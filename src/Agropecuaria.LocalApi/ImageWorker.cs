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
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var interval = 2;
            string? current = null;
            try
            {
                if (!transport.IsConfigured) state = "NotConfigured";
                else
                {
                    for (var i = 0; i < 8 && store.NextImage() is { } next; i++)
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
                    state = counts.PendingUploads + counts.PendingDownloads == 0 ? "UpToDate" : "Pending";
                }
                failures = 0;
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
                failures = Math.Min(failures + 1, 5);
                interval = Math.Min(60, 2 << failures);
            }
            await Task.Delay(TimeSpan.FromSeconds(interval + Random.Shared.NextDouble()), stoppingToken);
        }
    }
}
