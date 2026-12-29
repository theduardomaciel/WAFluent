# Agent rules

## Commit messages

- Use Conventional Commits for every commit: `<type>(<scope>): <description>`. The scope is optional when it does not clarify the change.
- Use an imperative, lowercase description and a type that matches the change, such as `feat`, `fix`, `docs`, `refactor`, `perf`, `test`, or `chore`.
- Put context and verification in the body. Mark incompatible changes with a `BREAKING CHANGE:` footer.
- Example: `fix(pins): resolve history pins by parent message key`.

## Development and compatibility

- WAFluent is in heavy development and is not used by users yet.
- Breaking changes are okay when they improve performance, stability, or code quality. Aggressive simplification is preferred over preserving unreleased behavior.
- For now, do not add backwards-compatibility shims, legacy fallbacks, or migrations solely to keep unreleased data or behavior working. Remove obsolete paths and update call sites and tests instead.
- Call out breaking changes in the commit body or footer and run the relevant Rust tests and Windows build.
