using System.Net;
using Agropecuaria.Application;
using Google;
using Google.Cloud.Storage.V1;

namespace Agropecuaria.Cloud.Infrastructure;

public interface IImageObjects
{
    Task<byte[]?> ReadAsync(string key, CancellationToken ct);
    Task CreateAsync(string key, byte[] bytes, CancellationToken ct);
}

public sealed class DevelopmentImageObjects(string root) : IImageObjects
{
    private string Resolve(string key)
    {
        var directory = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(directory, key));
        if (!path.StartsWith(directory, StringComparison.Ordinal)) throw new InvalidDataException();
        return path;
    }

    public async Task<byte[]?> ReadAsync(string key, CancellationToken ct)
    {
        var file = new FileInfo(Resolve(key));
        if (!file.Exists) return null;
        if (file.Length > ProductImages.MaxBytes) throw new InvalidDataException();
        return await File.ReadAllBytesAsync(file.FullName, ct);
    }

    public async Task CreateAsync(string key, byte[] bytes, CancellationToken ct)
    {
        var file = Resolve(key);
        var parent = Path.GetDirectoryName(file)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(parent);
        else Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            try { File.Move(temp, file, overwrite: false); }
            catch (IOException) when (File.Exists(file))
            {
                var existing = await ReadAsync(key, ct);
                if (!bytes.AsSpan().SequenceEqual(existing)) throw new InvalidDataException();
            }
        }
        finally { File.Delete(temp); }
    }
}

public sealed class GoogleImageObjects(StorageClient client, string bucket) : IImageObjects
{
    public async Task<byte[]?> ReadAsync(string key, CancellationToken ct)
    {
        try
        {
            using var output = new MemoryStream(new byte[ProductImages.MaxBytes], writable: true);
            output.SetLength(0);
            await client.DownloadObjectAsync(bucket, key, output, cancellationToken: ct);
            return output.ToArray();
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public async Task CreateAsync(string key, byte[] bytes, CancellationToken ct)
    {
        using var input = new MemoryStream(bytes, writable: false);
        try
        {
            await client.UploadObjectAsync(bucket, key, "image/webp", input,
                new UploadObjectOptions { IfGenerationMatch = 0 }, cancellationToken: ct);
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.PreconditionFailed)
        {
            var existing = await ReadAsync(key, ct);
            if (!bytes.AsSpan().SequenceEqual(existing)) throw new InvalidDataException();
        }
    }
}
