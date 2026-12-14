using System.Text.Json;
using System.Text;
using Skilly.Infrastructure;
using Skilly.Skills;

Console.OutputEncoding = new UTF8Encoding(false);
RecordInvocation(args);

if (args is ["--utf8-probe"])
{
    Console.Write("│    alpha\n");
    Console.Error.Write("✓");
    return 0;
}

if (args is ["--delay-probe", var markerPath])
{
    File.WriteAllText(markerPath, Environment.ProcessId.ToString());
    Thread.Sleep(TimeSpan.FromSeconds(30));
    return 0;
}

if (args is ["--version"])
{
    Console.WriteLine(Environment.GetEnvironmentVariable("FAKE_SKILLS_NODE_VERSION") ?? "v22.20.0");
    return 0;
}

if (args.Length < 3 || args[0] != "--yes" || args[1] != "skills@1.11.0")
{
    Console.Error.WriteLine("FakeSkills requires the exact pinned npx package arguments.");
    return 2;
}

var command = args[2];
if (command == Environment.GetEnvironmentVariable("FAKE_SKILLS_DELAY_COMMAND"))
{
    if (Environment.GetEnvironmentVariable("FAKE_SKILLS_STARTED_FILE") is { } marker) File.WriteAllText(marker, command);
    Thread.Sleep(TimeSpan.FromSeconds(30));
}
if (command == "--version")
{
    if (ShouldFail("readiness")) return 17;
    Console.WriteLine(Environment.GetEnvironmentVariable("FAKE_SKILLS_PROVIDER_VERSION") ?? "1.11.0");
    return 0;
}

if (ShouldFail(command))
{
    Console.Error.WriteLine($"injected {command} failure");
    return 17;
}

var home = Environment.GetEnvironmentVariable("USERPROFILE")
           ?? throw new InvalidOperationException("USERPROFILE is required.");
var sourceRoot = Environment.GetEnvironmentVariable("FAKE_SKILLS_SOURCE_ROOT")
                 ?? throw new InvalidOperationException("FAKE_SKILLS_SOURCE_ROOT is required.");
var canonicalRoot = Path.Combine(home, ".agents", "skills");
var claudeRoot = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } claude
    ? Path.Combine(claude, "skills")
    : Path.Combine(home, ".claude", "skills");
var stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
var lockPath = string.IsNullOrWhiteSpace(stateHome)
    ? Path.Combine(home, ".agents", ".skill-lock.json")
    : Path.Combine(stateHome, "skills", ".skill-lock.json");

if (command == "add" && args.Contains("--list", StringComparer.Ordinal))
{
    if (Environment.GetEnvironmentVariable("FAKE_SKILLS_INSPECTION_FAILURE") == "1") return 17;
    // Mirrors the real skills CLI shape: a source title line without indentation
    // and blank clack frame lines between every name and description.
    Console.WriteLine("◇ Available Skills");
    Console.WriteLine("Fixture Skills");
    foreach (var directory in Directory.EnumerateDirectories(Path.Combine(sourceRoot, "skills")).OrderBy(static path => path, StringComparer.Ordinal))
    {
        var name = Path.GetFileName(directory);
        Console.WriteLine("│");
        Console.WriteLine($"│    {name}");
        Console.WriteLine("│");
        Console.WriteLine($"│      {name} from deterministic provider fixture");
    }
    Console.WriteLine("│");
    Console.WriteLine("└ Use --skill <name> to install specific skills");
    return 0;
}

if (FalseSuccess(command))
{
    Console.WriteLine($"{command} completed");
    return 0;
}

if (command == "add")
{
    RequireExactAddArguments(args);
    var source = args[3];
    var selected = args.Skip(Array.IndexOf(args, "--skill") + 1).TakeWhile(arg => !arg.StartsWith('-')).ToList();
    var missing = selected.Where(name => !Directory.Exists(Path.Combine(sourceRoot, "skills", Sanitize(name)))).ToList();
    if (missing.Count > 0)
    {
        Console.WriteLine("\u001b[38;5;250mSKILLS\u001b[0m");
        Console.WriteLine("\u001b[?25l│ Cloning repository...\u001b[1G\u001b[J");
        Console.WriteLine($"■ No matching skills found for: {string.Join(", ", missing)}");
        Console.WriteLine("│ Available skills:");
        foreach (var directory in Directory.GetDirectories(Path.Combine(sourceRoot, "skills")))
            Console.WriteLine("│    " + Path.GetFileName(directory));
        return 1;
    }
    foreach (var name in selected) Install(name, source);
    Console.WriteLine($"Installed {string.Join(", ", selected)}");
    return 0;
}

if (command == "update")
{
    if (Environment.GetEnvironmentVariable("FAKE_SKILLS_SKIP_UPDATE") == "1") return 0;
    RequireArguments(args, "--global", "--yes");
    var selected = args[3];
    var lockEntries = ReadLock();
    var matching = lockEntries.Single(entry => Sanitize(entry.Key) == Sanitize(selected));
    Install(matching.Key, matching.Value.Source);
    Console.WriteLine($"Updated {selected}");
    return 0;
}

if (command == "remove")
{
    RequireArguments(args, "--global", "--yes");
    var selected = args[3];
    var folder = Sanitize(selected);
    DeleteEntry(Path.Combine(claudeRoot, folder));
    if (Environment.GetEnvironmentVariable("FAKE_SKILLS_REMOVE_FAILURE") == "after-exposure") return RemovalShutdownFailure();
    DeleteEntry(Path.Combine(canonicalRoot, folder));
    if (Environment.GetEnvironmentVariable("FAKE_SKILLS_REMOVE_FAILURE") == "after-content") return RemovalShutdownFailure();
    var entries = ReadLock();
    foreach (var key in entries.Keys.Where(key => Sanitize(key) == folder).ToList()) entries.Remove(key);
    WriteLock(entries);
    Console.WriteLine($"Removed {selected}");
    if (Environment.GetEnvironmentVariable("FAKE_SKILLS_REMOVE_FAILURE") == "after-complete") return RemovalShutdownFailure();
    return 0;
}

if (command == "list" && args.Contains("--global", StringComparer.Ordinal) && args.Contains("--json", StringComparer.Ordinal))
{
    var entries = ReadLock();
    var listed = Directory.Exists(canonicalRoot)
        ? Directory.EnumerateDirectories(canonicalRoot)
            .Where(path => !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            .Select(path =>
            {
                var match = entries.SingleOrDefault(entry => Sanitize(entry.Key) == Path.GetFileName(path));
                return new
                {
                    name = match.Key ?? Path.GetFileName(path),
                    path,
                    scope = "global",
                    source = match.Value?.Source,
                    sourceUrl = match.Value?.SourceUrl,
                    sourceType = match.Value?.SourceType,
                    status = match.Key is null ? "untracked" : "tracked",
                };
            }).ToList()
        : [];
    // Since skills 1.7.5, lock entries without an installed folder are listed as missing, with no path.
    var missing = entries
        .Where(entry => !Directory.Exists(Path.Combine(canonicalRoot, Sanitize(entry.Key))))
        .Select(entry => new
        {
            name = entry.Key,
            path = (string?)null,
            scope = "global",
            source = entry.Value.Source,
            sourceUrl = entry.Value.SourceUrl,
            sourceType = entry.Value.SourceType,
            status = "missing",
        });
    Console.WriteLine(JsonSerializer.Serialize(listed.Select(item => new { item.name, path = (string?)item.path, item.scope, item.source, item.sourceUrl, item.sourceType, item.status }).Concat(missing)));
    return 0;
}

Console.Error.WriteLine($"Unsupported FakeSkills operation: {string.Join(' ', args)}");
return 2;

void Install(string selected, string source)
{
    var folder = Sanitize(selected);
    var sourcePath = Path.Combine(sourceRoot, "skills", folder);
    if (!Directory.Exists(sourcePath)) throw new InvalidOperationException($"Fixture Skill '{folder}' does not exist.");
    var canonical = Path.Combine(canonicalRoot, folder);
    var claude = Path.Combine(claudeRoot, folder);
    DeleteEntry(claude);
    DeleteEntry(canonical);
    CopyDirectory(sourcePath, canonical);
    if (string.Equals(Environment.GetEnvironmentVariable("FAKE_SKILLS_COPY_FALLBACK"), "1", StringComparison.Ordinal))
    {
        CopyDirectory(sourcePath, claude);
    }
    else
    {
        Junction.Create(claude, canonical);
    }

    if (!string.Equals(Environment.GetEnvironmentVariable("FAKE_SKILLS_LOCK_FAILURE"), "1", StringComparison.Ordinal))
    {
        var entries = ReadLock();
        entries[selected] = new LockEntry
        {
            Source = source,
            SourceUrl = source,
            SourceType = "git",
            SkillPath = $"skills/{folder}/SKILL.md",
            // The real CLI writes a 40-hex GitHub tree SHA when its tree request succeeds and a
            // 64-hex local hash when rate limited; FAKE_SKILLS_FOLDER_HASH=tree selects the former.
            SkillFolderHash = Environment.GetEnvironmentVariable("FAKE_SKILLS_FOLDER_HASH") == "tree"
                ? Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
                    System.Text.Encoding.UTF8.GetBytes(PayloadHasher.HashFolder(sourcePath)))).ToLowerInvariant()
                : PayloadHasher.HashFolder(sourcePath),
            InstalledAt = DateTimeOffset.Parse("2026-01-02T03:04:05Z"),
            UpdatedAt = DateTimeOffset.Parse("2026-01-02T03:04:05Z"),
        };
        WriteLock(entries);
    }
}

Dictionary<string, LockEntry> ReadLock()
{
    if (!File.Exists(lockPath)) return new Dictionary<string, LockEntry>(StringComparer.OrdinalIgnoreCase);
    using var document = JsonDocument.Parse(File.ReadAllText(lockPath));
    return document.RootElement.GetProperty("skills").Deserialize<Dictionary<string, LockEntry>>(
               new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
           ?? new Dictionary<string, LockEntry>(StringComparer.OrdinalIgnoreCase);
}

void WriteLock(Dictionary<string, LockEntry> entries)
{
    Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
    File.WriteAllText(lockPath, JsonSerializer.Serialize(new { version = 3, skills = entries, dismissed = new { } }, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    }));
}

static void RequireExactAddArguments(string[] arguments)
{
    RequireArguments(arguments, "--global", "--yes", "--skill", "--agent");
    var expectedAgents = new[] { "opencode", "codex", "claude-code", "github-copilot" };
    var agents = arguments.Select((value, index) => (value, index))
        .Where(static item => item.value == "--agent")
        .Select(item => arguments[item.index + 1]).ToArray();
    if (!agents.SequenceEqual(expectedAgents)) throw new InvalidOperationException("All four explicit agents are required in settled order.");
}

static void RequireArguments(string[] arguments, params string[] required)
{
    foreach (var value in required)
    {
        if (!arguments.Contains(value, StringComparer.Ordinal)) throw new InvalidOperationException($"Required argument '{value}' is missing.");
    }
}

static string Sanitize(string name)
    => System.Text.RegularExpressions.Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9._]+", "-").Trim('.', '-');

static void CopyDirectory(string source, string destination)
{
    foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
    {
        var target = Path.Combine(destination, Path.GetRelativePath(source, file));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file, target, overwrite: true);
    }
}

static void DeleteEntry(string path)
{
    if (!Directory.Exists(path)) return;
    var recursive = !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    Directory.Delete(path, recursive);
}

static bool ShouldFail(string operation)
    => string.Equals(Environment.GetEnvironmentVariable("FAKE_SKILLS_FAIL_OPERATION"), operation, StringComparison.Ordinal);

static bool FalseSuccess(string operation)
    => string.Equals(Environment.GetEnvironmentVariable("FAKE_SKILLS_FALSE_SUCCESS_OPERATION"), operation, StringComparison.Ordinal);

static int RemovalShutdownFailure()
{
    Console.Error.WriteLine("Assertion failed: !(handle->flags & UV_HANDLE_CLOSING), file src\\win\\async.c, line 94");
    return unchecked((int)0xC0000409);
}

static void RecordInvocation(string[] arguments)
{
    var path = Environment.GetEnvironmentVariable("FAKE_SKILLS_INVOCATIONS");
    if (!string.IsNullOrWhiteSpace(path)) File.AppendAllText(path, JsonSerializer.Serialize(arguments) + Environment.NewLine);
}

sealed class LockEntry
{
    public string Source { get; set; } = string.Empty;
    public string? SourceUrl { get; set; }
    public string SourceType { get; set; } = string.Empty;
    public string? SkillPath { get; set; }
    public string SkillFolderHash { get; set; } = string.Empty;
    public DateTimeOffset? InstalledAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}
