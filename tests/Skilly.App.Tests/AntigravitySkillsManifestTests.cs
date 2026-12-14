using System.IO;
using Skilly.Skills;

namespace Skilly.App.Tests;

public sealed class AntigravitySkillsManifestTests : IDisposable
{
    private readonly InventoryFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private string Home => _fixture.Home;

    private void WriteManifest(string json)
    {
        Directory.CreateDirectory(_fixture.Root(".gemini/config"));
        File.WriteAllText(AntigravitySkillsManifest.ManifestPath(Home), json);
    }

    [Fact]
    public void Nothing_is_reported_when_Antigravity_is_not_in_use()
        => Assert.Null(AntigravitySkillsManifest.Problem(Home));

    [Fact]
    public void A_missing_manifest_is_reported_when_T3_Code_hosts_Antigravity()
    {
        Directory.CreateDirectory(_fixture.Root(".t3/userdata/providers/antigravity"));

        var problem = AntigravitySkillsManifest.Problem(Home);

        Assert.NotNull(problem);
        Assert.Contains("is missing", problem);
        Assert.Contains(_fixture.Root(".agents/skills").Replace('\\', '/'), problem);
    }

    [Theory]
    [InlineData("ABSOLUTE")]
    [InlineData("~/.agents/skills")]
    [InlineData("~\\\\.agents\\\\skills\\\\")]
    [InlineData("../../.agents/skills")]
    public void A_manifest_entry_for_the_canonical_root_is_accepted(string path)
    {
        if (path == "ABSOLUTE") path = _fixture.Root(".agents/skills").Replace('\\', '/');
        WriteManifest($$"""
            {
              // comments and trailing commas are tolerated
              "entries": [
                { "path": "C:/elsewhere/skills" },
                { "path": "{{path}}" },
              ]
            }
            """);

        Assert.Null(AntigravitySkillsManifest.Problem(Home));
    }

    [Fact]
    public void A_manifest_without_the_canonical_root_is_reported()
    {
        WriteManifest("""{ "entries": [ { "path": "C:/elsewhere/skills" } ] }""");

        Assert.Contains("has no entry for", AntigravitySkillsManifest.Problem(Home));
    }

    [Fact]
    public void An_unreadable_manifest_is_reported()
    {
        WriteManifest("{ not json");

        Assert.Contains("could not be read", AntigravitySkillsManifest.Problem(Home));
    }

    [Fact]
    public void The_scan_carries_the_problem_as_an_Antigravity_setup_problem()
    {
        Directory.CreateDirectory(_fixture.Root(".gemini"));
        _fixture.WriteSkill(".agents/skills", "alpha", "alpha", "Alpha.");

        var snapshot = new InventoryScanner().Scan(Home);

        var setup = Assert.Single(snapshot.SetupProblems);
        Assert.Equal(Harness.Antigravity, setup.Harness);
        Assert.Equal(AntigravitySkillsManifest.ManifestPath(Home), setup.Path);
    }
}
