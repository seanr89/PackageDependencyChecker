# PackageDependencyChecker

A **local-first, zero-database web application** for analyzing `npm` and `NuGet` dependency manifests, checking public registries and security advisories, surfacing breaking-change signals from GitHub Releases, optionally scanning a local repository for direct usage, scoring upgrade risk deterministically, and exporting actionable reports.

## Key Capabilities

- **Multi-Ecosystem Support (`npm`, `NuGet`, & `Docker`):**
  - `npm`: `package-lock.json` (lockfile v2/v3) with optional `package.json`, plus a degraded `package.json`-only fallback (emitting a `LOCKFILE_MISSING` warning).
  - `NuGet`: `.csproj` (single or multi-target TFMs, evaluated against the lowest TFM) with optional `Directory.Packages.props` (Central Package Management) and `packages.lock.json`.
  - `Docker`: `Dockerfile`, `Dockerfile.*`, and `*.Dockerfile` (multi-stage `FROM` + `ARG` resolution, Docker Hub / MCR tag updates, pinned OS package OSV lookups, EOL base image checks, and hardening checks with secret value redaction).
- **Two Analysis Modes:**
  - **Mode A (Manifest Upload):** Upload manifest files directly in the browser for registry, advisory, and changelog analysis.
  - **Mode B (Local Repo Discovery & Usage Scan):** Point the analyzer at a local repository path to discover manifests (`POST /api/repo/discover`) and scan source files for direct imports/`using` statements and matched breaking-change symbols.
- **Async Pipeline with Live SSE Progress:** Analysis jobs run in the background (`202 Accepted`) and stream stage progress (`parsing → registries → advisories → changelogs → usage → scoring → completed`) over Server-Sent Events.
- **Deterministic Risk Scoring:** Computes `0–100` upgrade risk scores (`Critical`, `High`, `Medium`, `Low`) independent of CVE severity, short-circuiting up-to-date packages to `0` (`Low`), clamping upgradeable packages to `[5, 100]`, and flagging Quick Wins (`securityAdvisories.length > 0 && riskLevel === 'Low' && semVerJump !== 'None'`).
- **Interactive Dashboard:** React + TypeScript + Vite + Tailwind CSS UI featuring summary KPI cards, a clickable 4×5 **RiskMatrix** (Upgrade Risk × Security Impact) with cross-filtering, a sortable/searchable TanStack Table, a package detail drawer, and collapsible non-fatal warnings.
- **Report Export:** Export filtered or full results as **Markdown (`.md`)**, **standalone HTML (`.html`)**, or **JSON (`.json`)**.

## Prerequisites

- **.NET 10 SDK** (`net10.0`)
- **Node.js 20+** (with `npm`)
- **Optional `GITHUB_TOKEN` environment variable:** Increases GitHub API rate limits (from 60 to 5,000 req/hr) and unlocks capped transitive `Major`-jump changelog lookups (default cap: `25`). Without it, direct `Minor`/`Major` releases are still analyzed and skipped transitive lookups emit a `GITHUB_TRANSITIVE_SKIPPED` warning.

## Quick Start with Make

A root `Makefile` wraps building, packaging, running, and stopping the services locally:

```bash
make help          # List all available targets
make build         # Build backend (.NET) and frontend (Vite)
make package       # Publish self-contained backend + SPA bundle to dist/
make run           # Start backend API (5080) and frontend dev server (5173) together
make run-packaged  # Start the packaged single-process app on http://127.0.0.1:5080
make status        # Check running service status and PIDs
make logs          # View recent logs from .run/
make stop          # Stop all locally running services
```

## Running in Development Mode

Run the API and Vite dev server in separate terminals:

```bash
# Terminal 1 — Backend API (http://127.0.0.1:5080)
dotnet run --project backend/DepAnalyzer.Api
```

```bash
# Terminal 2 — Frontend Dev Server (http://localhost:5173)
cd frontend
npm ci
npm run dev
```

Vite proxies `/api` requests to `http://127.0.0.1:5080`, and the API enables CORS for `http://localhost:5173` (configurable via `Analyzer:AllowedCorsOrigins`).

## Running in Production (Single-Process Mode)

Build the frontend bundle first, then start `DepAnalyzer.Api`. When `frontend/dist/index.html` (or `wwwroot/index.html`) exists, the API serves the built SPA directly with client-side fallback routing while keeping `/api/*` isolated:

```bash
cd frontend
npm ci
npm run build
cd ..

dotnet run --project backend/DepAnalyzer.Api
```

Open **http://127.0.0.1:5080** in your browser.

To serve a custom built directory, set `Analyzer:FrontendDistPath` in `appsettings.json` or via environment variable (`Analyzer__FrontendDistPath=/path/to/dist`).

Optionally pass a GitHub token for higher changelog rate limits and transitive lookups:

```bash
GITHUB_TOKEN=ghp_your_token_here dotnet run --project backend/DepAnalyzer.Api
```

## Running Tests

```bash
# Backend unit & integration tests (xUnit)
dotnet build PackageDependencyChecker.slnx
dotnet test PackageDependencyChecker.slnx --no-build

# Frontend unit tests & production build (Vitest + TypeScript + Vite)
cd frontend
npm test -- --run
npm run build
```

## Security Notes

- **Localhost-only binding:** `DepAnalyzer.Api` binds to `http://127.0.0.1:5080` by default (never `0.0.0.0` unless explicitly overridden).
- **Public registries only (v1):** Queries `registry.npmjs.org`, `api.nuget.org`, `api.osv.dev`, and `api.github.com`. Private registries/feeds are out of scope in v1.
- **Mode B local scan guardrails:** Canonicalizes `repoPath`, verifies directory existence, skips symlinks/reparse points and ignored build/VCS directories (`node_modules`, `bin`, `obj`, `.git`, `dist`, `build`, `.next`, `coverage`), and enforces file count (`5000`), file size (`1 MB`), and per-package match (`20`) caps.
- **Safe exports:** Standalone HTML reports HTML-encode all untrusted external content (advisory summaries, release notes, and code snippets).
- **Credential handling:** `GITHUB_TOKEN` is read from the environment only and is never logged or returned in API responses or reports.

## Versioning & Changelog

Changes are tracked in [CHANGELOG.md](CHANGELOG.md). Merges and pushes to `main` automatically create the next semantic version tag and GitHub Release via [`.github/workflows/semver-tag.yml`](.github/workflows/semver-tag.yml) using [`scripts/next-version.sh`](scripts/next-version.sh):

| Commit message directive | Bump | Example from `v0.1.0` |
| --- | --- | --- |
| *(none — default)* | `minor` | `v0.2.0` |
| `#major` | `major` | `v1.0.0` |
| `#minor` | `minor` | `v0.2.0` |
| `#patch` | `patch` | `v0.1.1` |

Directives are case-insensitive and can appear anywhere in the commit message (e.g., `fix: handle empty lockfile #patch`). If multiple directives appear, precedence is `#major` > `#minor` > `#patch`. See [`.github/README.md`](.github/README.md) for workflow details.

## Architecture, Docs & Agent Guidance

- [Agent & Contributor Guide (`AGENTS.md`)](AGENTS.md)
- [Tagger Bot & Workflows (`.github/README.md`)](.github/README.md)
- [System Architecture](docs/architecture.md)
- [Implementation Plan](docs/implementation-plan.md)

- [System Architecture](docs/architecture.md)
- [Implementation Plan](docs/implementation-plan.md)
