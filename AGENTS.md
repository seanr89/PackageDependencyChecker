# AGENTS.md

Instructions and reference guide for AI agents and contributors working on **PackageDependencyChecker (DepCheck)**.

## Platform Overview

PackageDependencyChecker is a **local-first, zero-database web application** that analyzes `npm` and `NuGet` dependencies, queries public registries and OSV security advisories, extracts breaking-change signals from GitHub Releases, optionally scans a local repository for direct usage, calculates deterministic upgrade risk scores, and exports actionable reports (Markdown, standalone HTML, JSON).

- **Backend:** .NET 10 Web API (`backend/DepAnalyzer.Api`) with xUnit tests (`backend/DepAnalyzer.Tests`).
- **Frontend:** React 18 + TypeScript + Vite + Tailwind CSS (`frontend/`) with Vitest + Testing Library tests.
- **Hosting:** In production/single-process mode, `DepAnalyzer.Api` serves the built SPA from `frontend/dist` or `wwwroot` while isolating `/api/*` routes.

## Repository Layout

| Path | Purpose |
| --- | --- |
| `PackageDependencyChecker.slnx` | .NET 10 solution file |
| `Makefile` | Build, test, package, run, stop, status, and log wrappers |
| `CHANGELOG.md` | Release history (Keep a Changelog format) |
| `scripts/next-version.sh` | Semver bump calculator used by CI and local checks |
| `.github/workflows/semver-tag.yml` | Automated tagger & GitHub Release bot on merges to `main` |
| `.github/WORKFLOWS.md` | Explainer guide for the tagger bot & workflows |
| `backend/DepAnalyzer.Api/Program.cs` | Host setup, DI registration, CORS, static SPA fallback |
| `backend/DepAnalyzer.Api/Configuration/AnalyzerOptions.cs` | Typed configuration options (`Analyzer:*`) |
| `backend/DepAnalyzer.Api/Endpoints/` | Minimal API endpoints (`AnalysisEndpoints`, `RepoEndpoints`, `ReportEndpoints`) |
| `backend/DepAnalyzer.Api/Models/` | DTOs & contract models (`AnalysisModels`, `JobModels`, `PackageUpdateModels`, `RepoModels`, `ReportModels`) |
| `backend/DepAnalyzer.Api/Services/Parsers/` | `npm` and `NuGet` manifest parsers |
| `backend/DepAnalyzer.Api/Services/Registries/` | `registry.npmjs.org` and `api.nuget.org` clients |
| `backend/DepAnalyzer.Api/Services/Advisories/` | `api.osv.dev` batch advisory client |
| `backend/DepAnalyzer.Api/Services/Changelogs/` | GitHub Releases changelog & breaking-change analyzer |
| `backend/DepAnalyzer.Api/Services/RepoScanner/` | Local repo manifest discovery & usage scanner |
| `backend/DepAnalyzer.Api/Services/Scoring/` | Deterministic `RiskScoringEngine` |
| `backend/DepAnalyzer.Api/Services/Jobs/` | Async pipeline runner & SSE progress streaming |
| `backend/DepAnalyzer.Api/Services/Reporting/` | Report export generator (`.md`, `.html`, `.json`) |
| `backend/DepAnalyzer.Api/Services/Updates/` | Bulk/individual package updater service |
| `backend/DepAnalyzer.Tests/` | Unit & integration tests mirroring backend folders |
| `frontend/src/api/analyzerClient.ts` | REST & SSE client for the backend API |
| `frontend/src/types/analysis.ts` | TypeScript types matching backend DTO contracts |
| `frontend/src/utils/risk.ts` | Risk formatting & UI helper logic |
| `frontend/src/components/` | Dashboard UI components and `*.test.tsx` tests |
| `docs/architecture.md` | Detailed system architecture |
| `docs/implementation-plan.md` | Original phased implementation plan |

## Common Commands

```bash
# Build both backend and frontend
make build

# Run all backend (xUnit) and frontend (Vitest) tests
make test

# Run tests individually
dotnet build PackageDependencyChecker.slnx && dotnet test PackageDependencyChecker.slnx --no-build
cd frontend && npm test -- --run && npm run build

# Start dev servers (API on 127.0.0.1:5080, Vite on localhost:5173)
make run
make status
make logs
make stop

# Package single-process release into dist/
make package
make run-packaged
```

## Key Invariants & Security Guardrails

Preserve these behaviors when modifying the platform:

1. **Contract parity:** Changes to DTOs in `backend/DepAnalyzer.Api/Models/` must stay in sync with `frontend/src/types/analysis.ts` and `backend/DepAnalyzer.Tests/ContractSerializationTests.cs`.
2. **Deterministic risk scoring:**
   - Upgrade risk (`0–100`: `Low`, `Medium`, `High`, `Critical`) is independent of CVE severity.
   - Up-to-date packages short-circuit to `0` (`Low`).
   - Upgradeable packages are clamped to `[5, 100]`.
   - Quick Win = `securityAdvisories.length > 0 && riskLevel === 'Low' && semVerJump !== 'None'`.
3. **Localhost-only binding:** Keep `DepAnalyzer.Api` bound to `http://127.0.0.1:5080` by default.
4. **Mode B local scan guardrails:** Canonicalize `repoPath`, verify directory existence, skip symlinks/reparse points and ignored directories (`node_modules`, `bin`, `obj`, `.git`, `dist`, `build`, `.next`, `coverage`), and enforce file count (`5000`), file size (`1 MB`), and per-package match (`20`) caps.
5. **Safe report exports:** Standalone HTML exports must HTML-encode all untrusted external content (advisory summaries, release notes, code snippets).
6. **Secret hygiene:** `GITHUB_TOKEN` is read from the environment only—never log, return in API responses, or include in exported reports.

## Versioning & Tagger Bot

Merges and pushes to `main` are automatically tagged and released by [`.github/workflows/semver-tag.yml`](.github/workflows/semver-tag.yml) using [`scripts/next-version.sh`](scripts/next-version.sh):

| Commit message directive | Bump | Example from `v0.1.0` |
| --- | --- | --- |
| *(none — default)* | `minor` | `v0.2.0` |
| `#major` | `major` | `v1.0.0` |
| `#minor` | `minor` | `v0.2.0` |
| `#patch` | `patch` | `v0.1.1` |

When updating versioning or CI behavior:
- Keep `scripts/next-version.sh` idempotent and dependency-free (`bash` only).
- Do not push commits back to `main` from the tagger bot (avoid branch-protection conflicts and CI loops).
- Update `CHANGELOG.md` under `[Unreleased]` for notable user-facing changes.

## Agent Checklist Before Finishing Changes

- [ ] Scope edits strictly to the requested task; do not modify unrelated dirty files in the working tree.
- [ ] Run relevant tests (`dotnet test`, `npm test -- --run`, `npm run build`, or `scripts/next-version.sh` checks).
- [ ] Update `README.md`, `CHANGELOG.md`, or `AGENTS.md` if commands, contracts, architecture, or versioning rules changed.
- [ ] Use `#patch` or `#major` intentionally in merge/commit messages when overriding the default `minor` bump.
