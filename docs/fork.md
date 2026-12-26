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
here or on `origin`. It writes the version into `README.md` (badge and build command) and
`tools/installer.iss` (the fallback `Version`), then commits, tags and pushes both.

Pushing the tag is what starts the release: the workflow builds the app and the Rust core on a
clean Windows machine, compiles the Inno Setup installer with the version taken from the tag, and
attaches `WAFluent-<version>-setup.exe` to a GitHub Release titled `WAFluent <version>`. Its notes
are an install section plus the commits since the previous tag.

Running the workflow by hand from the Actions tab (`Release → Run workflow`) re-releases a tag
that already exists: it rebuilds and replaces the asset with `--clobber`, without moving the tag.
Use that for a build that failed or an asset that was lost.

Nothing needs Inno Setup, Rust or the .NET SDK locally to release — only to run the app from
source, as the [README](../README.md#build) describes.

## Sending changes back

Changes worth having upstream go as pull requests against the parent repository:

```bash
gh pr create --repo happygoldenbeetle/WAFluent --head theduardomaciel:<branch>
```

Branches here are unaffected by that: `origin` stays the fork, and `upstream` stays fetch-only.
