# GitHub Workflows & Tagger Bot

This directory contains automation for **PackageDependencyChecker (DepCheck)**.

## Semantic Version & Release Bot

- **Workflow:** [`workflows/semver-tag.yml`](workflows/semver-tag.yml)
- **Helper script:** [`../scripts/next-version.sh`](../scripts/next-version.sh)
- **Changelog:** [`../CHANGELOG.md`](../CHANGELOG.md)

### How it works

On every push or merge to `main`:
1. Checks out the full git history and tags (`fetch-depth: 0`).
2. Checks if `HEAD` already has a `vX.Y.Z` tag; if so, skips tagging (idempotent).
3. Finds the latest `vX.Y.Z` tag (falling back to `v0.0.0` if none exist).
4. Passes the tag and commit message to `scripts/next-version.sh`:
   - **Default (no directive):** bumps `minor` (`v0.1.0` → `v0.2.0`)
   - **`#major`:** bumps `major` (`v0.1.0` → `v1.0.0`)
   - **`#minor`:** bumps `minor` (`v0.1.0` → `v0.2.0`)
   - **`#patch`:** bumps `patch` (`v0.1.0` → `v0.1.1`)
5. Creates an annotated git tag `vX.Y.Z`, pushes it to `origin`, and creates a GitHub Release with auto-generated release notes starting from the previous tag.

### Directive rules

- Case-insensitive (`#PATCH`, `#Patch`, `#patch` all work).
- Word-boundary matched (so `#patchwork` does not trigger a patch bump).
- If multiple directives appear in one commit message (e.g., a squash merge), precedence is `#major` > `#minor` > `#patch`.
- To skip CI for a push, include `[skip ci]` in the commit message (handled natively by GitHub Actions).

### Testing locally

```bash
./scripts/next-version.sh v0.1.0 "feat: add new filter"        # -> v0.2.0
./scripts/next-version.sh v0.1.0 "fix: handle null lockfile #patch"  # -> v0.1.1
./scripts/next-version.sh v0.1.0 "feat!: breaking API change #major" # -> v1.0.0
```

### Troubleshooting

- **Permission error pushing tag / creating release:** Confirm repository Settings → Actions → General → Workflow permissions allows **Read and write permissions** (the workflow also declares `permissions: contents: write`).
- **Missing previous tag in notes:** Ensure the initial tag (`v0.1.0`) is pushed to `origin` (`git push origin v0.1.0`).
- **AI/Agent guidance:** See [`../AGENTS.md`](../AGENTS.md) and [`copilot-instructions.md`](copilot-instructions.md).
