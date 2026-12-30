---
name: release
description: Load this skill when the user asks to cut, draft, or prepare a new release or version — version bump, release notes, tagging, or publishing. Follow the repository's release procedure in docs/releasing.md.
---

# Release

Follow `docs/releasing.md` at the repo root exactly. In short:

1. Run `tools\draft-release.ps1` for the commits since the last tag, the not-yet-pushed
   commits, and a suggested version.
2. Propose the version with the human (patch = fixes, minor = features, major = breaking)
   and draft user-facing notes into `docs/release-notes/v<version>.md` — no commit hashes,
   no Conventional-Commit jargon, only what the commits contain. Commit them as
   `docs(release): notes for v<version>`.
3. Show the human the version and the notes and get **explicit approval**.
4. Only then run `tools\release.ps1 -Version <version>` — it commits the version files,
   tags and pushes, and the workflow builds and publishes.

Never push a tag or publish a release without explicit human approval. Never invent notes
content. The full procedure, rules and caveats are in `docs/releasing.md` — read it before
acting, it is the authority when this summary and it disagree.
