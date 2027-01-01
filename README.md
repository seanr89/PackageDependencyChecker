# PackageDependencyChecker

A **local-first, zero-database web application** for analyzing `npm`, `NuGet`, and `Docker` dependency manifests, checking public registries and security advisories, surfacing breaking-change signals from GitHub Releases, optionally scanning a local repository for direct usage, scoring upgrade risk deterministically, and exporting actionable reports.

[![DepCheck Dashboard Overview — summary KPI cards, KEV/EPSS pills, interactive RiskMatrix, and compacted dependency table](docs/images/01-hero-dashboard.png)](docs/images/01-hero-dashboard.png)

## Key Capabilities

- **Multi-Ecosystem Support (`npm`, `NuGet`, & `Docker`):**
  - `npm`: `package-lock.json` (lockfile v2/v3) with optional `package.json`, plus a degraded `package.json`-only fallback (emitting a `LOCKFILE_MISSING` warning).
  - `NuGet`: `.csproj` (single or multi-target TFMs, evaluated against the lowest TFM) with optional `Directory.Packages.props` (Central Package Management) and `packages.lock.json`.
  - `Docker`: `Dockerfile`, `Dockerfile.*`, and `*.Dockerfile` (multi-stage `FROM` + `ARG` resolution, Docker Hub / MCR tag updates, pinned OS package OSV lookups, EOL base image checks, and hardening checks with secret value redaction).
- **Two Analysis Modes** ([screenshot](#upload--local-repository-discovery)):
  - **Mode A (Manifest Upload):** Upload manifest files directly in the browser for registry, advisory, and changelog analysis.
  - **Mode B (Local Repo Discovery & Usage Scan):** Point the analyzer at a local repository path to discover manifests (`POST /api/repo/discover`) and scan source files for direct imports/`using` statements and matched breaking-change symbols.
- **Async Pipeline with Live SSE Progress** ([screenshot](#live-pipeline-progress)): Analysis jobs run in the background (`202 Accepted`) and stream stage progress (`parsing → registries → advisories → changelogs → usage → scoring → completed`) over Server-Sent Events.
- **Deterministic Risk Scoring:** Computes `0–100` upgrade risk scores (`Critical`, `High`, `Medium`, `Low`) independent of CVE severity and exploitability signals, short-circuiting up-to-date packages to `0` (`Low`), clamping upgradeable packages to `[5, 100]`, and flagging Quick Wins (`securityAdvisories.length > 0 && riskLevel === 'Low' && semVerJump !== 'None'`).
- **Exploitability & Package Health Signals:** Enriches OSV advisories with **CISA KEV** (actively exploited CVEs) and **FIRST EPSS** (30-day exploitation probability and percentile) alongside package deprecation notices, staleness detection, GitHub archive status, and **OpenSSF Scorecard** ratings — cached locally with graceful non-fatal warnings if feeds are unreachable.
- **Interactive Dashboard** ([RiskMatrix](#risk-matrix-cross-filtering--quick-wins), [detail drawer](#package-detail-drawer)): React + TypeScript + Vite + Tailwind CSS UI featuring summary KPI cards (with KEV and Peak EPSS pills), a clickable 4×5 **RiskMatrix** (Upgrade Risk × Security Impact) with cross-filtering, a compact 7-column sortable/searchable TanStack Table (with nested health, breaking-change, and usage badges plus an `EPSS` tooltip), a package detail drawer, and collapsible non-fatal warnings.
- **Manifest Diff Preview, Post-Update Verification & Rollback** ([screenshot](#manifest-diff-preview--post-update-verification)): Preview exact line-numbered unified diffs before applying single or bulk Mode B updates, opt into strictly allowlisted post-update lockfile sync (`npm install --package-lock-only` / `npm install`, `dotnet restore`), build, and test execution with captured stdout/stderr and automatic lockfile re-scoring, and revert modified manifests and companion lockfiles with one click if verification fails.
- **Report Export** ([screenshot](#report-export)): Export filtered or full results as **Markdown (`.md`)**, **standalone HTML (`.html`)**, or **JSON (`.json`)**.

## Screenshots

Jump to: [Upload & Discovery](#upload--local-repository-discovery) · [Live Progress](#live-pipeline-progress) · [RiskMatrix & Quick Wins](#risk-matrix-cross-filtering--quick-wins) · [Package Detail Drawer](#package-detail-drawer) · [Manifest Diff Preview & Verification](#manifest-diff-preview--post-update-verification) · [Report Export](#report-export) · [How It Works](#built-in-methodology-guide)

### Upload & Local Repository Discovery
Upload manifests directly in the browser or point DepCheck at a local repository to discover `npm`, `NuGet`, and `Docker` projects automatically.

[![Upload panel showing Mode A drag-and-drop and Mode B discovered npm, NuGet, and Docker manifests](docs/images/02-upload-and-discovery.png)](docs/images/02-upload-and-discovery.png)

### Live Pipeline Progress
Track each background stage (`parsing → registries → advisories → changelogs → usage → scoring → completed`) in real time over Server-Sent Events.

[![Progress stepper mid-run during the changelogs analysis stage at 64 percent](docs/images/03-live-progress.png)](docs/images/03-live-progress.png)

### Risk Matrix Cross-Filtering & Quick Wins
Click any cell in the 4×5 **Upgrade Risk × Security Impact Matrix** to isolate high-value Quick Wins—packages with low upgrade risk that resolve known security advisories.

[![RiskMatrix with the Low risk and High CVE cell selected, filtering the compact dependency table to three Quick Win packages with EPSS scores and Scorecard badges](docs/images/04-risk-matrix-filtering.png)](docs/images/04-risk-matrix-filtering.png)

### Package Detail Drawer
Inspect deterministic risk-factor explanations, package health and OpenSSF Scorecard ratings, breaking-change release notes with matched local symbols, security advisories with CISA KEV and FIRST EPSS details, and one-click update commands.

[![Package detail drawer open for express showing CISA KEV badge, OpenSSF Scorecard, breaking changes, matched symbols, and security advisories with EPSS probability](docs/images/05-package-detail-drawer.png)](docs/images/05-package-detail-drawer.png)

### Manifest Diff Preview & Post-Update Verification
Review exact line-numbered manifest changes before applying single or bulk updates, opt into lockfile sync (`npm install --package-lock-only` / `npm install`, `dotnet restore`) and build/test checks with captured logs, and revert modified files in one click if verification fails.

[![Manifest diff preview modal showing package.json line-numbered additions and removals alongside opt-in lockfile sync, npm sync mode radios, and run tests verification controls](docs/images/08-update-diff-preview.png)](docs/images/08-update-diff-preview.png)

### Report Export
Export full or risk-filtered findings as Markdown (`.md`), standalone HTML (`.html`), or JSON (`.json`) directly from the dashboard header.

[![Export dropdown menu displaying minimum risk level selector and Markdown, Standalone HTML, and JSON download options](docs/images/06-export-menu.png)](docs/images/06-export-menu.png)

### Built-In Methodology Guide
Review how registries, advisories, CISA KEV, FIRST EPSS, OpenSSF Scorecard, release notes, and risk scores work directly inside the app via the **How it works** view.

[![How it works guide page showing the five-step scan workflow, risk levels, score breakdown, and exploitability and supply-chain signal explanations](docs/images/07-how-it-works.png)](docs/images/07-how-it-works.png)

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

Directives are case-insensitive and can appear anywhere in the commit message (e.g., `fix: handle empty lockfile #patch`). If multiple directives appear, precedence is `#major` > `#minor` > `#patch`. See [`.github/WORKFLOWS.md`](.github/WORKFLOWS.md) for workflow details.

## Architecture, Docs & Agent Guidance

- [Agent & Contributor Guide (`AGENTS.md`)](AGENTS.md)
- [Tagger Bot & Workflows (`.github/WORKFLOWS.md`)](.github/WORKFLOWS.md)
- [System Architecture](docs/architecture.md)
- [Implementation Plan](docs/implementation-plan.md)
