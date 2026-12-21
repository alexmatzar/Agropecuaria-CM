namespace Agropecuaria.LocalApi;

// A maintenance start cannot sell, pull, send, revalidate sessions or rotate backups.
// The updater releases the gate only after committing the package and verifying the database.
public sealed class ServiceGate(string? marker)
{
    public bool Blocked
    {
        get
        {
            if (marker == null) return false;
            try { _ = File.GetAttributes(marker); return true; }
            catch (FileNotFoundException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch (IOException) { return true; }
        }
    }

    public async Task WaitAsync(CancellationToken ct)
    {
        while (Blocked) await Task.Delay(250, ct);
    }
}
