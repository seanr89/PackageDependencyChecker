# Changelog

All notable changes to **PackageDependencyChecker (DepCheck)** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

Releases are automatically tagged on merges to `main` via [`.github/workflows/semver-tag.yml`](.github/workflows/semver-tag.yml):
- **Default:** `minor` bump (`vX.(Y+1).0`)
- **`#major`:** `major` bump (`v(X+1).0.0`)
- **`#minor`:** `minor` bump (`vX.(Y+1).0`)
- **`#patch`:** `patch` bump (`vX.Y.(Z+1)`)

## [Unreleased]

### Added
- Safe post-update lockfile sync, build/test verification, manifest diff preview, and one-click rollback for Mode B package updates: added read-only `POST /api/analysis/{id}/update/preview` with line-numbered unified diffs, opt-in `POST /api/analysis/{id}/update/verify` executing strictly allowlisted `npm`/`dotnet` commands with canonical working directories, timeouts, bounded stdout/stderr capture, and automatic lockfile re-parse/re-scoring, `POST /api/analysis/{id}/update/rollback` restoring pre-update manifests, companion lockfiles, and analysis state, and the accessible native `<dialog>` `PackageUpdateModal` UI with inline dashboard **Revert** support (#44).
- Full transitive dependency graph and parent-upgrade recommendations: `NpmManifestParser` and `NuGetManifestParser` now capture multiple unique dependency paths (bounded to top 10 paths prioritizing distinct direct parents, with `totalDependencyChainCount`), `NpmRegistryClient` and `NuGetRegistryClient` extract target-version dependency ranges from existing metadata responses, `DependencyGraphAnalyzer` classifies whether upgrading each direct parent `eliminates`, `bumps-version`, is `unlikely`, or is `unknown` for transitive packages, `PackageDetailDrawer` adds an interactive **Why is this installed?** view with click-to-jump parent navigation and parent-upgrade vs. `overrides`/direct `PackageReference` guidance, and Markdown/HTML reports export the multi-path graph and parent recommendations (#46).
- CVE reachability triage in Mode B local usage scanning: `LocalUsageScanner` now also scans direct `npm` and `NuGet` packages with `securityAdvisories.Count > 0` regardless of SemVer jump (preserving all path-safety guardrails and caps, and keeping the `+25` `RiskScoringEngine` usage weight restricted to `Major` or breaking upgrades). Added `Imported in repo` vs. `No direct imports found` (with transitive/indirect caveat) indicators in `DependencyTable`, `PackageDetailDrawer`, and Markdown/HTML report exports, a `Used in code` quick filter chip, and reachability notes in PR descriptions (#43).
- Multi-project and monorepo workspace scanning in Mode B: `.sln`/`.slnx` .NET solution and npm/pnpm/yarn workspace discovery, multi-manifest / workspace / **Scan All** selection in `POST /api/analyze/upload`, deduplicated shared external lookups (registries, OSV, KEV/EPSS, GitHub changelogs, OpenSSF Scorecard/health, and local usage scan), per-project manifest-targeted package updates, and combined dashboard project rollup pills, project filtering, **Group by Project** table/report modes, and Projects Overview exports (#36).
- CISA Known Exploited Vulnerabilities (KEV) and FIRST EPSS exploitability enrichment for OSV security advisories (via CVE IDs and aliases), with local caching, non-fatal offline degradation (`KEV_FEED_UNAVAILABLE`, `EPSS_LOOKUP_FAILED`), strictly unchanged upgrade risk scoring, KEV/EPSS UI indicators, filter chip, sortable EPSS column, and Markdown/HTML/JSON report support (#40).
- One-click **Create Quick Wins Branch** Git workflow (for Mode B local Git repositories with dirty-tree warnings, safe branch validation, scoped commits, and automatic rollback if nothing changed — never pushing automatically) and **Copy PR Description** Markdown generator for Quick Wins or any selected packages (#45).
- Package health signals across npm and NuGet scans: deprecation notices (with replacement guidance), configurable staleness detection (`StaleThresholdMonths`, default 24 months), GitHub repository archive status, and OpenSSF Scorecard scores with caching and graceful degradation (`SCORECARD_UNAVAILABLE`). Surfaced in `DependencyTable` (with `Deprecated`, `Stale`, and `Archived` filter chips), `PackageDetailDrawer`, and Markdown/HTML/JSON report exports (#42).
- Copyable manual CLI upgrade command bar (`npm`, `NuGet`, and `Docker`) alongside the **Update to `<version>`** action in `PackageDetailDrawer`, including clipboard copy feedback, shell quoting, and contextual notes for transitive and Dockerfile updates (#31).
- Dockerfile vulnerability scanning (`Dockerfile`, `Dockerfile.*`, `*.Dockerfile`) across Mode A upload and Mode B repository discovery, including multi-stage `ARG` resolution, Docker Hub / MCR tag checks, pinned OS package OSV lookups, hardening checks (root user, `:latest`/unpinned tags, EOL images, `curl | sh`, remote `ADD`, redacted hardcoded secrets), and base image tag updates (#29).

### Added
- Automated semantic versioning workflow (`.github/workflows/semver-tag.yml`) and version bump helper (`scripts/next-version.sh`) supporting `#major`, `#minor`, and `#patch` commit directives with `minor` as the default on merges to `main`.
- Initial `CHANGELOG.md` following Keep a Changelog format.
- Explainer and agentic maintenance docs: `AGENTS.md`, `.github/README.md`, and `.github/copilot-instructions.md`.

## [0.1.0] - 2026-12-24

Initial release of **PackageDependencyChecker (DepCheck)** — a local-first, zero-database web application for analyzing `npm` and `NuGet` dependencies.

### Added
- **Backend Architecture & API:**
  - .NET 10 solution (`DepAnalyzer.Api`, `DepAnalyzer.Tests`), DTOs, configuration, and health endpoint (`#1`).
  - Async analysis pipeline, background job runner, and Server-Sent Events (SSE) progress streaming (`#7`).
  - Single-process static hosting serving the built frontend SPA directly from `DepAnalyzer.Api` (`#14`).
- **Manifest Parsing:**
  - `IManifestParser` and `NpmManifestParser` for `package-lock.json` (v2/v3) with `package.json`-only fallback (`#2`).
  - `NuGetManifestParser` supporting `.csproj` (including multi-target TFMs), Central Package Management (`Directory.Packages.props`), and `packages.lock.json` (`#3`).
- **Registry, Advisory & Changelog Analysis:**
  - `NpmRegistryClient` and `NuGetRegistryClient` for querying public package registries (`#4`).
  - `OsvAdvisoryClient` with batch vulnerability querying and advisory hydration (`#5`).
  - `GitHubChangelogAnalyzer` with rate-limit budget handling and breaking-change extraction (`#6`).
- **Local Repository Scanning & Risk Scoring:**
  - Local repository manifest discovery and `LocalUsageScanner` with path guardrails and caps (`#9`).
  - Deterministic `RiskScoringEngine` computing `0–100` upgrade risk scores and Quick Win flags (`#8`).
- **Report Export:**
  - `ReportGenerator` and `POST /api/reports/export` supporting Markdown (`.md`), standalone HTML (`.html`), and JSON (`.json`) exports (`#10`).
- **Frontend UI:**
  - React + TypeScript + Vite + Tailwind CSS app with API/SSE client, `UploadPanel`, and `ProgressStepper` (`#11`).
  - `WarningsBanner`, `SummaryCards`, interactive 4×5 `RiskMatrix`, and searchable/sortable `DependencyTable` (`#12`).
  - `PackageDetailDrawer` and `ExportMenu` (`#13`).
  - DepCheck branding, native repository directory picker, and bulk/individual package update actions.
- **Developer Experience & Docs:**
  - Root `Makefile` for building, packaging, running, checking status, viewing logs, and stopping services.
  - Design spec (`design.md`), architecture doc (`docs/architecture.md`), implementation plan (`docs/implementation-plan.md`), and `README.md`.

[Unreleased]: https://github.com/seanr89/PackageDependencyChecker/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/seanr89/PackageDependencyChecker/releases/tag/v0.1.0
