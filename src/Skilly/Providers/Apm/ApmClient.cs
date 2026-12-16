using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Skilly.Infrastructure;

namespace Skilly.Providers.Apm;

public sealed class ApmClient(ProcessRunner runner, string executable = "apm.exe")
{
    public const string Provider = "Microsoft microsoft/apm apm-cli";
    public const string ProviderId = "apm";
    public static readonly Version MinimumVersion = new(0, 28, 0);
    internal static readonly Version OutdatedJsonMinimumVersion = new(0, 42, 0);
    private readonly string _executable = ResolveExecutable(executable);
    internal ApmClient WithCancellation(CancellationToken token) => new(runner.WithCancellation(token), _executable);

    public ProviderReadiness GetReadiness()
    {
        try
        {
            var result = Run(["--version"]);
            RequireExit(result, "APM compatibility probe");
            var version = ParseBrandedVersion(result.CombinedOutput);
            if (version < MinimumVersion)
            {
                return Unavailable($"apm-cli {version} is unsupported; {MinimumVersion} or newer is required.");
            }
            return new ProviderReadiness(true, Provider, $"{Provider} {version} is ready. Skilly will not install or update APM.", version.ToString());
        }
        catch (Exception exception)
        {
            return Unavailable(exception.Message);
        }
    }

    public string RequireSupportedVersion()
    {
        var result = Run(["--version"]);
        RequireExit(result, "APM compatibility probe");
        var version = ParseBrandedVersion(result.CombinedOutput);
        if (version < MinimumVersion) throw new ProviderFailure($"apm-cli {version} is unsupported; {MinimumVersion} or newer is required.");
        return version.ToString();
    }

    public ProcessResult Install(string source, IReadOnlyList<string> skills, IReadOnlyDictionary<string, string?>? environment = null)
    {
        ValidateCredentialFreeReference(source);
        var arguments = new List<string> { "install", "--global", source, "--target", "copilot" };
        foreach (var skill in skills) { arguments.Add("--skill"); arguments.Add(skill); }
        return Run(arguments, TimeSpan.FromMinutes(10), environment);
    }

    // APM wraps its table at 80 columns when redirected, which splits long package names across rows.
    public ProcessResult Outdated(bool json = false)
        => json
            ? Run(["outdated", "--global", "--format", "json"], TimeSpan.FromMinutes(5))
            : Run(["outdated", "--global"], TimeSpan.FromMinutes(5), new Dictionary<string, string?> { ["COLUMNS"] = "400" });

    public ProcessResult Update(string package)
        => Run(["update", "--global", package, "--yes", "--target", "copilot"], TimeSpan.FromMinutes(10));

    public ProcessResult Uninstall(string package)
        => Run(["uninstall", "--global", package], TimeSpan.FromMinutes(10));

    public IReadOnlyList<ApmOutdatedRow> ParseOutdated(ProcessResult result)
    {
        RequireExit(result, "Read-only APM outdated Check");
        var output = StripAnsi(result.CombinedOutput);
        var rows = new List<ApmOutdatedRow>();
        foreach (var line in output.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Contains("All dependencies are up-to-date", StringComparison.Ordinal)
                || trimmed.Contains("No remote dependencies to check", StringComparison.Ordinal)) continue;
            // APM draws table borders with '│' before 0.37 and with '|' since.
            if (trimmed.StartsWith('│') || trimmed.StartsWith('|'))
            {
                var columns = trimmed.Split(['│', '|'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (columns.Length >= 4 && columns[3] is "up-to-date" or "outdated" or "unknown")
                {
                    rows.Add(new ApmOutdatedRow(columns[0], columns[1], columns[2], columns[3]));
                    continue;
                }
            }
            var match = Regex.Match(trimmed, @"^(?<package>\S+)\s+(?<current>\S+)\s+(?<latest>\S+(?:\s+\([^)]*\))?)\s+(?<status>up-to-date|outdated|unknown)(?:\s+.*)?$", RegexOptions.CultureInvariant);
            if (match.Success)
            {
                rows.Add(new ApmOutdatedRow(match.Groups["package"].Value, match.Groups["current"].Value, match.Groups["latest"].Value, match.Groups["status"].Value));
            }
        }
        if (rows.Count == 0 && !output.Contains("All dependencies are up-to-date", StringComparison.Ordinal)
            && !output.Contains("No remote dependencies to check", StringComparison.Ordinal))
        {
            throw new ProviderFailure($"APM outdated returned successful but unrecognized output; Check failed closed. {SensitiveDataRedactor.Redact(output).Trim()}");
        }
        return rows;
    }

    internal static ApmOutdatedRow ParseOutdatedJson(ProcessResult result, string identity)
    {
        RequireExit(result, "Read-only APM outdated Check");
        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement;
            var schema = Property(root, "schema_version");
            if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1)
                throw new ProviderFailure("APM outdated returned an unsupported JSON schema; Check failed closed.");
            if (ReadString(root, "command") != "outdated" || Property(root, "ok").ValueKind != JsonValueKind.True)
                throw InvalidOutdatedJson();

            var data = Property(root, "data");
            var packages = Property(data, "packages");
            if (ReadString(data, "scope") != "user" || packages.ValueKind != JsonValueKind.Array)
                throw InvalidOutdatedJson();

            ApmOutdatedRow? match = null;
            foreach (var package in packages.EnumerateArray())
            {
                // Skilly's Provenance uses a host-qualified identity for non-GitHub sources.
                // Match the lock key, not the display label or an owner/repo suffix.
                var key = ReadString(package, "lock_key");
                if (string.IsNullOrWhiteSpace(key))
                    throw InvalidOutdatedJson();
                if (key.Contains("[local-path]", StringComparison.Ordinal)
                    || !string.Equals(key, identity, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (match is not null)
                    throw new ProviderFailure($"APM outdated JSON was ambiguous for '{identity}'.");

                var status = ReadString(package, "status");
                if (status is not ("up-to-date" or "outdated" or "unknown" or "not-comparable" or "skipped"))
                    throw InvalidOutdatedJson();
                match = new ApmOutdatedRow(key, ReadString(package, "current") ?? "-", ReadString(package, "latest") ?? "-", status);
            }
            return match ?? throw new ProviderFailure($"APM outdated JSON did not contain a matching lock key for '{identity}'.");
        }
        catch (JsonException)
        {
            throw InvalidOutdatedJson();
        }
    }

    private static JsonElement Property(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            throw InvalidOutdatedJson();
        return value;
    }

    private static string? ReadString(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null => null,
            _ => throw InvalidOutdatedJson(),
        };
    }

    private static ProviderFailure InvalidOutdatedJson()
        => new("APM outdated returned invalid JSON comparison data; Check failed closed.");

    public static void RequireExit(ProcessResult result, string operation)
    {
        if (!result.Succeeded) throw new ProviderFailure($"{operation} failed with exit code {result.ExitCode}. {SensitiveDataRedactor.Redact(result.CombinedOutput).Trim()}");
    }

    private ProcessResult Run(IReadOnlyList<string> arguments, TimeSpan? timeout = null, IReadOnlyDictionary<string, string?>? environment = null)
    {
        // Match ProcessRunner's UTF-8 decoder even when Python inherits a Windows codepage.
        var processEnvironment = environment?.ToDictionary(item => item.Key, item => item.Value) ?? new Dictionary<string, string?>();
        processEnvironment["PYTHONIOENCODING"] = "utf-8";
        processEnvironment["PYTHONUTF8"] = "1";
        try { return runner.Run(_executable, arguments, timeout, processEnvironment); }
        catch (Exception exception) when (exception is not ProviderFailure and not OperationCanceledException)
        {
            throw new ProviderFailure($"The Microsoft apm executable is unavailable: {exception.Message}");
        }
    }

    private static Version ParseBrandedVersion(string output)
    {
        var clean = StripAnsi(output).Trim();
        var match = Regex.Match(clean, @"^Agent Package Manager \(APM\) CLI version (?<version>\d+\.\d+\.\d+)(?:\s+\([0-9a-fA-F]+\))?$", RegexOptions.CultureInvariant);
        return match.Success && Version.TryParse(match.Groups["version"].Value, out var version)
            ? version
            : throw new ProviderFailure($"The executable is not recognized as Microsoft microsoft/apm apm-cli; branded version output was '{SensitiveDataRedactor.Redact(clean)}'.");
    }

    private static void ValidateCredentialFreeReference(string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query)))
        {
            throw new ProviderFailure("APM source references must not embed credentials or query secrets; use APM's existing credential integrations.");
        }
    }

    private static ProviderReadiness Unavailable(string diagnostic)
        => new(false, Provider, $"{Provider} provider unavailable: {diagnostic}");

    private static string StripAnsi(string value)
        => Regex.Replace(value, "\\x1B(?:[@-Z\\\\-_]|\\[[0-?]*[ -/]*[@-~])", string.Empty, RegexOptions.CultureInvariant);

    private static string ResolveExecutable(string executable)
    {
        if (Path.IsPathRooted(executable) || executable.Contains(Path.DirectorySeparatorChar)) return executable;
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(directory, executable);
            if (File.Exists(candidate)) return candidate;
        }
        return executable;
    }
}
