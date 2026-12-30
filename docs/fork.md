# Working in this fork

This repository is a fork of [happygoldenbeetle/WAFluent](https://github.com/happygoldenbeetle/WAFluent).
It keeps upstream's history and adds releases of its own, built by
[`.github/workflows/release.yml`](../.github/workflows/release.yml).

## Remotes

| Remote | Repository | Push |
|---|---|---|
| `origin` | this fork | `git push` goes here |
| `upstream` | happygoldenbeetle/WAFluent | fetch only (`no_push`) |

`git push` with no arguments reaches `origin` even after fetching `upstream`, because
`remote.pushDefault` is `origin`; new branches start tracking `origin` on their first push
(`push.autoSetupRemote`). The `upstream` push URL is deliberately broken, so a typo in
`git push upstream main` fails instead of writing to someone else's repository.

## Taking upstream's changes

```bash
git fetch upstream
git switch main
git merge upstream/main      # or: git rebase upstream/main
git push
```

Upstream tags come along with the fetch (`git tag -l` lists them). Merging a `Release <tag>`
commit of this fork into `main` again after an upstream merge is normal — the version numbers in
the README and `tools/installer.iss` are only read by people; the tag alone decides what a release
is.

## Releasing

```bash
tools\release.ps1 -Version 0.2.0            # writes the version, commits, tags v0.2.0, pushes
tools\release.ps1 -Version 0.2.0 -WhatIf    # shows the changes and commands instead
```

The script refuses to run on a dirty tree, on a detached HEAD, or for a tag that already exists
here or on `origin`. It writes the version into `README.md` (badge and build command),
`src/WhatsAppNative.csproj` (the version a build from source reports to the updater) and
`tools/installer.iss` (the fallback `Version`), then commits, tags and pushes both.

Pushing the tag is what starts the release: the workflow builds the app and the Rust core on a
clean Windows machine, compiles the Inno Setup installer with the version taken from the tag, and
attaches `WAFluent-<version>-setup.exe` and its `.sha256` to a GitHub Release titled
`WAFluent <version>`. Its notes are an install section plus the commits since the previous tag.

Running the workflow by hand from the Actions tab (`Release → Run workflow`) re-releases a tag
that already exists: it rebuilds and replaces the asset with `--clobber`, without moving the tag.
Use that for a build that failed or an asset that was lost.

Nothing needs Inno Setup, Rust or the .NET SDK locally to release — only to run the app from
source, as the [README](../README.md#build) describes.

## Updating

Installed copies update themselves: **Settings → About → Check for updates** reads
`https://api.github.com/repos/theduardomaciel/WAFluent/releases` (`src/Services/Updater.cs`),
compares the newest tag with the version the app was built as, and — when there is something
newer — shows the release notes and installs it from there. The notes are the release body as
Markdown, read by `src/Helpers/Markdown.cs`.

The installer goes to `%LOCALAPPDATA%\WAFluent\updates`, is checked against the size GitHub gives
for it and against its `.sha256` when the release carries one, and is run with `/SILENT`. The app
closes so its own files — the core's included — can be replaced, and the installer opens it again
when they are (`[Run]` in `tools/installer.iss`). A download that stopped half way is never run:
the next try starts over rather than trusting it.

Two things follow from that, both of them deliberate:

- Only this fork's releases are offered. Upstream's are its own builds and their numbers say
  nothing about this one. `WAFLUENT_UPDATE_REPO` points the check at another repository — the
  parent's, say — without a build for it.
- A build from source reports the version in `src/WhatsAppNative.csproj`, which `tools\release.ps1`
  keeps equal to the last release, so working from source never looks newer than the release it
  came from.

The app asks once by itself at most every six hours (the time is kept in `ui.json`, as
`UpdatesCheckedAt`) and puts a dot on Settings when something is waiting. The button always asks.

`WAFLUENT_SELFTEST=update` tries the flow without a real release: a fabricated one (one patch
above this copy, no installer attached) fills Settings › About — the install button, the dot on
the rail, the status line — and the notes dialog opens once. Nothing is downloaded and nothing
runs; the automatic check stands down for the run, and the manual button still asks GitHub.

## Sending changes back

Changes worth having upstream go as pull requests against the parent repository:

```bash
gh pr create --repo happygoldenbeetle/WAFluent --head theduardomaciel:<branch>
```

Branches here are unaffected by that: `origin` stays the fork, and `upstream` stays fetch-only.
