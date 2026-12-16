<img src="assets/branding/snap-v1/skilly-logo.png" alt="Skilly" width="640" />

# Skilly

**One home for every agent Skill.**

Find, install, update, and share Skills across **OpenCode, Codex, Claude Code, GitHub Copilot, and Antigravity** from one Windows app. Keep a single copy of each Skill, see where it came from, and review what changes before updating.

A Skill is a folder of instructions and optional scripts, references, or assets that gives your coding agent a reusable workflow. Skilly helps you keep that collection organized as it grows.

**Windows 11 · x64 · Portable · Pre-release**

[Try Skilly](#try-skilly) · [Features](#what-you-can-do) · [Share Skill sets](#share-skill-sets) · [Feedback](https://github.com/berghtho/skilly/issues)

![Skilly workbench showing installed Skills, available updates, source details, and exposure to four coding agents](assets/skilly-workbench.png)

*Screenshots show the current app with an example library. Sources, revisions, and update content are illustrative.*

Hover over a toolbar icon for its action name. Selected Details and Review updates controls have a blue background. Inspect, Refresh, and Update all also support Alt+I, Alt+R, and Alt+A.

<details>
<summary>Compact workbench</summary>

![Skilly at its minimum window size, with all toolbar actions visible](assets/skilly-workbench-compact.png)

</details>

## Try Skilly

There is no packaged release yet. You can build a portable executable with **Git** and the **.NET 10 SDK** on Windows 11 x64. Run these commands in PowerShell:

```powershell
git clone https://github.com/berghtho/skilly.git
cd skilly
dotnet publish src/Skilly/Skilly.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish
.\artifacts\publish\Skilly.exe
```

The resulting `Skilly.exe` is self-contained: no separate .NET runtime or installer is needed to run it. Skilly has no account, cloud backend, or background daemon.

On first launch, Skilly discovers your existing global Skills. Select one to read its `SKILL.md`, inspect its source and status, or open its folder. Already have a `.skilly.zip` from a teammate? Choose **Import set** to review and add it offline.

## What you can do

| Feature | What it does |
| --- | --- |
| **Browse before installing** | Inspect a source, search by name, path, or description, and choose only the Skills you want. GitHub and Microsoft APM sources include a `SKILL.md` preview. |
| **Manage one collection** | See installed Skills, source information, health, and availability across all five agents in one workbench. Filter, sort, and select multiple rows. |
| **Review updates** | Compare installed and available files, including scripts, before applying an update. Track batch progress and per-Skill results in History. |
| **Bring existing Skills along** | Discover manually installed Skills and adopt them into managed updates when Skilly can verify their source. |
| **Share complete sets** | Bundle selected Skill folders into a ZIP, then import a whole toolkit or just the pieces you need. |

### Install from your sources

Choose a provider, enter a source, and inspect it. Select a row to preview it; check its box to include it in the installation. Existing local destinations remain visible and cannot be overwritten by an install.

Skilly uses the tools already on your machine. You only need the prerequisites for the provider you choose:

| Provider | Prerequisites |
| --- | --- |
| **GitHub** | Git and GitHub CLI (`gh`), authenticated with `gh auth login`. Uses your existing access for private repositories. |
| **skills** | Git, Node.js, npm, and npx. Skilly invokes the pinned `skills@1.11.0` CLI. |
| **Microsoft APM** | The Microsoft `apm-cli` executable (`apm`), 0.28.0 or newer, on your PATH. Tested with 0.42.0. If you set `APM_HOME`, Skilly uses that folder instead of `~/.apm`; this needs APM 0.36 or newer. Skilly reads lockfile versions 1, 2 and 4; APM 0.37 and newer rewrite the global lock as version 4 on their first install or update, and Skilly rebinds its records when that happens. |

Skilly checks provider readiness and reports missing or incompatible tools. It does not install those prerequisites or store your source credentials.

## Review changes before updating

See which files were added, changed, or removed, then inspect the diff or either file version. For APM packages, the review includes every affected Skill.

![Update review showing a SKILL.md diff alongside the affected Skill and changed files](assets/skilly-update-preview.png)

When an APM library adds or removes Skills, the update installs the new ones and removes the ones the library dropped; the review lists both. If a new Skill's name matches a folder you already have, that update stays blocked until you move or rename the folder.

Locally modified content is protected from routine updates. Skilly checks the installed and available content again when applying, so a stale preview cannot silently authorize a different update. During a batch, **Stop after current** finishes the active provider operation and leaves the rest untouched.

If an update or check fails, **Replace install** fetches a clean copy from the recorded source and shows the replacement paths before applying. It remains available after a failed check. Skills no longer listed upstream show an explanation and can be uninstalled; other Skills in the library can still update.

Use **Hide Skill** in Skill details to hide an installation, including legacy Codex or Claude files. **Show hidden** starts off each launch; enable it to see hidden Skills and choose **Unhide Skill**. Hidden preferences persist locally. Hiding changes only the display; files, agent exposures, and updates continue unchanged.

## Update without the window

`Skilly.exe --headless` runs without a window, for scheduled tasks and scripts:

1. Refreshes update checks for GitHub, skills, and Microsoft APM Skills.
2. Applies every available update **without review**. Updates that a provider reports as blocked have no applicable change, so they are listed instead of applied.
3. Rescans every agent's Skill folders and lists anything that needs attention, such as collisions, links an agent skips, or locally modified Skills. It also checks agent setup that hides every Skill. For example, Antigravity sessions started through an ACP host such as T3 Code read `~/.agents/skills` only when `~/.gemini/config/skills.json` lists it. The window shows the same setup problems in its status line.

Results go to History, the log, and `%LOCALAPPDATA%\Skilly\headless-last-run.json`. Run it with `Start-Process Skilly.exe --headless -Wait -PassThru` to read the exit code: `0` success, `1` some updates failed, `2` Recovery Required (nothing changed), `3` Skilly is already open (nothing changed), `4` stopped by an unexpected error.

## Share Skill sets

Give a teammate your review, testing, and research toolkit in one file.

1. Choose **Export set**, name the set, and select your Skills. Save the `.skilly.zip` file.
2. Share the file. It includes complete Skill folders: instructions, scripts, references, and assets. Check those folders for private files first.
3. In Skilly, choose **Import set**, review the contents, and select what to add. Existing names are skipped; nothing is overwritten.

| Choose what to share | Review what to import |
| --- | --- |
| ![Export dialog with six Skills selected for a team development toolkit](assets/skilly-export.png) | ![Import dialog with five Skills selected and an existing Skill skipped](assets/skilly-import.png) |

Imports work offline and do not execute bundled scripts or provider commands. New Skills are available to all five agents. They start as **Unmanaged** snapshots of the shared files; source updates require a later, verified Adoption. Sharing a set does not transfer account settings, credentials, or management records.

<details>
<summary>Archive format and validation</summary>

The version 1 archive contains `skill-set.json` and files under `skills/<folder-name>/`. Limits are 1,000 Skills, 10,000 files, 64 MiB per file, and 512 MiB of payload. Empty directories are omitted.

Skilly rejects invalid metadata, symbolic links, junctions, unsafe paths, unexpected files, and checksum failures before installation. Checksums detect corruption; they do not authenticate the sender. Only import files from sources you trust.

Interrupted imports are reconciled at startup. Modified or ambiguous content requires recovery instead of being deleted.

</details>

## How your Skills are organized

New installations live in `~/.agents/skills`, with a Claude Code junction exposing the same files there too. Skilly also discovers supported legacy locations. Source tracking, operation history, and management state stay local.

Turn on **Group by Library**, then click **Update Library** to refresh the source and choose additional Skills, even when installed Skills are already current. Skills already present locally stay checked and cannot be installed again. After closing the inspector, available updates for installed Skills follow the usual update workflow.

Discovery errors do not prevent updates to installed Skills. Update batches continue past individual failures; each result appears in History. A launch Check yields to requested maintenance. The skills provider checks shared libraries with one isolated acquisition per exact source reference, while still verifying each installation's content, lock evidence, and exposure.

Skilly currently manages **global Skills on Windows 11 x64**. Project-level Skills are outside its scope. APM updates that add or remove Skills from a package can be previewed, but cannot yet be applied by the managed updater.

## Development and feedback

To run from source during development:

```powershell
dotnet run --project src/Skilly
```

See [release validation](docs/release-validation.md) for build checks and optional live tests, and [CONTEXT.md](CONTEXT.md) for the domain model.

Tried Skilly? [Report a problem or suggest an improvement](https://github.com/berghtho/skilly/issues). Include your provider and the action you were taking so the behavior is easy to reproduce.
