using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace VisionStudio.OfflineTool;

public static class IntegrityAndSigning
{
    public const string ChecksumFileName = "SHA256SUMS";
    public const string SignatureFileName = "signature.json";
    public const string RawSignatureFileName = "signature.sig";
    public const string CertificateFileName = "publisher.cer";

    private static readonly HashSet<string> SignatureMetadataFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ChecksumFileName,
        SignatureFileName,
        RawSignatureFileName,
        CertificateFileName
    };

    public static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static string WriteSha256Sums(string rootDir, string? outputPath = null)
    {
        var fullRoot = Path.GetFullPath(rootDir);
        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException($"Directory not found: {fullRoot}");

        var targetPath = Path.GetFullPath(outputPath ?? Path.Combine(fullRoot, ChecksumFileName));
        var lines = Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(fullRoot, file).Replace('\\', '/'))
            .Where(rel => !SignatureMetadataFiles.Contains(rel) && !string.Equals(Path.GetFullPath(Path.Combine(fullRoot, rel)), targetPath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(rel => rel, StringComparer.Ordinal)
            .Select(rel => $"{ComputeFileSha256(Path.Combine(fullRoot, rel))}  {rel}")
            .ToArray();

        File.WriteAllLines(targetPath, lines, new UTF8Encoding(false));
        return targetPath;
    }

    public static Sha256VerificationResult VerifySha256Sums(string rootDir, string? checksumPath = null)
    {
        var fullRoot = Path.GetFullPath(rootDir);
        var sumFile = Path.GetFullPath(checksumPath ?? Path.Combine(fullRoot, ChecksumFileName));
        if (!File.Exists(sumFile))
            return new Sha256VerificationResult(false, 0, [ChecksumFileName], [], []);

        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in File.ReadAllLines(sumFile))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            var split = line.IndexOf("  ", StringComparison.Ordinal);
            if (split <= 0)
            {
                var ws = line.IndexOfAny([' ', '\t']);
                if (ws <= 0) throw new InvalidDataException($"Malformed SHA256SUMS line: '{line}'");
                var hash = line[..ws].Trim();
                var rel = line[(ws + 1)..].TrimStart('*', ' ', '\t').Replace('\\', '/');
                expected[rel] = hash.ToLowerInvariant();
            }
            else
            {
                var hash = line[..split].Trim();
                var rel = line[(split + 2)..].Replace('\\', '/');
                expected[rel] = hash.ToLowerInvariant();
            }
        }

        var missing = new List<string>();
        var mismatched = new List<string>();
        var verified = 0;

        foreach (var (rel, expectedHash) in expected.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var fullPath = SafeChildPath(fullRoot, rel);
            if (!File.Exists(fullPath))
            {
                missing.Add(rel);
                continue;
            }
            var actual = ComputeFileSha256(fullPath);
            if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                mismatched.Add(rel);
            else
                verified++;
        }

        var actualFiles = Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(fullRoot, file).Replace('\\', '/'))
            .Where(rel => !SignatureMetadataFiles.Contains(rel) && !string.Equals(Path.GetFullPath(Path.Combine(fullRoot, rel)), sumFile, StringComparison.OrdinalIgnoreCase))
            .OrderBy(rel => rel, StringComparer.Ordinal)
            .ToArray();

        var unlisted = actualFiles.Where(rel => !expected.ContainsKey(rel)).ToArray();
        var valid = expected.Count > 0 && missing.Count == 0 && mismatched.Count == 0 && unlisted.Length == 0;
        return new Sha256VerificationResult(valid, verified, missing, mismatched, unlisted);
    }

    public static ReleaseSignatureManifest SignDirectory(string rootDir, string pfxPath, string password, string algorithm = "RSA-SHA256")
    {
        var fullRoot = Path.GetFullPath(rootDir);
        WriteSha256Sums(fullRoot);

        using var cert = X509CertificateLoader.LoadPkcs12FromFile(
            Path.GetFullPath(pfxPath),
            password,
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);

        var digest = ComputeReleaseDigest(fullRoot);
        var signatureBytes = algorithm.ToUpperInvariant() switch
        {
            "RSA-SHA256" => SignRsa(cert, digest),
            "ECDSA-SHA256" => SignEcdsa(cert, digest),
            _ => throw new InvalidOperationException($"Unsupported signature algorithm '{algorithm}'.")
        };

        var certPath = Path.Combine(fullRoot, CertificateFileName);
        File.WriteAllBytes(certPath, cert.Export(X509ContentType.Cert));

        var sigPath = Path.Combine(fullRoot, RawSignatureFileName);
        File.WriteAllBytes(sigPath, signatureBytes);

        var manifest = new ReleaseSignatureManifest(
            SchemaVersion: 1,
            Algorithm: algorithm.ToUpperInvariant(),
            CertificateFile: CertificateFileName,
            ContentSha256: Convert.ToHexString(digest).ToLowerInvariant(),
            SignatureBase64: Convert.ToBase64String(signatureBytes),
            Thumbprint: NormalizeThumbprint(cert.Thumbprint),
            Subject: cert.Subject,
            SignedAt: DateTimeOffset.UtcNow);

        File.WriteAllText(
            Path.Combine(fullRoot, SignatureFileName),
            JsonSerializer.Serialize(manifest, OfflineJson.Options),
            new UTF8Encoding(false));

        return manifest;
    }

    public static SignatureVerificationResult VerifyDirectorySignature(
        string rootDir,
        string? trustedThumbprint = null,
        bool allowUnsigned = false,
        bool enforceCertificateValidityWindow = false)
    {
        var fullRoot = Path.GetFullPath(rootDir);
        var checksums = VerifySha256Sums(fullRoot);
        var sigJsonPath = Path.Combine(fullRoot, SignatureFileName);

        if (!File.Exists(sigJsonPath))
        {
            return new SignatureVerificationResult(
                Signed: false,
                Valid: allowUnsigned && checksums.Valid,
                Trusted: allowUnsigned,
                Algorithm: null,
                Thumbprint: null,
                Subject: null,
                NotBefore: null,
                NotAfter: null,
                Error: allowUnsigned ? (checksums.Valid ? null : "SHA256SUMS verification failed.") : "Bundle is unsigned (signature.json missing).",
                Checksums: checksums);
        }

        if (!checksums.Valid)
        {
            return new SignatureVerificationResult(
                Signed: true,
                Valid: false,
                Trusted: false,
                Algorithm: null,
                Thumbprint: null,
                Subject: null,
                NotBefore: null,
                NotAfter: null,
                Error: $"SHA256SUMS verification failed (missing={checksums.MissingFiles.Count}, mismatched={checksums.MismatchedFiles.Count}, unlisted={checksums.UnlistedFiles.Count}).",
                Checksums: checksums);
        }

        var sigManifest = JsonSerializer.Deserialize<ReleaseSignatureManifest>(File.ReadAllText(sigJsonPath), OfflineJson.Options)
            ?? throw new InvalidDataException("Could not parse signature.json.");

        var certPath = SafeChildPath(fullRoot, sigManifest.CertificateFile);
        if (!File.Exists(certPath))
            return FailedSig("Publisher certificate file is missing.", checksums, sigManifest);

        using var cert = X509CertificateLoader.LoadCertificateFromFile(certPath);
        var thumbprint = NormalizeThumbprint(cert.Thumbprint);
        if (!string.Equals(thumbprint, NormalizeThumbprint(sigManifest.Thumbprint), StringComparison.OrdinalIgnoreCase))
            return FailedSig("Certificate thumbprint does not match signature.json.", checksums, sigManifest, cert);

        if (enforceCertificateValidityWindow)
        {
            var now = DateTimeOffset.UtcNow;
            if (now < cert.NotBefore || now > cert.NotAfter)
                return FailedSig($"Signing certificate is outside validity window ({cert.NotBefore:u}..{cert.NotAfter:u}).", checksums, sigManifest, cert);
        }

        var digest = ComputeReleaseDigest(fullRoot);
        var actualDigestHex = Convert.ToHexString(digest).ToLowerInvariant();
        if (!string.Equals(actualDigestHex, sigManifest.ContentSha256, StringComparison.OrdinalIgnoreCase))
            return FailedSig("Release digest does not match signature.json contentSha256.", checksums, sigManifest, cert);

        var sigBytes = Convert.FromBase64String(sigManifest.SignatureBase64);
        var rawSigPath = Path.Combine(fullRoot, RawSignatureFileName);
        if (File.Exists(rawSigPath))
        {
            var rawBytes = File.ReadAllBytes(rawSigPath);
            if (!sigBytes.AsSpan().SequenceEqual(rawBytes))
                return FailedSig("signature.sig does not match signature.json signatureBase64.", checksums, sigManifest, cert);
        }

        var signatureValid = sigManifest.Algorithm.ToUpperInvariant() switch
        {
            "RSA-SHA256" => VerifyRsa(cert, digest, sigBytes),
            "ECDSA-SHA256" => VerifyEcdsa(cert, digest, sigBytes),
            _ => false
        };
        if (!signatureValid)
            return FailedSig($"Cryptographic signature verification failed ({sigManifest.Algorithm}).", checksums, sigManifest, cert);

        var trusted = string.IsNullOrWhiteSpace(trustedThumbprint) ||
                      string.Equals(thumbprint, NormalizeThumbprint(trustedThumbprint), StringComparison.OrdinalIgnoreCase);
        if (!trusted)
            return new SignatureVerificationResult(
                Signed: true,
                Valid: false,
                Trusted: false,
                Algorithm: sigManifest.Algorithm,
                Thumbprint: thumbprint,
                Subject: cert.Subject,
                NotBefore: cert.NotBefore,
                NotAfter: cert.NotAfter,
                Error: $"Publisher thumbprint '{thumbprint}' does not match expected trusted thumbprint '{NormalizeThumbprint(trustedThumbprint)}'.",
                Checksums: checksums);

        return new SignatureVerificationResult(
            Signed: true,
            Valid: true,
            Trusted: true,
            Algorithm: sigManifest.Algorithm,
            Thumbprint: thumbprint,
            Subject: cert.Subject,
            NotBefore: cert.NotBefore,
            NotAfter: cert.NotAfter,
            Error: null,
            Checksums: checksums);
    }

    public static string CreateSelfSignedSigningPfx(string pfxPath, string password, string subject = "CN=VisionStudio Offline Release", string algorithm = "RSA")
    {
        var fullPfx = Path.GetFullPath(pfxPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPfx)!);

        using X509Certificate2 cert = algorithm.Equals("ECDSA", StringComparison.OrdinalIgnoreCase)
            ? CreateSelfSignedEcdsa(subject)
            : CreateSelfSignedRsa(subject);

        File.WriteAllBytes(fullPfx, cert.Export(X509ContentType.Pkcs12, password));
        return NormalizeThumbprint(cert.Thumbprint);
    }

    private static X509Certificate2 CreateSelfSignedRsa(string subject)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(3));
    }

    private static X509Certificate2 CreateSelfSignedEcdsa(string subject)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(3));
    }

    private static byte[] ComputeReleaseDigest(string fullRoot)
    {
        var targets = new List<string>();
        foreach (var name in new[] { ChecksumFileName, "manifest.json", "sbom.cdx.json" })
        {
            var path = Path.Combine(fullRoot, name);
            if (File.Exists(path)) targets.Add(name);
        }
        if (targets.Count == 0)
            throw new InvalidOperationException("No release artifacts (SHA256SUMS / manifest.json) found to sign.");

        using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> lenBuf = stackalloc byte[4];
        Span<byte> sizeBuf = stackalloc byte[8];
        foreach (var rel in targets.OrderBy(x => x, StringComparer.Ordinal))
        {
            var bytes = File.ReadAllBytes(Path.Combine(fullRoot, rel));
            var pathBytes = Encoding.UTF8.GetBytes(rel);
            var digest = SHA256.HashData(bytes);
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, pathBytes.Length);
            BinaryPrimitives.WriteInt64LittleEndian(sizeBuf, bytes.LongLength);
            incremental.AppendData(lenBuf);
            incremental.AppendData(pathBytes);
            incremental.AppendData(sizeBuf);
            incremental.AppendData(digest);
        }
        return incremental.GetHashAndReset();
    }

    private static byte[] SignRsa(X509Certificate2 cert, byte[] digest)
    {
        using var rsa = cert.GetRSAPrivateKey() ?? throw new InvalidOperationException("Certificate has no RSA private key.");
        return rsa.SignHash(digest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static byte[] SignEcdsa(X509Certificate2 cert, byte[] digest)
    {
        using var ecdsa = cert.GetECDsaPrivateKey() ?? throw new InvalidOperationException("Certificate has no ECDSA private key.");
        return ecdsa.SignHash(digest);
    }

    private static bool VerifyRsa(X509Certificate2 cert, byte[] digest, byte[] signature)
    {
        using var rsa = cert.GetRSAPublicKey();
        return rsa is not null && rsa.VerifyHash(digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static bool VerifyEcdsa(X509Certificate2 cert, byte[] digest, byte[] signature)
    {
        using var ecdsa = cert.GetECDsaPublicKey();
        return ecdsa is not null && ecdsa.VerifyHash(digest, signature);
    }

    private static SignatureVerificationResult FailedSig(
        string error,
        Sha256VerificationResult checksums,
        ReleaseSignatureManifest manifest,
        X509Certificate2? cert = null) =>
        new(
            Signed: true,
            Valid: false,
            Trusted: false,
            Algorithm: manifest.Algorithm,
            Thumbprint: cert is null ? manifest.Thumbprint : NormalizeThumbprint(cert.Thumbprint),
            Subject: cert?.Subject ?? manifest.Subject,
            NotBefore: cert?.NotBefore,
            NotAfter: cert?.NotAfter,
            Error: error,
            Checksums: checksums);

    public static string NormalizeThumbprint(string? thumbprint) =>
        string.IsNullOrWhiteSpace(thumbprint)
            ? string.Empty
            : new string(thumbprint.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    public static string SafeChildPath(string rootDir, string relativePath)
    {
        var fullRoot = Path.GetFullPath(rootDir);
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Path '{relativePath}' escapes root '{fullRoot}'.");
        return candidate;
    }
}
