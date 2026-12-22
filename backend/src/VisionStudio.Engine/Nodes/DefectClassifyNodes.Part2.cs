using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

public sealed partial class DefectClassifyNode
{

    private static List<Rule> ParseRules(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("defect.classify rulesJson is required.");

        List<JsonElement>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<List<JsonElement>>(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"defect.classify rulesJson is invalid: {ex.Message}", ex);
        }
        if (parsed is null || parsed.Count == 0)
            throw new InvalidOperationException("defect.classify rulesJson must contain at least one rule.");
        if (parsed.Count > 64)
            throw new InvalidOperationException("defect.classify accepts at most 64 rules.");

        var rules = new List<Rule>(parsed.Count);
        var ids = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in parsed)
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("defect.classify every rule must be a JSON object.");

            var name = element.TryGetProperty("name", out var nameValue) ? nameValue.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("defect.classify every rule needs a non-empty name.");
            if (name.Length > 64)
                throw new InvalidOperationException($"defect.classify rule name '{name}' is longer than 64 characters.");
            if (!names.Add(name))
                throw new InvalidOperationException($"defect.classify rule name '{name}' is duplicated.");

            var classId = element.TryGetProperty("classId", out var idValue) ? idValue.GetInt32() : rules.Count + 1;
            if (classId is < 1 or > 10000)
                throw new InvalidOperationException($"defect.classify rule '{name}' classId must be within 1..10000.");
            if (!ids.Add(classId))
                throw new InvalidOperationException($"defect.classify classId {classId} is used by more than one rule.");

            var className = element.TryGetProperty("className", out var classNameValue) ? classNameValue.GetString()?.Trim() : name;
            if (string.IsNullOrWhiteSpace(className)) className = name;
            var classLevel = element.TryGetProperty("classLevel", out var levelRaw) ? levelRaw.GetString()?.Trim().ToLowerInvariant() : "minor";
            if (classLevel is not ("minor" or "major" or "critical"))
                throw new InvalidOperationException($"defect.classify rule '{name}' classLevel must be minor, major or critical.");

            double Read(string property)
            {
                if (!element.TryGetProperty(property, out var value)) return 0;
                if (value.ValueKind != JsonValueKind.Number)
                    throw new InvalidOperationException($"defect.classify rule '{name}' field '{property}' must be a number.");
                var number = value.GetDouble();
                if (!double.IsFinite(number) || number < 0)
                    throw new InvalidOperationException($"defect.classify rule '{name}' field '{property}' must be finite and >= 0.");
                return number;
            }

            var minArea = Read("minArea");
            var maxArea = Read("maxArea");
            if (maxArea > 0 && minArea > maxArea)
                throw new InvalidOperationException($"defect.classify rule '{name}' has minArea > maxArea.");
            var minAspect = Read("minAspect");
            var maxAspect = Read("maxAspect");
            if (maxAspect is > 0 and < 1)
                throw new InvalidOperationException($"defect.classify rule '{name}' maxAspect must be >= 1 when enabled (aspect = long side / short side).");
            if (maxAspect > 0 && minAspect > maxAspect)
                throw new InvalidOperationException($"defect.classify rule '{name}' has minAspect > maxAspect.");
            var minCircularity = Read("minCircularity");
            var maxCircularity = Read("maxCircularity");
            if (minCircularity > 1 || maxCircularity > 1)
                throw new InvalidOperationException($"defect.classify rule '{name}' circularity bounds must be within 0..1.");
            if (maxCircularity > 0 && minCircularity > maxCircularity)
                throw new InvalidOperationException($"defect.classify rule '{name}' has minCircularity > maxCircularity.");

            var weight = element.TryGetProperty("weight", out var weightValue) && weightValue.ValueKind == JsonValueKind.Number
                ? weightValue.GetDouble() : 1.0;
            if (!double.IsFinite(weight) || weight is <= 0 or > 10)
                throw new InvalidOperationException($"defect.classify rule '{name}' weight must be within (0,10].");

            rules.Add(new Rule(name, classId, className, classLevel, minArea, maxArea,
                minAspect, maxAspect, minCircularity, maxCircularity, weight));
        }
        return rules;
    }
}
