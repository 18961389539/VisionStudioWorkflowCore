using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Media;

public sealed partial class MediaLibraryService
{
    private string ResolveRelativePath(string relativePath, bool allowMissingLeaf)
    {
        var relative = NormalizeRelative(relativePath);
        var full = Path.GetFullPath(Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootPrefix = _root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootPrefix, _pathComparison) && !string.Equals(full, _root, _pathComparison))
            throw new ApiValidationException("Media path escapes the configured Media Root.");
        var check = allowMissingLeaf && !File.Exists(full) && !Directory.Exists(full) ? Path.GetDirectoryName(full) : full;
        if (!string.IsNullOrWhiteSpace(check) && (Directory.Exists(check) || File.Exists(check))) EnsureNoReparseTraversal(check!);
        return full;
    }

    private static string NormalizeSource(string source)
    {
        var text = source.Trim().Replace('\\', '/');
        if (text.StartsWith("media://", StringComparison.OrdinalIgnoreCase)) text = text[8..];
        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(text) || text.Contains(':'))
            throw new ApiValidationException("File Camera source must be a media:// reference inside the configured Media Root; absolute server paths are forbidden.");
        return NormalizeRelative(text);
    }

    private static string NormalizeRelative(string value)
    {
        var text = value.Trim().Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(text)) throw new ApiValidationException("Media relative path is required.");
        if (Path.IsPathRooted(text) || text.Contains(':')) throw new ApiValidationException("Absolute media paths are forbidden.");
        var segments = text.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(x => x is "." or ".." || x.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ApiValidationException("Media path contains an invalid or traversal segment.");
        return string.Join('/', segments);
    }

    private static string NormalizeSegment(string value, string kind)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ApiValidationException($"Media {kind} is required.");
        var text = value.Trim();
        if (text is "." or ".." || text.Contains('/') || text.Contains('\\') || text.Contains(':') || text.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ApiValidationException($"Media {kind} must be one safe path segment.");
        return text;
    }

    private static string NormalizeLabel(string? label)
    {
        var value = string.IsNullOrWhiteSpace(label) ? "Unlabeled" : label.Trim();
        var match = Labels.FirstOrDefault(x => x.Equals(value, StringComparison.OrdinalIgnoreCase));
        return match ?? throw new ApiValidationException($"Unknown media label '{value}'. Allowed: {string.Join(", ", Labels)}.");
    }

    private string UniqueDestination(string folder, string fileName)
    {
        var candidate = Path.Combine(folder, fileName);
        if (!File.Exists(candidate)) return candidate;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 2; i < 10000; i++)
        {
            candidate = Path.Combine(folder, $"{stem}-{i}{extension}");
            if (!File.Exists(candidate)) return candidate;
        }
        throw new IOException("Unable to allocate a unique media filename.");
    }

    private void RemoveEmptyParents(string? directory)
    {
        while (!string.IsNullOrWhiteSpace(directory) && !string.Equals(directory, _root, _pathComparison))
        {
            if (!Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any()) break;
            Directory.Delete(directory);
            directory = Path.GetDirectoryName(directory);
        }
    }

    private void EnsureNoReparseTraversal(string path) => EnsureNoReparseTraversalUnder(_root, path);

    private static void EnsureNoReparseTraversalUnder(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root);
        var full = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(fullRoot, full);
        var current = fullRoot;
        EnsureNoReparsePoint(current);
        if (relative == ".") return;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if (File.Exists(current) || Directory.Exists(current)) EnsureNoReparsePoint(current);
        }
    }

    private static void EnsureNoReparsePoint(string path)
    {
        if (IsReparsePoint(path)) throw new ApiValidationException("Symbolic links/reparse points are not allowed inside Media Root.");
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
