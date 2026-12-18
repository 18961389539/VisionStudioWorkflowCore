using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace VisionStudio.Algorithms.Contracts;

public sealed record AlgorithmLicenseManifest(
    int SchemaVersion,
    string LicenseId,
    string Customer,
    AlgorithmLicenseTier Tier,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    string? MachineId,
    IReadOnlyList<string> EntitledPackages,
    string Algorithm,
    string CertificateBase64,
    string SignatureBase64);

public sealed record AlgorithmLicenseVerificationResult(
    bool Present,
    bool Valid,
    string? LicenseId,
    string? Customer,
    AlgorithmLicenseTier? Tier,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<string> EntitledPackages,
    string? Thumbprint,
    string? Error);

public static class AlgorithmLicenseValidator
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static AlgorithmLicenseManifest CreateSignedLicense(
        string licenseId,
        string customer,
        AlgorithmLicenseTier tier,
        DateTimeOffset expiresAt,
        IReadOnlyList<string> entitledPackages,
        string pfxPath,
        string pfxPassword,
        string? machineId = null,
        string algorithm = "RSA-SHA256")
    {
        using var cert = X509CertificateLoader.LoadPkcs12FromFile(
            Path.GetFullPath(pfxPath),
            pfxPassword,
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);

        var issuedAt = DateTimeOffset.UtcNow;
        var payload = ComputeLicensePayloadDigest(1, licenseId, customer, tier, issuedAt, expiresAt, machineId, entitledPackages);
        var signature = algorithm.ToUpperInvariant() switch
        {
            "RSA-SHA256" => SignRsa(cert, payload),
            "ECDSA-SHA256" => SignEcdsa(cert, payload),
            _ => throw new InvalidOperationException($"Unsupported license signature algorithm '{algorithm}'.")
        };

        return new AlgorithmLicenseManifest(
            SchemaVersion: 1,
            LicenseId: licenseId,
            Customer: customer,
            Tier: tier,
            IssuedAt: issuedAt,
            ExpiresAt: expiresAt,
            MachineId: machineId,
            EntitledPackages: entitledPackages,
            Algorithm: algorithm.ToUpperInvariant(),
            CertificateBase64: Convert.ToBase64String(cert.Export(X509ContentType.Cert)),
            SignatureBase64: Convert.ToBase64String(signature));
    }

    public static AlgorithmLicenseVerificationResult VerifyFile(
        string licensePath,
        string? trustedThumbprint = null,
        string? currentMachineId = null)
    {
        if (!File.Exists(licensePath))
            return new AlgorithmLicenseVerificationResult(false, false, null, null, null, null, [], null, "License file not found.");

        try
        {
            var manifest = JsonSerializer.Deserialize<AlgorithmLicenseManifest>(File.ReadAllBytes(licensePath), Json);
            if (manifest is null)
                return new AlgorithmLicenseVerificationResult(true, false, null, null, null, null, [], null, "Empty license payload.");
            return Verify(manifest, trustedThumbprint, currentMachineId);
        }
        catch (Exception ex) when (ex is JsonException or IOException or FormatException)
        {
            return new AlgorithmLicenseVerificationResult(true, false, null, null, null, null, [], null, $"Malformed license file: {ex.Message}");
        }
    }

    public static AlgorithmLicenseVerificationResult Verify(
        AlgorithmLicenseManifest manifest,
        string? trustedThumbprint = null,
        string? currentMachineId = null)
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
            return Invalid(manifest, thumbprint, $"License issuer thumbprint '{thumbprint}' is not trusted.");

        var payload = ComputeLicensePayloadDigest(
            manifest.SchemaVersion,
            manifest.LicenseId,
            manifest.Customer,
            manifest.Tier,
            manifest.IssuedAt,
            manifest.ExpiresAt,
            manifest.MachineId,
            manifest.EntitledPackages);

        var sigValid = manifest.Algorithm.ToUpperInvariant() switch
        {
            "RSA-SHA256" => VerifyRsa(cert, payload, sigBytes),
            "ECDSA-SHA256" => VerifyEcdsa(cert, payload, sigBytes),
            _ => false
        };
        if (!sigValid)
            return Invalid(manifest, thumbprint, "License cryptographic signature verification failed.");

        if (DateTimeOffset.UtcNow > manifest.ExpiresAt)
            return Invalid(manifest, thumbprint, $"Commercial algorithm license '{manifest.LicenseId}' expired at {manifest.ExpiresAt:u}.");

        if (!string.IsNullOrWhiteSpace(manifest.MachineId))
        {
            var expectedMachine = currentMachineId ?? Environment.MachineName;
            if (!string.Equals(manifest.MachineId.Trim(), expectedMachine.Trim(), StringComparison.OrdinalIgnoreCase))
                return Invalid(manifest, thumbprint, $"License is bound to machine '{manifest.MachineId}', current machine is '{expectedMachine}'.");
        }

        return new AlgorithmLicenseVerificationResult(
            Present: true,
            Valid: true,
            LicenseId: manifest.LicenseId,
            Customer: manifest.Customer,
            Tier: manifest.Tier,
            ExpiresAt: manifest.ExpiresAt,
            EntitledPackages: manifest.EntitledPackages ?? [],
            Thumbprint: thumbprint,
            Error: null);
    }

    private static AlgorithmLicenseVerificationResult Invalid(AlgorithmLicenseManifest manifest, string? thumbprint, string error) =>
        new(true, false, manifest.LicenseId, manifest.Customer, manifest.Tier, manifest.ExpiresAt, [], thumbprint, error);

    private static byte[] ComputeLicensePayloadDigest(
        int schemaVersion,
        string licenseId,
        string customer,
        AlgorithmLicenseTier tier,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        string? machineId,
        IReadOnlyList<string> entitledPackages)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            schemaVersion,
            licenseId,
            customer,
            tier = tier.ToString(),
            issuedAt = issuedAt.ToUnixTimeMilliseconds(),
            expiresAt = expiresAt.ToUnixTimeMilliseconds(),
            machineId = machineId ?? string.Empty,
            entitledPackages = (entitledPackages ?? []).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()
        });
        return SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
    }

    private static byte[] SignRsa(X509Certificate2 cert, byte[] digest)
    {
        using var rsa = cert.GetRSAPrivateKey() ?? throw new InvalidOperationException("License certificate has no RSA private key.");
        return rsa.SignHash(digest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static byte[] SignEcdsa(X509Certificate2 cert, byte[] digest)
    {
        using var ecdsa = cert.GetECDsaPrivateKey() ?? throw new InvalidOperationException("License certificate has no ECDSA private key.");
        return ecdsa.SignHash(digest);
    }

    private static bool VerifyRsa(X509Certificate2 cert, byte[] digest, byte[] sig)
    {
        using var rsa = cert.GetRSAPublicKey();
        return rsa is not null && rsa.VerifyHash(digest, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static bool VerifyEcdsa(X509Certificate2 cert, byte[] digest, byte[] sig)
    {
        using var ecdsa = cert.GetECDsaPublicKey();
        return ecdsa is not null && ecdsa.VerifyHash(digest, sig);
    }

    private static string NormalizeThumbprint(string value) =>
        new(value.Where(char.IsLetterOrDigit).ToArray());
}
