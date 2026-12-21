using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;

namespace Agropecuaria.LocalApi;

[SupportedOSPlatform("windows")]
internal static class WindowsProtection
{
    public static void VerifyInstallation(string root)
    {
        var service = (SecurityIdentifier)new NTAccount(@"NT SERVICE\Agropecuaria.LocalApi").Translate(typeof(SecurityIdentifier));
        using var current = WindowsIdentity.GetCurrent();
        if (current.User != service) throw new UnauthorizedAccessException("Identidad de servicio incorrecta.");
        var data = Path.Combine(root, ".data");
        var security = Path.Combine(data, "security");
        Check(new DirectoryInfo(root), false);
        Check(new FileInfo(Path.Combine(root, "service.json")), false);
        Check(new DirectoryInfo(data), true);
        Check(new DirectoryInfo(security), false);
        Check(new FileInfo(Path.Combine(security, "keyring.json")), false);
        Check(new FileInfo(Path.Combine(data, "local.secure.db")), true);
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var file = new FileInfo(Path.Combine(data, "local.secure.db" + suffix));
            if (file.Exists) Check(file, true);
        }

        void Check(FileSystemInfo path, bool mutable)
        {
            if (!path.Exists || (path.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Ruta de servicio ausente o redirigida.");
            FileSystemSecurity acl = path is DirectoryInfo folder ? folder.GetAccessControl() : ((FileInfo)path).GetAccessControl();
            if (!mutable && acl.GetOwner(typeof(SecurityIdentifier))?.Value is not ("S-1-5-18" or "S-1-5-32-544"))
                throw new UnauthorizedAccessException("Propietario de configuración inesperado.");
            var serviceRead = false;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                var sid = rule.IdentityReference.Value;
                if (sid is "S-1-5-18" or "S-1-5-32-544") continue;
                var permitted = (mutable ? FileSystemRights.Modify : FileSystemRights.ReadAndExecute) | FileSystemRights.Synchronize;
                if (sid != service.Value || (rule.FileSystemRights & ~permitted) != 0)
                    throw new UnauthorizedAccessException("Permisos de servicio excesivos.");
                serviceRead |= (rule.FileSystemRights & FileSystemRights.ReadData) != 0;
            }
            if (!serviceRead) throw new UnauthorizedAccessException("El servicio no puede leer la instalación.");
        }
    }
}

// Certificate changes take effect on the next TLS handshake, without stopping the till.
internal sealed class LocalCertificates(string settingsPath) : IDisposable
{
    private readonly Dictionary<string, X509Certificate2> active = new(StringComparer.OrdinalIgnoreCase);
    private DateTime changed;
    private X509Certificate2? selected;

    public X509Certificate2 Current()
    {
        lock (active)
        {
            var stamp = File.GetLastWriteTimeUtc(settingsPath);
            if (selected == null || stamp != changed)
            {
                using var input = new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var settings = JsonDocument.Parse(input);
                var pin = settings.RootElement.GetProperty("LocalApi").GetProperty("CertificateThumbprint").GetString();
                if (pin is not { Length: 40 } || !pin.All(Uri.IsHexDigit)) throw new InvalidDataException("Huella TLS incorrecta.");
                if (!active.TryGetValue(pin, out var cert))
                {
                    using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
                    store.Open(OpenFlags.ReadOnly);
                    var matches = store.Certificates.Find(X509FindType.FindByThumbprint, pin, false);
                    if (matches.Count != 1) throw new InvalidOperationException("Falta el certificado TLS.");
                    cert = matches[0];
                    Validate(cert);
                    using var roots = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
                    roots.Open(OpenFlags.ReadOnly);
                    if (!roots.Certificates.Contains(cert)) throw new InvalidOperationException("Certificado fuera del almacén de confianza.");
                    active.Add(pin, cert);
                }
                selected = cert;
                changed = stamp;
            }
            if (selected.NotAfter.ToUniversalTime() <= DateTime.UtcNow || selected.NotBefore.ToUniversalTime() > DateTime.UtcNow)
                throw new InvalidOperationException("Certificado local fuera de vigencia.");
            return selected;
        }
    }

    private static void Validate(X509Certificate2 cert)
    {
        using var key = cert.GetRSAPrivateKey();
        var san = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().SingleOrDefault();
        var eku = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
        if (key == null || key.KeySize < 3072 || san == null || !san.EnumerateIPAddresses().SequenceEqual([IPAddress.Loopback]) ||
            !san.EnumerateDnsNames().SequenceEqual(["localhost"], StringComparer.OrdinalIgnoreCase) ||
            cert.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault()?.CertificateAuthority != false ||
            eku == null || !eku.EnhancedKeyUsages.Cast<Oid>().Any(x => x.Value == "1.3.6.1.5.5.7.3.1"))
            throw new InvalidOperationException("Certificado TLS local incompatible.");
    }

    public void Dispose()
    {
        foreach (var cert in active.Values) cert.Dispose();
    }
}
