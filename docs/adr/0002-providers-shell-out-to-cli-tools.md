# Source Providers shell out to external CLIs instead of calling APIs directly

Every Source Provider is a wrapper around an external command-line tool — `gh` for GitHub, `skills` for the skills CLI, `apm` for Microsoft APM — driven through `Infrastructure/ProcessRunner.cs`. The alternative (HTTP clients with embedded auth, or a bundled libgit2) was rejected because it would force Skilly to store or manage credentials, contradicting the local-only promise (no account, no credential storage). Authentication is delegated entirely to the user's existing `gh auth` / tool setup.

## Consequences

- Skilly is only as capable as the installed tool versions; provider checks must degrade to `Source Unavailable` / `Check Failed` when a CLI is missing or unauthenticated, never crash.
- All provider behavior is testable by substituting fake executables (`tests/FakeGh`, `tests/FakeApm`, `tests/FakeSkills`, `tests/FakeGit`) on `PATH`.
- When `gh api` repeatedly returns malformed JSON, GitHub Check, update acquisition, and Replace install can fetch the selected Skill through Git directly. Git uses `gh auth git-credential` through per-process configuration, without changing global Git settings. Recovery resolves the recorded branch, tag, or commit and verifies the detached commit, selected tree, and every file's blob identity before replacement. Invalid payload evidence still fails; recovery does not treat it as source content.
- The `skills` CLI is invoked at one exact pinned version (`SkillsCliClient.Package`), and every managed Skill's provider evidence names that version. When the pin is raised, the old version moves to `SkillsCliClient.PreviousVersions` so evidence written under it stays valid until the next provider mutation rewrites it. Without that, raising the pin would block Check and update for every skills-managed Skill.
