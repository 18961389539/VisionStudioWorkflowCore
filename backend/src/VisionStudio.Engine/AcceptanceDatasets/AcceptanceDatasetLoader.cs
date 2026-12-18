using System.Text.Json;

namespace VisionStudio.Engine.AcceptanceDatasets;

public static class AcceptanceDatasetLoader
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public static IReadOnlyList<LoadedAcceptanceDataset> LoadAll(string datasetsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(datasetsRoot);
        var fullRoot = Path.GetFullPath(datasetsRoot);
        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException($"Acceptance datasets root '{fullRoot}' does not exist.");

        var loaded = new List<LoadedAcceptanceDataset>();
        foreach (var categoryDir in Directory.EnumerateDirectories(fullRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var versionDir in Directory.EnumerateDirectories(categoryDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(Path.Combine(versionDir, "metadata.json"))) continue;
                loaded.Add(Load(versionDir));
            }
        }
        return loaded;
    }

    public static LoadedAcceptanceDataset Load(string datasetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(datasetDirectory);
        var fullDir = Path.GetFullPath(datasetDirectory);
        if (!Directory.Exists(fullDir))
            throw new DirectoryNotFoundException($"Dataset directory '{fullDir}' does not exist.");

        var metaPath = Path.Combine(fullDir, "metadata.json");
        var expectedPath = Path.Combine(fullDir, "expected.json");
        var imagesDir = Path.Combine(fullDir, "images");
        var labelsDir = Path.Combine(fullDir, "labels");

        if (!File.Exists(metaPath)) throw new FileNotFoundException("Dataset metadata.json is missing.", metaPath);
        if (!File.Exists(expectedPath)) throw new FileNotFoundException("Dataset expected.json is missing.", expectedPath);
        if (!Directory.Exists(imagesDir)) throw new DirectoryNotFoundException($"Dataset images/ directory missing: {imagesDir}");
        if (!Directory.Exists(labelsDir)) throw new DirectoryNotFoundException($"Dataset labels/ directory missing: {labelsDir}");

        var metadata = JsonSerializer.Deserialize<AcceptanceDatasetMetadata>(File.ReadAllText(metaPath), Json)
            ?? throw new InvalidDataException($"Could not deserialize '{metaPath}'.");
        var expected = JsonSerializer.Deserialize<AcceptanceExpectedDocument>(File.ReadAllText(expectedPath), Json)
            ?? throw new InvalidDataException($"Could not deserialize '{expectedPath}'.");

        ValidateDatasetStructure(fullDir, metadata, expected);
        return new LoadedAcceptanceDataset(fullDir, metadata, expected);
    }

    private static void ValidateDatasetStructure(
        string fullDir,
        AcceptanceDatasetMetadata metadata,
        AcceptanceExpectedDocument expected)
    {
        if (string.IsNullOrWhiteSpace(metadata.DatasetId) || string.IsNullOrWhiteSpace(metadata.Category))
            throw new InvalidDataException("Dataset metadata must specify datasetId and category.");
        if (expected.Samples.Count == 0)
            throw new InvalidDataException($"Dataset '{metadata.DatasetId}' contains no samples.");
        if (expected.WindowsResult.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Dataset '{metadata.DatasetId}' must declare windowsResult baseline.");
        if (expected.LinuxResult.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Dataset '{metadata.DatasetId}' must declare linuxResult baseline.");
        if (expected.ExpectedErrorRange.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Dataset '{metadata.DatasetId}' must declare expectedErrorRange.");
        if (expected.RuntimeRangeMs.MaxSingleMs <= 0 || expected.MemoryLimitMb.MaxDeltaMb <= 0)
            throw new InvalidDataException($"Dataset '{metadata.DatasetId}' must declare positive runtimeRangeMs and memoryLimitMb.");

        var covered = expected.Samples.Select(s => s.Condition).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingConditions = AcceptanceDatasetConditions.Required
            .Where(c => !covered.Contains(c))
            .ToArray();
        if (missingConditions.Length > 0)
            throw new InvalidDataException(
                $"Dataset '{metadata.DatasetId}' is missing required sample conditions: {string.Join(", ", missingConditions)}.");

        foreach (var sample in expected.Samples)
        {
            var imgFull = Path.GetFullPath(Path.Combine(fullDir, sample.ImagePath));
            if (!File.Exists(imgFull))
                throw new FileNotFoundException($"Sample '{sample.SampleId}' image file missing: {imgFull}", imgFull);
            var labelFull = Path.GetFullPath(Path.Combine(fullDir, sample.LabelPath));
            if (!File.Exists(labelFull))
                throw new FileNotFoundException($"Sample '{sample.SampleId}' label file missing: {labelFull}", labelFull);
            if (!string.IsNullOrWhiteSpace(sample.ReferencePath))
            {
                var refFull = Path.GetFullPath(Path.Combine(fullDir, sample.ReferencePath));
                if (!File.Exists(refFull))
                    throw new FileNotFoundException($"Sample '{sample.SampleId}' reference file missing: {refFull}", refFull);
            }
        }
    }
}
