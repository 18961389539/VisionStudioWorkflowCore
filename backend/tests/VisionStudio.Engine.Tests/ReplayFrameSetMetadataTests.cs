using System.Security.Cryptography;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class ReplayFrameSetMetadataTests
{
    [Fact]
    public void Parse_SupportsV2ManifestWithVersionParametersAndEnvironment()
    {
        var hash = Convert.ToHexString(SHA256.HashData("frame"u8)).ToLowerInvariant();
        var manifest = new ReplayFrameSetManifest(
            ReplayFrameSetManifest.CurrentVersion,
            "grp-1",
            "DeviceTimestampNs",
            12.5,
            true,
            ["cam-a"],
            [
                new ReplayFrameSetFrameEntry(
                    "cam-a",
                    1,
                    DateTimeOffset.UtcNow,
                    1000,
                    42,
                    "Mono8",
                    640,
                    480,
                    "frames/0000-cam-a.png",
                    hash)
            ],
            new ReplayFrameSetMetadata(
                VisionStudioVersion: "1.0.0",
                JobId: "job-1",
                JobVersion: 3,
                StationId: "station-01",
                ProductCode: "prod-a",
                WorkflowId: "wf-1",
                WorkflowHash: "abc123",
                DependencyManifestHash: "dep456",
                NodeParameters: new Dictionary<string, string> { ["exposureUs"] = "5000" },
                Environment: new ReplayFrameSetEnvironmentInfo("Windows 11", ".NET 10.0", "HOST-01", "1.0.0"),
                CapturedAt: DateTimeOffset.UtcNow));

        var json = manifest.ToJson();
        var parsed = ReplayFrameSetManifest.Parse(json);

        Assert.Equal(2, parsed.Version);
        Assert.NotNull(parsed.Metadata);
        Assert.Equal("1.0.0", parsed.Metadata!.VisionStudioVersion);
        Assert.Equal("station-01", parsed.Metadata.StationId);
        Assert.Equal("5000", parsed.Metadata.NodeParameters!["exposureUs"]);
        Assert.Equal("HOST-01", parsed.Metadata.Environment!.MachineName);
    }

    [Fact]
    public void Parse_RemainsBackwardCompatibleWithV1Manifest()
    {
        var hash = Convert.ToHexString(SHA256.HashData("frame"u8)).ToLowerInvariant();
        var v1 = new ReplayFrameSetManifest(
            1,
            "grp-v1",
            "HostTimestamp",
            0,
            true,
            ["cam-1"],
            [
                new ReplayFrameSetFrameEntry(
                    "cam-1",
                    1,
                    DateTimeOffset.UtcNow,
                    null,
                    null,
                    "Mono8",
                    320,
                    240,
                    "frames/0000-cam-1.png",
                    hash)
            ]);

        var parsed = ReplayFrameSetManifest.Parse(v1.ToJson());
        Assert.Equal(1, parsed.Version);
        Assert.Null(parsed.Metadata);
    }
}
