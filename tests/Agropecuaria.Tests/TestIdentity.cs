using System.Buffers.Text;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace Agropecuaria.Tests;

// Stand-ins for the authenticator app, the mailbox and a token forger. Only for the disposable local stack.
internal static class TestIdentity
{
    // RFC 6238, SHA-1, 30 seconds, 6 digits: the same as any authenticator app.
    public static string Totp(string secret, DateTimeOffset? at = null)
    {
        var bits = string.Concat(secret.TrimEnd('=').Select(c => Convert.ToString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c), 2).PadLeft(5, '0')));
        var key = Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(i * 8, 8), 2)).ToArray();
        var counter = BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder((at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() / 30));
        var hash = HMACSHA1.HashData(key, counter); var offset = hash[^1] & 15;
        return ((System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset)) & int.MaxValue) % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    public static async Task<string> RecoveryCode(string email)
    {
        using var http = new HttpClient { BaseAddress = new Uri(TestStack.MailUrl) };
        for (var deadline = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < deadline; await Task.Delay(100))
        {
            var found = await http.GetFromJsonAsync<JsonElement>("api/v1/search?query=" + Uri.EscapeDataString($"to:\"{email}\""));
            if (found.GetProperty("messages").GetArrayLength() == 0) continue;
            var mail = await http.GetFromJsonAsync<JsonElement>("api/v1/message/" + found.GetProperty("messages")[0].GetProperty("ID").GetString());
            return Regex.Match(mail.GetProperty("Text").GetString() + mail.GetProperty("HTML").GetString(), @"\b\d{8}\b").Value;
        }
        throw new TimeoutException("No llegó el correo de recuperación.");
    }

    // Moves the last message of an account to the past, instead of waiting for the provider's clock.
    public static void Backdate(string email, TimeSpan age)
    {
        using var db = new NpgsqlConnection($"Host=127.0.0.1;Port={TestStack.Get("DB_PORT")};Database=postgres;Username=supabase_auth_admin;Password={TestStack.Get("POSTGRES_PASSWORD")};SSL Mode=Disable;Pooling=false"); db.Open();
        using var command = new NpgsqlCommand("UPDATE auth.users SET recovery_sent_at=recovery_sent_at-@age WHERE email=@email", db);
        command.Parameters.AddWithValue("age", age); command.Parameters.AddWithValue("email", email); if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Cuenta de prueba sin correo enviado.");
    }

    // What a provider with a weaker setting would allow: the account answers to an address that only its thief reads.
    public static void ChangeEmail(string email, string other)
    {
        using var db = new NpgsqlConnection($"Host=127.0.0.1;Port={TestStack.Get("DB_PORT")};Database=postgres;Username=supabase_auth_admin;Password={TestStack.Get("POSTGRES_PASSWORD")};SSL Mode=Disable;Pooling=false"); db.Open();
        using var command = new NpgsqlCommand("UPDATE auth.users SET email=@other WHERE email=@email", db);
        command.Parameters.AddWithValue("other", other); command.Parameters.AddWithValue("email", email); if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Cuenta de prueba inexistente.");
    }

    public static string Token(object claims, ECDsa? key = null, string? kid = null, string alg = "ES256")
    {
        using var stack = StackKey(out var stackKid);
        string Part(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
        var body = Part(new { alg, typ = "JWT", kid = kid ?? stackKid }) + "." + Part(claims);
        return body + "." + alg switch
        {
            "none" => "",
            // Algorithm confusion: the public key used as a shared secret.
            "HS256" => Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(TestStack.Get("JWKS")), Encoding.UTF8.GetBytes(body))),
            _ => Base64Url.EncodeToString((key ?? stack).SignData(Encoding.UTF8.GetBytes(body), HashAlgorithmName.SHA256))
        };
    }
    private static ECDsa StackKey(out string kid)
    {
        using var keys = JsonDocument.Parse(TestStack.Get("JWT_KEYS"));
        var key = keys.RootElement.EnumerateArray().First(k => k.GetProperty("kty").GetString() == "EC");
        byte[] Value(string name) => Base64Url.DecodeFromChars(key.GetProperty(name).GetString());
        kid = key.GetProperty("kid").GetString()!;
        return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = Value("d"), Q = new() { X = Value("x"), Y = Value("y") } });
    }
}
