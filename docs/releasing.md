# Releasing

How a release happens in this repo, for humans and AI agents alike. The short version:
**draft → notes → human approval → tag push**. Nothing is published without a human's
explicit approval.

## What a release is

A release is a git tag `vX.Y.Z` on `main`. Pushing the tag starts the GitHub Actions
workflow (`.github/workflows/release.yml`), which builds the app and the Rust core, wraps
them in the Inno Setup installer, and publishes a GitHub Release with notes and a SHA-256
checksum. `tools/release.ps1` writes the version into the files that carry it
(`tools/installer.iss`, `src/WhatsAppNative.csproj`, `README.md`), commits, tags and pushes.

Release notes come from `docs/release-notes/vX.Y.Z.md` when that file exists (curated
notes win); without it the workflow falls back to the raw commit list since the last tag.

## The flow

### 1. Draft — what is in this release

```pwsh
tools\draft-release.ps1
```

Read-only. Prints the commits since the last tag, the commits not yet on the remote's
main, and a suggested next version (breaking → major, `feat` → minor, otherwise patch).
Run `git fetch` first if you want the not-pushed list fresh.

### 2. Choose the version

- **Patch** (0.2.0 → 0.2.1): fixes only.
- **Minor** (0.2.1 → 0.3.0): new features, no breaking changes.
- **Major** (0.x → 1.0.0): breaking changes — must be called out in the notes.

The script's suggestion is a starting point; the human decides.

### 3. Write the notes

Create `docs/release-notes/vX.Y.Z.md`. Write for **users, not developers**: no commit
hashes, no Conventional-Commit jargon — "video calls no longer appear upside down", not
"negate the peer's frame-rotation bits". Group by theme (`## What's new`, `## Fixed`,
`## Good to know`); `docs/release-notes/v0.2.0.md` is the style reference. Only claim
what the commits actually contain — never invent features. Breaking changes must be
called out explicitly.

Commit the notes on their own:

```pwsh
git add docs/release-notes/vX.Y.Z.md
git commit -m "docs(release): notes for vX.Y.Z"
```

### 4. Approval gate

Show the human the version and the notes. **Never push a tag, and never run
`tools/release.ps1`, without their explicit approval.** This is the one step an agent
must not perform on its own initiative.

### 5. Cut the release

The tree must be clean (`tools/release.ps1` refuses otherwise — commit or stash first):

```pwsh
tools\release.ps1 -Version X.Y.Z
```

It bumps the version files, commits, tags `vX.Y.Z` and pushes. The workflow then builds
and publishes; watch the Actions run and check the GitHub Release appears with the
installer, its `.sha256`, and the curated notes.

## Rules

- Never publish (tag push) without explicit human approval.
- Never invent notes content; only what the commits contain.
- One release per tag; if a tag exists locally or on the remote, bump the version.
- `tools/release.ps1 -WhatIf` prints every change without touching anything — use it to
  rehearse.
