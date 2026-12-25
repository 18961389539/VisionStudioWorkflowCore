using System.Buffers.Binary;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace VisionStudio.Abstractions;

public sealed record DeviceFingerprintInfo(
    string Fingerprint,
    string MachineName,
    string OsDescription,
    IReadOnlyList<string> Signals);

public sealed record CommercialLicenseManifest(
    int SchemaVersion,
    string LicenseId,
    string Customer,
    string Tier,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> DeviceFingerprints,
    IReadOnlyList<string> EntitledFeatures,
    IReadOnlyList<string> EntitledNodeTypes,
    IReadOnlyList<string> EntitledPackages,
    int? MaxWorkflowNodes,
    int? MaxConcurrentCameras,
    string Algorithm,
    string CertificateBase64,
    string SignatureBase64);

public sealed record CommercialLicenseVerificationResult(
    bool Present,
    bool Valid,
    bool Expired,
    bool Revoked,
    bool FingerprintMatched,
    string? LicenseId,
    string? Customer,
    string? Tier,
    DateTimeOffset? IssuedAt,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<string> DeviceFingerprints,
    IReadOnlyList<string> EntitledFeatures,
    IReadOnlyList<string> EntitledNodeTypes,
    IReadOnlyList<string> EntitledPackages,
    int? MaxWorkflowNodes,
    int? MaxConcurrentCameras,
    string? Thumbprint,
    string? Error);

public sealed record RevokedLicenseEntry(
    string LicenseId,
    DateTimeOffset RevokedAt,
    string Reason);

public sealed record LicenseRevocationManifest(
    int SchemaVersion,
    string CrlId,
    DateTimeOffset IssuedAt,
    IReadOnlyList<RevokedLicenseEntry> Entries,
    string Algorithm,
    string CertificateBase64,
    string SignatureBase64);

public sealed record CrlVerificationResult(
    bool Valid,
    string? CrlId,
    DateTimeOffset? IssuedAt,
    int EntryCount,
    string? Thumbprint,
    string? Error);

public static class DeviceFingerprintService
{
    public static DeviceFingerprintInfo GetCurrentFingerprint()
    {
        var signals = new List<string>();

        var machineId = ReadOsMachineId();
        if (!string.IsNullOrWhiteSpace(machineId))
            signals.Add($"os-id:{machineId.Trim()}");

        signals.Add($"machine:{Environment.MachineName}");
        signals.Add($"arch:{RuntimeInformation.OSArchitecture}");

        try
        {
            var macs = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .Select(n => n.GetPhysicalAddress().ToString())
                .Where(m => !string.IsNullOrWhiteSpace(m) && m != "000000000000")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                .Take(2)
                .ToArray();
            foreach (var mac in macs)
                signals.Add($"mac:{mac.ToUpperInvariant()}");
        }
        catch
        {
            // Ignore restricted network interface enumeration
        }

        var canonical = string.Join("|", signals);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        return new DeviceFingerprintInfo(hash, Environment.MachineName, RuntimeInformation.OSDescription, signals);
    }

    private static string? ReadOsMachineId()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                return key?.GetValue("MachineGuid")?.ToString();
            }

            foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
            {
                if (File.Exists(path))
                {
                    var text = File.ReadAllText(path).Trim();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
        }
        catch
        {
            // Fallback to machine name + MAC signals
        }
        return null;
    }
}

public static class CommercialLicenseValidator
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static CommercialLicenseManifest CreateSignedLicense(
        string licenseId,
        string customer,
        string tier,
        DateTimeOffset expiresAt,
        IReadOnlyList<string> deviceFingerprints,
        IReadOnlyList<string> entitledFeatures,
        IReadOnlyList<string> entitledNodeTypes,
        IReadOnlyList<string> entitledPackages,
        int? maxWorkflowNodes,
        int? maxConcurrentCameras,
        string pfxPath,
        string pfxPassword,
        string algorithm = "RSA-SHA256")
    {
        using var cert = X509CertificateLoader.LoadPkcs12FromFile(
            Path.GetFullPath(pfxPath),
            pfxPassword,
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);

        var issuedAt = DateTimeOffset.UtcNow;
        var payload = ComputeLicenseDigest(
            1, licenseId, customer, tier, issuedAt, expiresAt,
            deviceFingerprints, entitledFeatures, entitledNodeTypes, entitledPackages,
            maxWorkflowNodes, maxConcurrentCameras);
        var signature = SignPayload(cert, payload, algorithm);

        return new CommercialLicenseManifest(
            SchemaVersion: 1,
            LicenseId: licenseId,
            Customer: customer,
            Tier: tier,
            IssuedAt: issuedAt,
            ExpiresAt: expiresAt,
            DeviceFingerprints: deviceFingerprints,
            EntitledFeatures: entitledFeatures,
            EntitledNodeTypes: entitledNodeTypes,
            EntitledPackages: entitledPackages,
            MaxWorkflowNodes: maxWorkflowNodes,
            MaxConcurrentCameras: maxConcurrentCameras,
            Algorithm: algorithm.ToUpperInvariant(),
            CertificateBase64: Convert.ToBase64String(cert.Export(X509ContentType.Cert)),
            SignatureBase64: Convert.ToBase64String(signature));
    }

    public static CommercialLicenseVerificationResult VerifyFile(
        string licensePath,
        string? trustedThumbprint = null,
        string? currentFingerprint = null,
        IReadOnlySet<string>? revokedLicenseIds = null,
        DateTimeOffset? now = null)
    {
        if (!File.Exists(licensePath))
            return NotPresent("License file not found.");

        try
        {
            var manifest = JsonSerializer.Deserialize<CommercialLicenseManifest>(File.ReadAllBytes(licensePath), JsonOptions);
            if (manifest is null)
                return Invalid(null, null, "Empty license payload.");
            return Verify(manifest, trustedThumbprint, currentFingerprint, revokedLicenseIds, now);
        }
        catch (Exception ex) when (ex is JsonException or IOException or FormatException)
        {
            return Invalid(null, null, $"Malformed license file: {ex.Message}");
        }
    }

    public static CommercialLicenseVerificationResult Verify(
        CommercialLicenseManifest manifest,
        string? trustedThumbprint = null,
        string? currentFingerprint = null,
        IReadOnlySet<string>? revokedLicenseIds = null,
        DateTimeOffset? now = null)
    {
        if (manifest.SchemaVersion != 1)
            return Invalid(manifest, null, $"Unsupported license schemaVersion {manifest.SchemaVersion}.");
        if (string.IsNullOrWhiteSpace(manifest.LicenseId) || string.IsNullOrWhiteSpace(manifest.Customer))
            return Invalid(manifest, null, "LicenseId and Customer are required.");

        byte[] certBytes;
        byte[] sigBytes;
        try
        {
            certBytes = Convert.FromBase64String(manifest.CertificateBase64);
            sigBytes = Convert.FromBase64String(manifest.SignatureBase64);
        }
        catch (FormatException)
        {
            return Invalid(manifest, null, "License certificate/signature base64 encoding is invalid.");
        }

        using var cert = X509CertificateLoader.LoadCertificate(certBytes);
        var thumbprint = NormalizeThumbprint(cert.Thumbprint);
        if (!string.IsNullOrWhiteSpace(trustedThumbprint) &&
            !string.Equals(thumbprint, NormalizeThumbprint(trustedThumbprint), StringComparison.OrdinalIgnoreCase))
        {
            return Invalid(manifest, thumbprint, $"License certificate thumbprint '{thumbprint}' is not trusted.");
        }

        var payload = ComputeLicenseDigest(
            manifest.SchemaVersion, manifest.LicenseId, manifest.Customer, manifest.Tier,
            manifest.IssuedAt, manifest.ExpiresAt,
            manifest.DeviceFingerprints, manifest.EntitledFeatures, manifest.EntitledNodeTypes, manifest.EntitledPackages,
            manifest.MaxWorkflowNodes, manifest.MaxConcurrentCameras);

        if (!VerifySignature(cert, payload, sigBytes, manifest.Algorithm))
            return Invalid(manifest, thumbprint, "License signature verification failed.");

        var effectiveNow = now ?? DateTimeOffset.UtcNow;
        var expired = manifest.ExpiresAt <= effectiveNow;
        var revoked = revokedLicenseIds is not null && revokedLicenseIds.Contains(manifest.LicenseId);

        var fpMatched = manifest.DeviceFingerprints.Count == 0 ||
                        manifest.DeviceFingerprints.Any(fp => string.Equals(fp, "*", StringComparison.Ordinal)) ||
                        (!string.IsNullOrWhiteSpace(currentFingerprint) &&
                         manifest.DeviceFingerprints.Any(fp => string.Equals(fp, currentFingerprint, StringComparison.OrdinalIgnoreCase)));

        string? error = null;
        if (revoked) error = $"License '{manifest.LicenseId}' has been revoked.";
        else if (expired) error = $"License '{manifest.LicenseId}' expired at {manifest.ExpiresAt:O}.";
        else if (!fpMatched) error = $"License '{manifest.LicenseId}' is not bound to device fingerprint '{currentFingerprint ?? "unknown"}'.";

        return new CommercialLicenseVerificationResult(
            Present: true,
            Valid: error is null,
            Expired: expired,
            Revoked: revoked,
            FingerprintMatched: fpMatched,
            LicenseId: manifest.LicenseId,
            Customer: manifest.Customer,
            Tier: manifest.Tier,
            IssuedAt: manifest.IssuedAt,
            ExpiresAt: manifest.ExpiresAt,
            DeviceFingerprints: manifest.DeviceFingerprints,
            EntitledFeatures: manifest.EntitledFeatures,
            EntitledNodeTypes: manifest.EntitledNodeTypes,
            EntitledPackages: manifest.EntitledPackages,
            MaxWorkflowNodes: manifest.MaxWorkflowNodes,
            MaxConcurrentCameras: manifest.MaxConcurrentCameras,
            Thumbprint: thumbprint,
            Error: error);
    }

    public static LicenseRevocationManifest CreateSignedCrl(
        string crlId,
        IReadOnlyList<RevokedLicenseEntry> entries,
        string pfxPath,
        string pfxPassword,
        string algorithm = "RSA-SHA256")
    {
        using var cert = X509CertificateLoader.LoadPkcs12FromFile(
            Path.GetFullPath(pfxPath),
            pfxPassword,
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);

        var issuedAt = DateTimeOffset.UtcNow;
        var payload = ComputeCrlDigest(1, crlId, issuedAt, entries);
        var signature = SignPayload(cert, payload, algorithm);

        return new LicenseRevocationManifest(
            SchemaVersion: 1,
            CrlId: crlId,
            IssuedAt: issuedAt,
            Entries: entries,
            Algorithm: algorithm.ToUpperInvariant(),
            CertificateBase64: Convert.ToBase64String(cert.Export(X509ContentType.Cert)),
            SignatureBase64: Convert.ToBase64String(signature));
    }

    public static CrlVerificationResult VerifyCrl(LicenseRevocationManifest crl, string? trustedThumbprint = null)
    {
        if (crl.SchemaVersion != 1 || string.IsNullOrWhiteSpace(crl.CrlId))
            return new CrlVerificationResult(false, crl.CrlId, crl.IssuedAt, crl.Entries.Count, null, "Invalid CRL schema or CrlId.");

        try
        {
            var certBytes = Convert.FromBase64String(crl.CertificateBase64);
            var sigBytes = Convert.FromBase64String(crl.SignatureBase64);
            using var cert = X509CertificateLoader.LoadCertificate(certBytes);
            var thumbprint = NormalizeThumbprint(cert.Thumbprint);
            if (!string.IsNullOrWhiteSpace(trustedThumbprint) &&
                !string.Equals(thumbprint, NormalizeThumbprint(trustedThumbprint), StringComparison.OrdinalIgnoreCase))
            {
                return new CrlVerificationResult(false, crl.CrlId, crl.IssuedAt, crl.Entries.Count, thumbprint, $"CRL thumbprint '{thumbprint}' is not trusted.");
            }

            var payload = ComputeCrlDigest(crl.SchemaVersion, crl.CrlId, crl.IssuedAt, crl.Entries);
            if (!VerifySignature(cert, payload, sigBytes, crl.Algorithm))
                return new CrlVerificationResult(false, crl.CrlId, crl.IssuedAt, crl.Entries.Count, thumbprint, "CRL signature verification failed.");

            return new CrlVerificationResult(true, crl.CrlId, crl.IssuedAt, crl.Entries.Count, thumbprint, null);
        }
        catch (Exception ex)
        {
            return new CrlVerificationResult(false, crl.CrlId, crl.IssuedAt, crl.Entries.Count, null, $"CRL verification error: {ex.Message}");
        }
    }

    private static CommercialLicenseVerificationResult NotPresent(string error) => new(
        false, false, false, false, false, null, null, null, null, null,
        [], [], [], [], null, null, null, error);

    private static CommercialLicenseVerificationResult Invalid(CommercialLicenseManifest? m, string? thumbprint, string error) => new(
        true, false, false, false, false, m?.LicenseId, m?.Customer, m?.Tier, m?.IssuedAt, m?.ExpiresAt,
        m?.DeviceFingerprints ?? [], m?.EntitledFeatures ?? [], m?.EntitledNodeTypes ?? [], m?.EntitledPackages ?? [],
        m?.MaxWorkflowNodes, m?.MaxConcurrentCameras, thumbprint, error);

    private static byte[] SignPayload(X509Certificate2 cert, byte[] payload, string algorithm) =>
        algorithm.ToUpperInvariant() switch
        {
            "RSA-SHA256" => cert.GetRSAPrivateKey()?.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                ?? throw new InvalidOperationException("Certificate has no RSA private key."),
            "ECDSA-SHA256" => cert.GetECDsaPrivateKey()?.SignData(payload, HashAlgorithmName.SHA256)
                ?? throw new InvalidOperationException("Certificate has no ECDSA private key."),
            _ => throw new InvalidOperationException($"Unsupported signature algorithm '{algorithm}'.")
        };

    private static bool VerifySignature(X509Certificate2 cert, byte[] payload, byte[] sigBytes, string algorithm) =>
        algorithm.ToUpperInvariant() switch
        {
            "RSA-SHA256" => cert.GetRSAPublicKey()?.VerifyData(payload, sigBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) ?? false,
            "ECDSA-SHA256" => cert.GetECDsaPublicKey()?.VerifyData(payload, sigBytes, HashAlgorithmName.SHA256) ?? false,
            _ => false
        };

    private static byte[] ComputeLicenseDigest(
        int schemaVersion,
        string licenseId,
        string customer,
        string tier,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        IReadOnlyList<string> deviceFingerprints,
        IReadOnlyList<string> entitledFeatures,
        IReadOnlyList<string> entitledNodeTypes,
        IReadOnlyList<string> entitledPackages,
        int? maxWorkflowNodes,
        int? maxConcurrentCameras)
    {
        using var ms = new MemoryStream();
        WriteInt32(ms, schemaVersion);
        WriteUtf8(ms, licenseId);
        WriteUtf8(ms, customer);
        WriteUtf8(ms, tier);
        WriteInt64(ms, issuedAt.ToUnixTimeSeconds());
        WriteInt64(ms, expiresAt.ToUnixTimeSeconds());
        WriteStringList(ms, deviceFingerprints);
        WriteStringList(ms, entitledFeatures);
        WriteStringList(ms, entitledNodeTypes);
        WriteStringList(ms, entitledPackages);
        WriteInt32(ms, maxWorkflowNodes ?? -1);
        WriteInt32(ms, maxConcurrentCameras ?? -1);
        return SHA256.HashData(ms.ToArray());
    }

    private static byte[] ComputeCrlDigest(int schemaVersion, string crlId, DateTimeOffset issuedAt, IReadOnlyList<RevokedLicenseEntry> entries)
    {
        using var ms = new MemoryStream();
        WriteInt32(ms, schemaVersion);
        WriteUtf8(ms, crlId);
        WriteInt64(ms, issuedAt.ToUnixTimeSeconds());
        WriteInt32(ms, entries.Count);
        foreach (var e in entries.OrderBy(x => x.LicenseId, StringComparer.Ordinal))
        {
            WriteUtf8(ms, e.LicenseId);
            WriteInt64(ms, e.RevokedAt.ToUnixTimeSeconds());
            WriteUtf8(ms, e.Reason);
        }
        return SHA256.HashData(ms.ToArray());
    }

    private static void WriteStringList(Stream s, IReadOnlyList<string> items)
    {
        var sorted = items.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        WriteInt32(s, sorted.Length);
        foreach (var item in sorted)
            WriteUtf8(s, item);
    }

    private static void WriteInt32(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt64(Stream s, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUtf8(Stream s, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        WriteInt32(s, bytes.Length);
        s.Write(bytes);
    }

    private static string NormalizeThumbprint(string thumbprint) =>
        thumbprint.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
}
