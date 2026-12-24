using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Domain;

namespace Agropecuaria.Cloud.Infrastructure;

public interface IImageObjects
{
    Task<byte[]?> ReadAsync(string key, CancellationToken ct);
    Task CreateAsync(string key, byte[] bytes, CancellationToken ct);
}

// Private bucket. Supabase Storage answers HTTP 400 for most failures; the real result is in the JSON body.
public sealed class SupabaseImageObjects(SupabaseClient supabase) : IImageObjects
{
    private const string Bucket = "product-images";

    // Null means that the object was proved absent. A denied or failed read never counts as absence.
    public async Task<byte[]?> ReadAsync(string key, CancellationToken ct)
    {
        using var response = await supabase.SendAsync(HttpMethod.Get, $"storage/v1/object/authenticated/{Bucket}/{key}", null, null, null, ct);
        if (!response.IsSuccessStatusCode) return await ErrorAsync(response, ct) == "NoSuchKey" ? null : throw Unavailable();
        if (response.Content.Headers.ContentLength > ProductImages.MaxBytes) throw new OperationConflict("El objeto guardado excede el límite de imagen.");
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task CreateAsync(string key, byte[] bytes, CancellationToken ct)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/webp");
        using var response = await supabase.SendAsync(HttpMethod.Post, $"storage/v1/object/{Bucket}/{key}", content, null, "false", ct);
        if (response.IsSuccessStatusCode) return;
        if (await ErrorAsync(response, ct) is not ("KeyAlreadyExists" or "ResourceAlreadyExists")) throw Unavailable();
        // Another product, terminal or a lost receipt stored it first. Accept only identical bytes.
        if (await ReadAsync(key, ct) is not { } stored || !stored.AsSpan().SequenceEqual(bytes)) throw new OperationConflict("El objeto guardado no coincide con la imagen.");
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var code) ? code.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
    private static CloudUnavailable Unavailable() => new("Almacenamiento temporalmente no disponible.");
}
