# PackageDependencyChecker — Issue Implementation Plan

This document translates [design.md](../design.md) and [architecture.md](./architecture.md) into a tracked, PR-sized execution plan consisting of **5 GitHub Milestones** and **14 GitHub Issues** in [`seanr89/PackageDependencyChecker`](https://github.com/seanr89/PackageDependencyChecker/issues).

---

## 1. Dependency Graph & Parallel Execution Tracks

```mermaid
flowchart LR
    I1["#1 Solution & DTOs"]
    I2["#2 NpmManifestParser"]
    I3["#3 NuGetManifestParser"]
    I4["#4 Registry Clients"]
    I5["#5 OsvAdvisoryClient"]
    I8["#8 RiskScoringEngine"]
    I6["#6 GitHubChangelogAnalyzer"]
    I9["#9 Repo Discovery & Usage Scanner"]
    I7["#7 Async Pipeline & SSE"]
    I10["#10 ReportGenerator & Export"]
    I11["#11 Frontend Scaffold & Upload/SSE"]
    I12["#12 KPIs, RiskMatrix & Table"]
    I13["#13 Detail Drawer & ExportMenu"]
    I14["#14 Static Hosting, Docs & E2E"]

    I1 --> I2
    I1 --> I3
    I1 --> I4
    I1 --> I5
    I1 --> I8
    I4 --> I6
    I2 --> I7
    I3 --> I7
    I4 --> I7
    I5 --> I7
    I6 --> I7
    I1 --> I9
    I2 --> I9
    I3 --> I9
    I6 --> I9
    I7 --> I10
    I8 --> I10
    I7 --> I11
    I9 --> I11
    I11 --> I12
    I10 --> I13
    I12 --> I13
    I13 --> I14
```

### Critical Path
`#1 → #4 → #6 → #7 → #11 → #12 → #13 → #14`

### Parallelizable Tracks
- **Wave A (immediately after #1):** `#2`, `#3`, `#4`, `#5`, and `#8` can all be developed and merged independently.
- **Wave B (after #4):** `#6` starts once registry clients expose `repositoryUrl` metadata.
- **Wave C (after #2, #3, #4, #5, #6):** `#7` (async pipeline & SSE) and `#9` (repo discovery & usage scanner) can run in parallel.
- **Wave D (after #7, #8, #9):** `#10` (report generator) and `#11` (frontend scaffold + upload/SSE) can run in parallel.
- **Wave E (sequential UI finish):** `#12 → #13 → #14`.

---

## 2. Milestones & Issue Matrix

| Issue | Phase / Milestone | Labels | Blocked By | Primary Verification Gate |
| :--- | :--- | :--- | :--- | :--- |
| [#1](https://github.com/seanr89/PackageDependencyChecker/issues/1) Scaffold .NET 10 solution, API host, unified DTOs, and configuration | Phase 1 | `backend`, `phase-1` | None | `dotnet build` + `/api/health` smoke & DTO JSON test |
| [#2](https://github.com/seanr89/PackageDependencyChecker/issues/2) Implement NpmManifestParser (lockfile v2/v3 + package.json fallback) | Phase 1 | `backend`, `testing`, `phase-1` | #1 | Parser xUnit tests (v2/v3, dedupe, fallback warning) |
| [#3](https://github.com/seanr89/PackageDependencyChecker/issues/3) Implement NuGetManifestParser (.csproj, Directory.Packages.props, packages.lock.json) | Phase 1 | `backend`, `testing`, `phase-1` | #1 | Parser xUnit tests (multi-TFM, CPM, lockfile) |
| [#4](https://github.com/seanr89/PackageDependencyChecker/issues/4) Implement NpmRegistryClient and NuGetRegistryClient with runtime compatibility resolution | Phase 2 | `backend`, `testing`, `phase-2` | #1 | Stubbed `HttpMessageHandler` tests + cache/compat |
| [#5](https://github.com/seanr89/PackageDependencyChecker/issues/5) Implement OsvAdvisoryClient with batch query and vulnerability hydration | Phase 2 | `backend`, `security`, `testing`, `phase-2` | #1 | Batch + `/vulns/{id}` dedupe & `fixedIn` tests |
| [#6](https://github.com/seanr89/PackageDependencyChecker/issues/6) Implement GitHubChangelogAnalyzer with rate-limit budget and breaking-change extraction | Phase 2 | `backend`, `testing`, `phase-2` | #4 | Token gate, cap, 403 breaker & regex extraction tests |
| [#7](https://github.com/seanr89/PackageDependencyChecker/issues/7) Implement async analysis pipeline, job runner, and SSE progress endpoints | Phase 2 | `backend`, `testing`, `phase-2` | #2, #3, #4, #5, #6 | `WebApplicationFactory` `202` → SSE → `200` test |
| [#8](https://github.com/seanr89/PackageDependencyChecker/issues/8) Implement deterministic RiskScoringEngine with score clamping and compatibility rules | Phase 3 | `backend`, `testing`, `phase-3` | #1 | Golden-path, `[5,100]` clamp & CVE-independence tests |
| [#9](https://github.com/seanr89/PackageDependencyChecker/issues/9) Implement local repo manifest discovery and LocalUsageScanner with path guardrails | Phase 3 | `backend`, `security`, `testing`, `phase-3` | #1, #2, #3, #6 | Temp-repo tests (symlink, cap, npm/NuGet matching) |
| [#10](https://github.com/seanr89/PackageDependencyChecker/issues/10) Implement ReportGenerator (Markdown, standalone HTML, JSON) and export endpoint | Phase 3 | `backend`, `testing`, `phase-3` | #7, #8 | MD/HTML/JSON, empty fields, HTML escape & endpoint tests |
| [#11](https://github.com/seanr89/PackageDependencyChecker/issues/11) Scaffold React/Vite/Tailwind frontend, API/SSE client, UploadPanel, and repo discovery UI | Phase 4 | `frontend`, `testing`, `phase-4` | #7, #9 | Vitest/RTL tests for UploadPanel, discovery & stepper |
| [#12](https://github.com/seanr89/PackageDependencyChecker/issues/12) Build dashboard KPIs, interactive RiskMatrix, WarningsBanner, and DependencyTable | Phase 4 | `frontend`, `testing`, `phase-4` | #11 | Vitest/RTL tests for RiskMatrix, Quick Wins & sorting |
| [#13](https://github.com/seanr89/PackageDependencyChecker/issues/13) Build PackageDetailDrawer and ExportMenu | Phase 4 | `frontend`, `testing`, `phase-4` | #10, #12 | Vitest/RTL tests for drawer sections & export request |
| [#14](https://github.com/seanr89/PackageDependencyChecker/issues/14) Configure single-process static hosting, documentation, and end-to-end verification | Phase 5 | `backend`, `frontend`, `testing`, `documentation`, `phase-5` | #13 | `dotnet test`, `npm test`, `npm run build` + live E2E |

---

## 3. Detailed Phase Breakdown & Milestone Definitions of Done

### Phase 1: Backend Core & Manifest Parsers
- **[#1](https://github.com/seanr89/PackageDependencyChecker/issues/1) — Scaffold .NET 10 solution, API host, unified DTOs, and configuration:** Flat root `PackageDependencyChecker.slnx`, `backend/DepAnalyzer.Api` (`net10.0`), `backend/DepAnalyzer.Tests`, `127.0.0.1` default binding, CORS for `http://localhost:5173`, camelCase/string-enum serialization, `AnalyzerOptions`, unified DTOs (`AnalysisModels`, `JobModels`, `RepoModels`, `ReportModels`), `GET /api/health`.
- **[#2](https://github.com/seanr89/PackageDependencyChecker/issues/2) — `NpmManifestParser`:** Lockfile v2/v3 `packages` map, companion `package.json` merge, `package.json`-only fallback with `LOCKFILE_MISSING` warning, `engines.node`, `(npm, name, currentVersion)` deduplication preserving shortest `dependencyChain`.
- **[#3](https://github.com/seanr89/PackageDependencyChecker/issues/3) — `NuGetManifestParser`:** Single & multi-target `.csproj` (lowest TFM baseline), optional `Directory.Packages.props` CPM resolution with `CPM_VERSION_UNRESOLVED` warning, optional `packages.lock.json` transitive chains, `runtime`/`dev`/`test` scopes.
- **Milestone DoD:** `dotnet test` passes all parser, health, and DTO serialization tests with zero external network access.

### Phase 2: External Integrations & Async Job Engine
- **[#4](https://github.com/seanr89/PackageDependencyChecker/issues/4) — `NpmRegistryClient` & `NuGetRegistryClient`:** `SemaphoreSlim(8)`, 15-min `IMemoryCache`, prerelease filtering, `latestCompatibleVersion` resolution (never penalizing unknown `targetRuntime`), `REGISTRY_LOOKUP_FAILED` warning on partial failures.
- **[#5](https://github.com/seanr89/PackageDependencyChecker/issues/5) — `OsvAdvisoryClient`:** `POST /v1/querybatch` + deduplicated `GET /v1/vulns/{id}` hydration, severity/`fixedInVersion` extraction, unique `totalCvesFixedByUpgrades` (`current < fixedIn <= latest`), `OSV_LOOKUP_FAILED` warning.
- **[#6](https://github.com/seanr89/PackageDependencyChecker/issues/6) — `GitHubChangelogAnalyzer`:** Direct `Minor`/`Major` priority, transitive lookups gated behind `GITHUB_TOKEN` (cap: 25 `Major`), circuit breaker on `403`/`X-RateLimit-Remaining: 0`, deterministic breaking-change & backticked `matchedSymbols` extraction, decorator-ready `IChangelogAnalyzer`.
- **[#7](https://github.com/seanr89/PackageDependencyChecker/issues/7) — Async Analysis Pipeline & SSE:** `Channel<T>` + `BackgroundService`, `202 Accepted` on `POST /api/analyze/upload`, SSE replay stream on `GET /api/analysis/{id}/events`, `GET /api/analysis/{id}`, 60-min sliding `IMemoryCache` retention.
- **Milestone DoD:** Stubbed client unit tests and `WebApplicationFactory` end-to-end async SSE integration test pass.

### Phase 3: Risk Scoring, Usage Scanner & Reporting
- **[#8](https://github.com/seanr89/PackageDependencyChecker/issues/8) — `RiskScoringEngine`:** Exact rule weights from `docs/architecture.md` §6.6, `None → 0 / Low` short-circuit, `[5, 100]` clamp for upgradeable packages, direct runtime incompatibility forced `Critical`, CVE non-inflation, non-empty `riskFactors`.
- **[#9](https://github.com/seanr89/PackageDependencyChecker/issues/9) — Repo Discovery & `LocalUsageScanner`:** `POST /api/repo/discover`, Mode B `manifestId` + `repoPath` execution, canonical path/symlink/ignored-dir/size/count guardrails, npm `import`/`require` & NuGet `using`/`global using` + `matchedSymbols` regexes, 20-match cap per package.
- **[#10](https://github.com/seanr89/PackageDependencyChecker/issues/10) — `ReportGenerator` & Export Endpoint:** Markdown (GFM), standalone HTML (inline CSS, `<details>`, HTML-encoded untrusted strings), and JSON exports via `POST /api/reports/export` with `minRiskLevel` filter.
- **Milestone DoD:** All backend unit & integration tests pass covering scoring boundaries, safe local repo scanning, and all 3 export formats.

### Phase 4: Frontend Dashboard
- **[#11](https://github.com/seanr89/PackageDependencyChecker/issues/11) — Frontend Scaffold, API/SSE Client, `UploadPanel` & `ProgressStepper`:** Vite + React 18+ + TS + Tailwind + Lucide + TanStack Table + Vitest/RTL, multi-file upload (including `Directory.Packages.props`), Mode B repo discovery & selection, live SSE stage progress.
- **[#12](https://github.com/seanr89/PackageDependencyChecker/issues/12) — `SummaryCards`, `RiskMatrix`, `WarningsBanner` & `DependencyTable`:** Clickable KPI cards, Quick Wins toggle (`semVerJump !== 'None'`), interactive 4×5 Risk × Security Matrix cross-filtering, TanStack Table with default sort `riskScore desc, isDirect desc`, `latestCompatibleVersion` display.
- **[#13](https://github.com/seanr89/PackageDependencyChecker/issues/13) — `PackageDetailDrawer` & `ExportMenu`:** Full slide-over inspection panel (`riskFactors`, expandable `breakingChanges`, `matchedSymbols`, CVEs, usage snippets, `dependencyChain`), `ExportMenu` with format + `minRiskLevel` filter, full `App.tsx` orchestration.
- **Milestone DoD:** `npm test -- --run` and `npm run build` pass in `frontend/`.

### Phase 5: Static Hosting, Polish & E2E Verification
- **[#14](https://github.com/seanr89/PackageDependencyChecker/issues/14) — Single-Process Static Hosting, Docs & E2E Verification:** Serve `frontend/dist` from `DepAnalyzer.Api` with SPA fallback, update `README.md`, run full test suites, and verify live Mode A & Mode B scans against `frontend/package-lock.json` and `backend/DepAnalyzer.Api/DepAnalyzer.Api.csproj` plus all 3 exports.
- **Milestone DoD:** Clean full test suite pass + verified live end-to-end run across both npm and NuGet ecosystems.

---

## 4. Recommended PR & Review Conventions
- One focused PR per GitHub issue referencing `Closes #<number>`.
- Keep PRs self-contained: include the automated tests listed in each issue before requesting review/merge.
- Never commit `GITHUB_TOKEN` or local `.env` files.
- Re-evaluate post-MVP enhancements only after Phase 5 completes: private `.npmrc`/`nuget.config` feeds, optional LLM changelog decorator, multi-`.csproj` solution-wide batch scans, and `pnpm`/`yarn` lockfile parsers.
