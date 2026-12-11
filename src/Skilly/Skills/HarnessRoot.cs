using System.IO;

namespace Skilly.Skills;

public enum Harness
{
    OpenCode,
    Codex,
    ClaudeCode,
    GitHubCopilot,
    Antigravity,
}

public enum RootKind
{
    CanonicalAgents,
    ClaudeSkills,
    CopilotSkills,
    OpenCodeConfigSkills,
    CodexLegacySkills,
    AntigravityConfigSkills,
    GeminiSkills,
    AntigravityLegacySkills,
    AntigravityCliSkills,
}

public sealed record HarnessRoot(RootKind Kind, string FullPath)
{
    public bool IsCanonical => Kind == RootKind.CanonicalAgents;

    public static HarnessRoot Create(RootKind kind, string home)
        => new(kind, Path.Combine(home, RelativePath(kind)));

    public static string RelativePath(RootKind kind) => kind switch
    {
        RootKind.CanonicalAgents => Path.Combine(".agents", "skills"),
        RootKind.ClaudeSkills => Path.Combine(".claude", "skills"),
        RootKind.CopilotSkills => Path.Combine(".copilot", "skills"),
        RootKind.OpenCodeConfigSkills => Path.Combine(".config", "opencode", "skills"),
        RootKind.CodexLegacySkills => Path.Combine(".codex", "skills"),
        RootKind.AntigravityConfigSkills => Path.Combine(".gemini", "config", "skills"),
        RootKind.GeminiSkills => Path.Combine(".gemini", "skills"),
        RootKind.AntigravityLegacySkills => Path.Combine(".gemini", "antigravity", "skills"),
        RootKind.AntigravityCliSkills => Path.Combine(".gemini", "antigravity-cli", "skills"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public IReadOnlyList<Harness> DirectHarnesses() => Kind switch
    {
        RootKind.CanonicalAgents => [Harness.OpenCode, Harness.Codex, Harness.GitHubCopilot, Harness.Antigravity],
        RootKind.ClaudeSkills => [Harness.OpenCode, Harness.ClaudeCode],
        RootKind.CopilotSkills => [Harness.GitHubCopilot],
        RootKind.OpenCodeConfigSkills => [Harness.OpenCode],
        RootKind.CodexLegacySkills => [Harness.Codex],
        RootKind.AntigravityConfigSkills or RootKind.GeminiSkills or RootKind.AntigravityCliSkills => [Harness.Antigravity],
        // Observed with agy 1.5.16 and 1.5.28: the legacy root is no longer read by any Harness.
        RootKind.AntigravityLegacySkills => [],
        _ => [],
    };
}
