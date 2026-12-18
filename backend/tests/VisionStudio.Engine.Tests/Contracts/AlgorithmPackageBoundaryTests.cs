using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using VisionStudio.Algorithms.OpenCv;
using VisionStudio.Algorithms.ThreeD;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

[Collection("Native algorithm migration")]
public sealed class AlgorithmPackageBoundaryTests : IDisposable
{
    private readonly string _lab = Path.Combine(Path.GetTempPath(), "vs-algo-boundary-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        AlgorithmPackageRegistry.Default.Configure(new AlgorithmPackageOptions());
        try { Directory.Delete(_lab, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void SplitAlgorithmPackages_AreDiscoveredWithExpectedTiersAndCommercialFlags()
    {
        var statuses = AlgorithmPackageRegistry.Default.ListStatuses()
            .ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

        Assert.True(statuses.ContainsKey(AlgorithmPackageIds.OpenCv));
        Assert.True(statuses.ContainsKey(AlgorithmPackageIds.Onnx));
        Assert.True(statuses.ContainsKey(AlgorithmPackageIds.Ocr));
        Assert.True(statuses.ContainsKey(AlgorithmPackageIds.ThreeD));

        Assert.False(statuses[AlgorithmPackageIds.OpenCv].RequiresCommercialLicense);
        Assert.False(statuses[AlgorithmPackageIds.Onnx].RequiresCommercialLicense);
        Assert.False(statuses[AlgorithmPackageIds.Ocr].RequiresCommercialLicense);
        Assert.True(statuses[AlgorithmPackageIds.ThreeD].RequiresCommercialLicense);
        Assert.Equal(AlgorithmLicenseTier.Commercial, statuses[AlgorithmPackageIds.ThreeD].Tier);

        if (Algorithms.VisionAlgorithmRuntime.SupportsJLVision)
        {
            Assert.True(statuses.ContainsKey(AlgorithmPackageIds.JlVision));
            Assert.True(statuses[AlgorithmPackageIds.JlVision].RequiresCommercialLicense);
            Assert.Equal(AlgorithmLicenseTier.Commercial, statuses[AlgorithmPackageIds.JlVision].Tier);
        }
    }

    [Fact]
    public void CommercialLicenseValidator_VerifiesRsaAndEcdsa_AndRejectsExpiredTamperedAndWrongMachine()
    {
        Directory.CreateDirectory(_lab);
        var rsaPfx = CreateTestPfx("rsa.pfx", "pwd", ecdsa: false);
        var ecdsaPfx = CreateTestPfx("ecdsa.pfx", "pwd", ecdsa: true);

        var validRsa = AlgorithmLicenseValidator.CreateSignedLicense(
            "LIC-001", "Factory-A", AlgorithmLicenseTier.Commercial,
            DateTimeOffset.UtcNow.AddDays(30), [AlgorithmPackageIds.JlVision, AlgorithmPackageIds.ThreeD],
            rsaPfx, "pwd", Environment.MachineName, "RSA-SHA256");
        var rsaResult = AlgorithmLicenseValidator.Verify(validRsa);
        Assert.True(rsaResult.Valid, rsaResult.Error);
        Assert.Equal("LIC-001", rsaResult.LicenseId);

        var validEcdsa = AlgorithmLicenseValidator.CreateSignedLicense(
            "LIC-002", "Factory-B", AlgorithmLicenseTier.Enterprise,
            DateTimeOffset.UtcNow.AddDays(30), [AlgorithmPackageIds.ThreeD],
            ecdsaPfx, "pwd", null, "ECDSA-SHA256");
        Assert.True(AlgorithmLicenseValidator.Verify(validEcdsa).Valid);

        // Wrong issuer thumbprint
        var untrusted = AlgorithmLicenseValidator.Verify(validRsa, trustedThumbprint: new string('A', 40));
        Assert.False(untrusted.Valid);

        // Expired
        var expired = AlgorithmLicenseValidator.CreateSignedLicense(
            "LIC-EXP", "Factory-A", AlgorithmLicenseTier.Commercial,
            DateTimeOffset.UtcNow.AddMinutes(-1), [AlgorithmPackageIds.ThreeD],
            rsaPfx, "pwd");
        var expResult = AlgorithmLicenseValidator.Verify(expired);
        Assert.False(expResult.Valid);
        Assert.Contains("expired", expResult.Error!, StringComparison.OrdinalIgnoreCase);

        // Wrong machine ID
        var wrongMachine = AlgorithmLicenseValidator.CreateSignedLicense(
            "LIC-MACH", "Factory-A", AlgorithmLicenseTier.Commercial,
            DateTimeOffset.UtcNow.AddDays(10), [AlgorithmPackageIds.ThreeD],
            rsaPfx, "pwd", machineId: "OTHER-HOST-999");
        var machResult = AlgorithmLicenseValidator.Verify(wrongMachine, currentMachineId: "THIS-HOST-001");
        Assert.False(machResult.Valid);
        Assert.Contains("OTHER-HOST-999", machResult.Error!);

        // Tampered entitlement list
        var tampered = validRsa with { EntitledPackages = [AlgorithmPackageIds.JlVision, AlgorithmPackageIds.ThreeD, "*"] };
        Assert.False(AlgorithmLicenseValidator.Verify(tampered).Valid);
    }

    [Fact]
    public async Task CommercialEnforcement_BlocksUnlicensedThreeDNode_WhileOpenCvRemainsUsable()
    {
        Directory.CreateDirectory(_lab);
        AlgorithmPackageRegistry.Default.Configure(new AlgorithmPackageOptions
        {
            EnforceCommercialLicense = true,
            LicenseFilePath = Path.Combine(_lab, "missing-license.json")
        });

        Assert.True(AlgorithmPackageRegistry.Default.IsPackageUsable(AlgorithmPackageIds.OpenCv));
        Assert.True(AlgorithmPackageRegistry.Default.IsPackageUsable(AlgorithmPackageIds.Onnx));
        Assert.False(AlgorithmPackageRegistry.Default.IsPackageUsable(AlgorithmPackageIds.ThreeD));

        using var registry = new VisionNodeRegistry();
        var handEye = new HandEye3DCalibrationNode();
        registry.Register(new(handEye.Type, "HandEye3D", "Calibration", [], [], []), handEye, "test");
        var dispatcher = new VisionNodeDispatcher(registry);

        var err = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await dispatcher.ExecuteAsync(
                new NodeDefinition("he", handEye.Type, "HandEye3D", null, new()),
                new Dictionary<string, VisionValue>(), null, default));
        Assert.Contains("[algorithm-license-required]", err.Message);

        // Install valid signed license granting ThreeD
        var pfx = CreateTestPfx("lic.pfx", "pwd", ecdsa: false);
        var manifest = AlgorithmLicenseValidator.CreateSignedLicense(
            "LIC-3D", "Line-1", AlgorithmLicenseTier.Commercial,
            DateTimeOffset.UtcNow.AddDays(7), [AlgorithmPackageIds.ThreeD],
            pfx, "pwd");
        var licPath = Path.Combine(_lab, "algorithm-license.json");
        File.WriteAllText(licPath, JsonSerializer.Serialize(manifest));

        AlgorithmPackageRegistry.Default.Configure(new AlgorithmPackageOptions
        {
            EnforceCommercialLicense = true,
            LicenseFilePath = licPath
        });
        Assert.True(AlgorithmPackageRegistry.Default.IsPackageUsable(AlgorithmPackageIds.ThreeD));
        Assert.False(AlgorithmPackageRegistry.Default.IsPackageUsable(AlgorithmPackageIds.JlVision));
    }

    [Fact]
    public void IsolatedRegistry_HandlesBrokenNativeLibraryAndDisabledPackagesGracefully()
    {
        var isolated = new AlgorithmPackageRegistry();
        isolated.RegisterPackage(new OpenCvAlgorithmPackage());
        isolated.RegisterPackage(new ThreeDAlgorithmPackage());
        isolated.RegisterPackage(new BrokenNativePackage());

        var statuses = isolated.ListStatuses().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(AlgorithmPackageState.Loaded, statuses[AlgorithmPackageIds.OpenCv].State);
        Assert.Equal(AlgorithmPackageState.Loaded, statuses[AlgorithmPackageIds.ThreeD].State);
        Assert.Equal(AlgorithmPackageState.NativeLoadFailed, statuses["broken-native"].State);
        Assert.Contains("missing-native.dll", statuses["broken-native"].LoadError!);

        isolated.Configure(new AlgorithmPackageOptions
        {
            DisabledPackages = new HashSet<string>(["threed"], StringComparer.OrdinalIgnoreCase)
        });
        statuses = isolated.ListStatuses().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(AlgorithmPackageState.DisabledByConfig, statuses[AlgorithmPackageIds.ThreeD].State);
        Assert.Equal(AlgorithmPackageState.Loaded, statuses[AlgorithmPackageIds.OpenCv].State);
    }

    private string CreateTestPfx(string fileName, string password, bool ecdsa)
    {
        var path = Path.Combine(_lab, fileName);
        if (ecdsa)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=VisionStudio Algorithm Licensing", key, HashAlgorithmName.SHA256);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2));
            File.WriteAllBytes(path, cert.Export(X509ContentType.Pkcs12, password));
        }
        else
        {
            using var key = RSA.Create(2048);
            var req = new CertificateRequest("CN=VisionStudio Algorithm Licensing", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2));
            File.WriteAllBytes(path, cert.Export(X509ContentType.Pkcs12, password));
        }
        return path;
    }

    private sealed class BrokenNativePackage : IVisionAlgorithmPackage
    {
        public AlgorithmPackageDescriptor Descriptor { get; } = new(
            "broken-native", "Broken Native Probe", "1.0.0", AlgorithmLicenseTier.Standard,
            false, ["*"], "Simulates a missing native library.");
        public void RegisterBackends(AlgorithmPackageRegistry registry) { }
        public string ProbeNativeRuntime() => throw new DllNotFoundException("Unable to load DLL 'missing-native.dll'.");
    }
}
