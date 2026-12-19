using System.Buffers.Binary;
using System.Security.Cryptography;
using Agropecuaria.Application;
using Agropecuaria.Domain;
using SkiaSharp;

namespace Agropecuaria.Infrastructure;

public static class ImageCodec
{
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static RuleViolation Invalid() => new("Imagen inválida, animada, incompleta o demasiado grande.");

    public static byte[] Compress(byte[] input, string mime)
    {
        if (input is not { Length: > 12 and <= ProductImages.MaxInput }) throw Invalid();
        var expected = mime switch
        {
            "image/jpeg" when input[0] == 255 && input[1] == 216 && input[2] == 255 => SKEncodedImageFormat.Jpeg,
            "image/png" when input.AsSpan(1, 3).SequenceEqual("PNG"u8) => SKEncodedImageFormat.Png,
            "image/webp" when input.AsSpan(8, 4).SequenceEqual("WEBP"u8) => SKEncodedImageFormat.Webp,
            _ => throw Invalid()
        };
        using var data = SKData.CreateCopy(input);
        using var codec = SKCodec.Create(data) ?? throw Invalid();
        var (w, h) = (codec.Info.Width, codec.Info.Height);
        if (codec.EncodedFormat != expected || w is < 1 or > 8192 || h is < 1 or > 8192 ||
            (long)w * h > 20_000_000 || codec.FrameCount > 1) throw Invalid();
        if (expected == SKEncodedImageFormat.Png) RejectAnimatedPng(input);
        using var pixels = Decode(codec);
        using var original = SKImage.FromBitmap(pixels);
        var origin = (int)codec.EncodedOrigin;
        var swapped = origin >= 5;
        // Render from decoded pixels only. The new file contains no source metadata or appended data.
        foreach (var (edge, quality) in new[] { (ProductImages.Edge, 78), (896, 68), (704, 58), (512, 50), (320, 45) })
        {
            var ratio = Math.Min(1d, (double)edge / Math.Max(w, h));
            var width = Math.Max(1, (int)Math.Round(w * ratio));
            var height = Math.Max(1, (int)Math.Round(h * ratio));
            using var target = new SKBitmap(swapped ? height : width, swapped ? width : height);
            using (var canvas = new SKCanvas(target))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Translate(target.Width / 2f, target.Height / 2f);
                canvas.RotateDegrees(origin switch { 3 or 4 => 180, 5 or 8 => -90, 6 or 7 => 90, _ => 0 });
                if (origin is 2 or 4 or 5 or 7) canvas.Scale(-1, 1);
                canvas.DrawImage(original, SKRect.Create(-width / 2f, -height / 2f, width, height),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            }
            using var image = SKImage.FromBitmap(target);
            using var result = image.Encode(SKEncodedImageFormat.Webp, quality) ?? throw Invalid();
            if (result.Size is > 0 and <= ProductImages.MaxBytes) return result.ToArray();
        }
        throw Invalid();
    }

    private static SKBitmap Decode(SKCodec codec)
    {
        var bitmap = new SKBitmap(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        try
        {
            if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) throw Invalid();
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    private static void RejectAnimatedPng(ReadOnlySpan<byte> bytes)
    {
        var chunks = bytes[8..];
        while (chunks.Length >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(chunks);
            if (length > chunks.Length - 12 || chunks.Slice(4, 4).SequenceEqual("acTL"u8)) throw Invalid();
            if (chunks.Slice(4, 4).SequenceEqual("IEND"u8)) return;
            chunks = chunks[(12 + (int)length)..];
        }
        throw Invalid();
    }

    public static void Verify(string hash, byte[] bytes)
    {
        ProductImages.RequireHash(hash);
        if (bytes is not { Length: > 20 and <= ProductImages.MaxBytes } || Hash(bytes) != hash ||
            !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) != bytes.Length - 8) throw Invalid();
        var chunks = bytes.AsSpan(12);
        var frames = 0;
        while (chunks.Length > 0)
        {
            if (chunks.Length < 8) throw Invalid();
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunks[4..]);
            if (size + (long)(size & 1) > chunks.Length - 8) throw Invalid();
            var name = chunks[..4];
            if (name.SequenceEqual("VP8 "u8) || name.SequenceEqual("VP8L"u8)) frames++;
            else if (!name.SequenceEqual("ALPH"u8) && !name.SequenceEqual("VP8X"u8)) throw Invalid();
            chunks = chunks[(8 + (int)size + (int)(size & 1))..];
        }
        if (frames != 1) throw Invalid();
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw Invalid();
        if (codec.EncodedFormat != SKEncodedImageFormat.Webp || codec.Info.Width is < 1 or > ProductImages.Edge ||
            codec.Info.Height is < 1 or > ProductImages.Edge || codec.FrameCount > 1) throw Invalid();
        using var decoded = Decode(codec);
    }
}
