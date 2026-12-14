using System.IO;
using System.Text.Json;

namespace Skilly.Skills;

/// <summary>
/// Checks that Antigravity's global <c>~/.gemini/config/skills.json</c> lists the canonical
/// <c>~/.agents/skills</c> root. The standalone Antigravity CLI finds that root on its own, but
/// Antigravity sessions started through an ACP host such as T3 Code (agy 1.5.30, December 2026)
/// load user Skills only from the entries in this file, which the host copies into its own
/// configuration folder. Without the entry those sessions see only Antigravity's built-in Skills.
/// </summary>
public static class AntigravitySkillsManifest
{
    public static string ManifestPath(string home) => Path.Combine(home, ".gemini", "config", "skills.json");

    /// <summary>Returns the problem to report, or <c>null</c> when the manifest is fine or Antigravity is not in use.</summary>
    public static string? Problem(string home)
    {
        if (!Directory.Exists(Path.Combine(home, ".gemini"))
            && !Directory.Exists(Path.Combine(home, ".t3", "userdata", "providers", "antigravity")))
            return null;

        var manifest = ManifestPath(home);
        var canonical = HarnessRoot.Create(RootKind.CanonicalAgents, home).FullPath;
        var fix = $"Add {{ \"entries\": [ {{ \"path\": \"{canonical.Replace('\\', '/')}\" }} ] }} to it.";
        const string Why = "Antigravity sessions started through an ACP host such as T3 Code load Skills from ~/.agents/skills only through this file.";

        if (!File.Exists(manifest))
            return $"{manifest} is missing. {Why} {fix}";

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("entries", out var entries)
                && entries.ValueKind == JsonValueKind.Array
                && entries.EnumerateArray().Any(entry => PointsAt(entry, home, canonical)))
                return null;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return $"{manifest} could not be read: {exception.Message} {Why} {fix}";
        }

        return $"{manifest} has no entry for {canonical}. {Why} {fix}";
    }

    private static bool PointsAt(JsonElement entry, string home, string canonical)
    {
        if (entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("path", out var pathElement)
            || pathElement.ValueKind != JsonValueKind.String
            || pathElement.GetString() is not { Length: > 0 } path)
            return false;

        if (path == "~")
            path = home;
        else if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            path = Path.Combine(home, path[2..]);
        else if (!Path.IsPathRooted(path))
            path = Path.Combine(home, ".gemini", "config", path);

        try
        {
            return string.Equals(Normalize(path), Normalize(canonical), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string Normalize(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar)));
}
