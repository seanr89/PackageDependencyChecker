# PackageDependencyChecker — System Architecture

This document defines the finalized architecture for **PackageDependencyChecker** (also titled *Dependency Upgrade Risk Analyzer* in [design.md](../design.md)), incorporating all design decisions confirmed during architecture review.

---

## 1. Overview & Key Architectural Decisions

PackageDependencyChecker is a **local-first, zero-database web application** that analyzes Node.js (`npm`) and .NET (`NuGet`) dependency manifests, queries public registries and vulnerability databases, extracts breaking-change signals from GitHub Releases, optionally scans a local repository for direct usage of affected packages, scores upgrade risk deterministically (`Critical`, `High`, `Medium`, `Low`), visualizes findings in an interactive React dashboard, and exports actionable reports.

### Architectural Decision Records (Deltas from `design.md`)

| # | Area | Decision | Rationale |
| :- | :--- | :--- | :--- |
| ADR-01 | **Form Factor & Runtime** | Local-first web app built on **.NET 10 (`net10.0`)** Minimal API + React 18+/TypeScript/Vite/Tailwind CSS. Bound to `127.0.0.1` by default. | Matches installed .NET 10 LTS SDK (no .NET 8 runtime required) and updates `README.md` away from "desktop based application". |
| ADR-02 | **Repository Layout** | Flat repository root (`PackageDependencyChecker.slnx`, `backend/`, `frontend/`, `docs/`) instead of a nested `dep-risk-analyzer/` folder. | Keeps the repo idiomatic and supports single-command local builds and static hosting. |
| ADR-03 | **Dev vs. Prod Hosting** | Vite dev server (`http://localhost:5173`) with CORS in development; `DepAnalyzer.Api` serves built `frontend/dist` statically in production. | Smooth frontend HMR in dev, single-process local experience in production. |
| ADR-04 | **Manifest Scope** | Single ecosystem (`npm` or `nuget`) per analysis. Extend v1 to accept optional **`Directory.Packages.props`** (.NET CPM) and a degraded **`package.json`-only** fallback (with warning). | Covers real-world .NET CPM repos and quick `package.json`-only checks without silently dropping dependencies. |
| ADR-05 | **Async Execution & SSE** | `POST /api/analyze/upload` returns `202 Accepted` with `analysisId` and queues an in-memory background job (`Channel<T>` + `IMemoryCache`). Progress streams via SSE (`GET /api/analysis/{id}/events`). | Large lockfiles (300–1,000+ packages) can take 20–60+ seconds; async jobs prevent HTTP timeouts and provide live stage feedback with zero external queue/DB. |
| ADR-06 | **Public Registries & Graceful Degradation** | Public registries only in v1 (`registry.npmjs.org`, `api.nuget.org`, `api.osv.dev`, GitHub Releases with optional `GITHUB_TOKEN`). Defer private feeds and LLM summarization. Add `warnings: AnalysisWarning[]`. | Avoids credential-management complexity in MVP while ensuring partial upstream failures degrade cleanly instead of failing the whole scan. |
| ADR-07 | **Mode B (`repoPath`) & Safety** | Support both upload + optional `repoPath` and `repoPath`-only manifest discovery (`POST /api/repo/discover`). Enforce localhost binding, canonical path checks, symlink skipping, ignored directories, and file size/count caps. | Streamlines local repo scanning while preventing path-traversal, symlink escapes, or runaway filesystem walks. |
| ADR-08 | **Package Identity & Multi-Target `.csproj`** | Key results by `(ecosystem, name, currentVersion)` (merging duplicate paths into the shortest `dependencyChain`). Scope v1 to one selected `.csproj` per scan. Evaluate multi-target `.csproj` compatibility against the **lowest** TFM. | Accurately represents multiple resolved transitive versions in npm lockfiles while guaranteeing a package supports all target frameworks in a project. |
| ADR-09 | **`latestCompatibleVersion` Semantics** | Anchor `semVerJump` and risk scoring on `currentVersion → latestVersion`. Compute `latestCompatibleVersion` as the highest compatible non-prerelease version (unless current is prerelease). Skip incompatibility penalty and set `latestCompatibleVersion = latestVersion` when `targetRuntime` is unknown. | Separates "what is latest" from "what is safe to jump to on my runtime" without penalizing missing metadata. |
| ADR-10 | **OSV Hydration & Quick Wins** | Follow `POST /v1/querybatch` by deduplicating unique vuln IDs and hydrating via `GET /v1/vulns/{id}` (cached + `SemaphoreSlim(8)`). Count deduplicated CVEs in `totalCvesFixedByUpgrades` only when `currentVersion < fixedInVersion <= latestVersion`. Define Quick Wins as `securityAdvisories.length > 0 && riskLevel === 'Low' && semVerJump !== 'None'`. | `/v1/querybatch` returns only `{ id, modified }` stubs; hydration supplies severity, summary, and fix versions. Requiring `semVerJump !== 'None'` prevents unpatched latest packages from appearing as Quick Wins. |
| ADR-11 | **GitHub Changelog Budget** | Always fetch direct `Minor`/`Major` releases first. Fetch transitive changelogs only when `GITHUB_TOKEN` is set, capped at top 25 `Major`-jump transitive packages (configurable). Short-circuit gracefully with `AnalysisWarning` on `403` / `X-RateLimit-Remaining: 0`. | Preserves the 60 req/hr unauthenticated GitHub limit for the packages users care most about. |
| ADR-12 | **Score Clamping & NuGet Usage** | Short-circuit `semVerJump == None` to `score = 0` (`Low`); clamp upgradeable package scores to `[5, 100]`. Match NuGet usage via `using` / `global using` namespace prefixes derived from package ID segments plus word-boundary `matchedSymbols` hits (cap: 20 locations/package). | Guarantees numeric scores stay within `0–100` and improves C# usage recall without a full Roslyn compiler pass. |
| ADR-13 | **Interactive `RiskMatrix.tsx`** | Include `RiskMatrix.tsx` as a clickable **Upgrade Risk × Security Impact** matrix that highlights Quick Wins and cross-filters `DependencyTable`. Use `@tanstack/react-table`, Tailwind CSS, and Lucide Icons. | Resolves the `RiskMatrix.tsx` gap in `design.md` and makes high-value, low-risk CVE fixes immediately actionable. |

---

## 2. Repository Layout

```text
PackageDependencyChecker/
├── PackageDependencyChecker.slnx
├── README.md
├── design.md                          # Original input design specification
├── docs/
│   ├── architecture.md                # This document
│   └── implementation-plan.md         # Phased plan & GitHub issue map
├── backend/
│   ├── DepAnalyzer.Api/
│   │   ├── Program.cs                 # DI, CORS, localhost binding, static dist hosting
│   │   ├── appsettings.json           # AnalyzerOptions (concurrency, TTLs, caps)
│   │   ├── Configuration/
│   │   │   └── AnalyzerOptions.cs
│   │   ├── Endpoints/
│   │   │   ├── AnalysisEndpoints.cs   # /api/analyze/upload, /api/analysis/{id}, /events
│   │   │   ├── RepoEndpoints.cs       # /api/repo/discover
│   │   │   └── ReportEndpoints.cs     # /api/reports/export
│   │   ├── Models/
│   │   │   ├── AnalysisModels.cs      # Core unified DTOs & AnalysisWarning
│   │   │   ├── JobModels.cs           # AnalysisJobAccepted, AnalysisProgressEvent
│   │   │   ├── RepoModels.cs          # DiscoveredManifest, RepoDiscoveryResponse
│   │   │   └── ReportModels.cs        # ReportExportRequest
│   │   └── Services/
│   │       ├── Jobs/
│   │       │   ├── IAnalysisJobStore.cs
│   │       │   ├── AnalysisJobStore.cs
│   │       │   └── AnalysisJobRunner.cs
│   │       ├── Parsers/
│   │       │   ├── IManifestParser.cs
│   │       │   ├── NpmManifestParser.cs
│   │       │   └── NuGetManifestParser.cs
│   │       ├── Registries/
│   │       │   ├── IRegistryClient.cs
│   │       │   ├── NpmRegistryClient.cs
│   │       │   └── NuGetRegistryClient.cs
│   │       ├── Advisories/
│   │       │   ├── IAdvisoryClient.cs
│   │       │   └── OsvAdvisoryClient.cs
│   │       ├── Changelogs/
│   │       │   ├── IChangelogAnalyzer.cs
│   │       │   └── GitHubChangelogAnalyzer.cs
│   │       ├── RepoScanner/
│   │       │   ├── IRepoDiscoveryService.cs
│   │       │   ├── RepoDiscoveryService.cs
│   │       │   ├── IUsageScanner.cs
│   │       │   └── LocalUsageScanner.cs
│   │       ├── Scoring/
│   │       │   ├── IRiskScoringEngine.cs
│   │       │   └── RiskScoringEngine.cs
│   │       └── Reporting/
│   │           ├── IReportGenerator.cs
│   │           └── ReportGenerator.cs
│   └── DepAnalyzer.Tests/
│       ├── Parsers/
│       ├── Registries/
│       ├── Advisories/
│       ├── Changelogs/
│       ├── RepoScanner/
│       ├── Scoring/
│       ├── Reporting/
│       └── Integration/
└── frontend/
    ├── package.json
    ├── tsconfig.json
    ├── vite.config.ts
    ├── tailwind.config.js
    └── src/
        ├── api/
        │   └── analyzerClient.ts
        ├── types/
        │   └── analysis.ts
        ├── components/
        │   ├── UploadPanel.tsx
        │   ├── ProgressStepper.tsx
        │   ├── WarningsBanner.tsx
        │   ├── SummaryCards.tsx
        │   ├── RiskMatrix.tsx
        │   ├── DependencyTable.tsx
        │   ├── PackageDetailDrawer.tsx
        │   └── ExportMenu.tsx
        ├── App.tsx
        └── main.tsx
```

---

## 3. High-Level System Architecture

```mermaid
flowchart TD
    subgraph Client["React + TypeScript Dashboard (Vite / Tailwind / TanStack Table)"]
        UI["UploadPanel / Repo Discovery / Dashboard / RiskMatrix / DetailDrawer"]
    end

    subgraph Api["DepAnalyzer.Api (.NET 10 Minimal API — 127.0.0.1)"]
        EP["Endpoints: /health, /repo/discover, /analyze/upload, /analysis/{id}, /events, /reports/export"]
        RUNNER["AnalysisJobRunner (Channel + BackgroundService)"]
        CACHE[("IMemoryCache (15m pkg TTL / 60m job TTL)")]
        PARSERS["Manifest Parsers (npm & NuGet + CPM)"]
        REG["Registry Clients (SemaphoreSlim 8)"]
        OSV["OsvAdvisoryClient (querybatch + /vulns/{id})"]
        GH["GitHubChangelogAnalyzer (Budget & Token-Gated)"]
        SCAN["RepoDiscovery & LocalUsageScanner (Safe Path Walk)"]
        SCORE["RiskScoringEngine (Deterministic [5,100])"]
        REP["ReportGenerator (MD / HTML / JSON)"]
    end

    subgraph External["Public Upstream Services"]
        NPM["registry.npmjs.org"]
        NUGET["api.nuget.org"]
        OSVAPI["api.osv.dev"]
        GHAPI["api.github.com (optional GITHUB_TOKEN)"]
    end

    FS[("Local Filesystem (Mode B repoPath)")]

    UI -->|HTTP / Multipart / SSE| EP
    EP -->|Enqueue Job| RUNNER
    EP <-->|Read Results & Replay Events| CACHE
    EP -->|Discover| SCAN
    EP -->|Export| REP
    RUNNER --> PARSERS
    RUNNER --> REG
    RUNNER --> OSV
    RUNNER --> GH
    RUNNER --> SCAN
    RUNNER --> SCORE
    RUNNER -->|Store Progress & Result| CACHE
    REG <--> CACHE
    REG --> NPM
    REG --> NUGET
    OSV <--> CACHE
    OSV --> OSVAPI
    GH <--> CACHE
    GH --> GHAPI
    SCAN -->|Read-Only Guardrailed Scan| FS
```

### Asynchronous Scan Lifecycle

```mermaid
sequenceDiagram
    actor User
    participant FE as React Frontend
    participant API as Minimal API
    participant Q as AnalysisJobRunner
    participant UP as Registries / OSV / GitHub
    participant FS as Local Repo (Optional)

    User->>FE: Upload manifests (and/or select discovered repoPath)
    FE->>API: POST /api/analyze/upload
    API->>Q: Enqueue AnalysisJob
    API-->>FE: 202 Accepted { analysisId, status: "queued" }
    FE->>API: GET /api/analysis/{id}/events (SSE)
    loop Pipeline Stages
        Q->>UP: parsing → registries → advisories → changelogs
        opt repoPath provided
            Q->>FS: usage (direct Major / breaking packages)
        end
        Q->>Q: scoring → completed
        Q-->>API: Publish AnalysisProgressEvent
        API-->>FE: SSE event: progress
    end
    FE->>API: GET /api/analysis/{id}
    API-->>FE: 200 OK AnalysisResponse
    User->>FE: Export Markdown / HTML / JSON
    FE->>API: POST /api/reports/export
    API-->>FE: Downloadable File Stream
```

---

## 4. Unified Data Contracts

All JSON payloads serialize with **camelCase** property names and **string** enum representations (`JsonStringEnumConverter`).

### Core TypeScript Contract (`frontend/src/types/analysis.ts`)

```typescript
export type Ecosystem = 'npm' | 'nuget';
export type DependencyScope = 'runtime' | 'dev' | 'test';
export type RiskLevel = 'Critical' | 'High' | 'Medium' | 'Low';
export type AdvisorySeverity = 'Critical' | 'High' | 'Medium' | 'Low' | 'Unknown';
export type SemVerJump = 'None' | 'Patch' | 'Minor' | 'Major' | 'Prerelease';

export type AnalysisStage =
  | 'queued'
  | 'parsing'
  | 'registries'
  | 'advisories'
  | 'changelogs'
  | 'usage'
  | 'scoring'
  | 'completed'
  | 'failed';

export type WarningCode =
  | 'LOCKFILE_MISSING'
  | 'CPM_VERSION_UNRESOLVED'
  | 'REGISTRY_LOOKUP_FAILED'
  | 'OSV_LOOKUP_FAILED'
  | 'GITHUB_RATE_LIMITED'
  | 'GITHUB_TRANSITIVE_SKIPPED'
  | 'USAGE_SCAN_SKIPPED'
  | 'USAGE_SCAN_TRUNCATED'
  | 'INVALID_MANIFEST_PART';

export interface AnalysisWarning {
  code: WarningCode;
  stage: AnalysisStage;
  message: string;
  packageName?: string;
}

export interface AnalysisJobAccepted {
  analysisId: string;
  status: AnalysisStage;
  eventsUrl: string;
  resultUrl: string;
}

export interface AnalysisProgressEvent {
  analysisId: string;
  stage: AnalysisStage;
  percent: number; // 0 - 100
  completedItems: number;
  totalItems: number;
  message: string;
  timestampUtc: string;
  errorMessage?: string;
}

export interface DiscoveredManifest {
  id: string;
  ecosystem: Ecosystem;
  displayName: string;
  primaryFile: string;        // relative to repoPath
  supportingFiles: string[];  // e.g., package.json, Directory.Packages.props, packages.lock.json
  hasLockfile: boolean;
}

export interface RepoDiscoveryResponse {
  repoPath: string;
  manifests: DiscoveredManifest[];
  warnings: string[];
}

export interface AnalysisResponse {
  analysisId: string;
  generatedAtUtc: string;
  ecosystem: Ecosystem;
  projectName: string;
  targetRuntime?: string; // e.g., "net8.0" (lowest TFM) or "node >=20"
  summary: AnalysisSummary;
  packages: PackageAnalysisResult[];
  warnings: AnalysisWarning[];
}

export interface AnalysisSummary {
  totalPackages: number;
  upgradeablePackages: number;
  riskCounts: Record<RiskLevel, number>;
  totalCvesFixedByUpgrades: number; // Deduplicated advisory IDs where current < fixedIn <= latest
}

export interface PackageAnalysisResult {
  id: string; // Canonical key: "${ecosystem}:${name.toLowerCase()}@${currentVersion}"
  name: string;
  ecosystem: Ecosystem;
  currentVersion: string;
  latestVersion: string;
  latestCompatibleVersion?: string; // Highest compatible version; equals latestVersion when targetRuntime unknown
  semVerJump: SemVerJump;
  isDirect: boolean;
  scope: DependencyScope;
  dependencyChain: string[]; // Shortest path when multiple chains exist for same name@version
  riskLevel: RiskLevel;
  riskScore: number; // 0 for SemVerJump.None; [5, 100] clamped for upgradeable packages
  riskFactors: string[];
  securityAdvisories: SecurityAdvisory[];
  breakingChanges: BreakingChangeItem[];
  usageLocations: UsageLocation[];
  repositoryUrl?: string;
  releaseNotesUrl?: string;
}

export interface SecurityAdvisory {
  id: string;
  severity: AdvisorySeverity;
  summary: string;
  fixedInVersion?: string;
  referenceUrl?: string;
}

export interface BreakingChangeItem {
  version: string;
  title: string;
  description: string;
  matchedSymbols: string[];
  sourceUrl?: string;
}

export interface UsageLocation {
  filePath: string; // Relative to repoPath
  lineNumber: number;
  snippet: string;
}

export interface ReportExportRequest {
  analysisId: string;
  format: 'markdown' | 'html' | 'json';
  minRiskLevel?: RiskLevel;
}
```

### C# Mapping Conventions
- C# records live in `backend/DepAnalyzer.Api/Models/` (`AnalysisModels.cs`, `JobModels.cs`, `RepoModels.cs`, `ReportModels.cs`).
- Package deduplication key: `PackageKey = (Ecosystem, Name.ToLowerInvariant(), CurrentVersion)` serialized as `id` (`"{ecosystem}:{name.ToLowerInvariant()}@{currentVersion}"`).
- Multi-word enum values serialize as exact PascalCase strings matching the TypeScript union types (`Critical`, `High`, `Medium`, `Low`, `None`, `Patch`, `Minor`, `Major`, `Prerelease`, etc.); stage names serialize as lowercase strings (`queued`, `parsing`, ...).

---

## 5. REST & SSE API Specification

| Method | Route | Request | Responses |
| :--- | :--- | :--- | :--- |
| `GET` | `/api/health` | — | `200 OK` `{ "status": "ok" }` |
| `POST` | `/api/repo/discover` | JSON `{ "repoPath": string }` | `200 OK` `RepoDiscoveryResponse` · `400 Bad Request` (invalid/missing/non-directory path) |
| `POST` | `/api/analyze/upload` | `multipart/form-data` with manifest file(s) **or** `manifestId` + `repoPath`, plus optional `repoPath` for usage scanning | `202 Accepted` `AnalysisJobAccepted` · `400 Bad Request` (no manifests, mixed ecosystems, invalid file types, unsafe `repoPath`) |
| `GET` | `/api/analysis/{id}/events` | — | `200 OK` `text/event-stream` emitting `event: progress` with `AnalysisProgressEvent` JSON (replays history & terminates on `completed`/`failed`) · `404 Not Found` |
| `GET` | `/api/analysis/{id}` | — | `200 OK` `AnalysisResponse` · `202 Accepted` (still running, returns latest `AnalysisProgressEvent`) · `404 Not Found` (expired or unknown) · `500` (job failed, includes error detail) |
| `POST` | `/api/reports/export` | JSON `ReportExportRequest` | `200 OK` file stream (`text/markdown`, `text/html`, or `application/json`) with `Content-Disposition: attachment` · `404 Not Found` · `400 Bad Request` |

### Error Envelope
All `4xx`/`5xx` JSON errors use RFC 9457 `ProblemDetails` (`Results.Problem(...)`).

---

## 6. Backend Subsystem Architecture

### 6.1 Manifest Parsers (`IManifestParser`)

1. **`NpmManifestParser`**:
   - Primary input: `package-lock.json` (`lockfileVersion` `2` or `3`, reading the `packages` map).
   - Optional companion: `package.json` (used to confirm direct `dependencies` → `runtime`, `devDependencies` → `dev`, and `engines.node`). When omitted, infer direct lists from `packages[""]` inside the lockfile.
   - **Degraded fallback (`package.json`-only):** If no `package-lock.json` is supplied, parse direct dependencies only, normalize semver ranges (`^`, `~`, `>=`, exact) to a concrete current version estimate, and emit `AnalysisWarning(Code = "LOCKFILE_MISSING")`.
   - **Deduplication:** Key packages by `(npm, name.ToLowerInvariant(), currentVersion)`. If the same `name@version` appears in multiple nested `node_modules` paths, merge them into a single row preserving `isDirect` if any occurrence is direct, elevating `scope` (`runtime` beats `dev`/`test`), and keeping the **shortest** `dependencyChain`.
2. **`NuGetManifestParser`**:
   - Primary input: Single `.csproj` parsed via `XDocument`.
   - Extract `<TargetFramework>` or `<TargetFrameworks>`. When multiple TFMs exist (e.g., `net8.0;net10.0`), parse and select the **lowest** target framework as the compatibility baseline (and preserve the full list in display metadata).
   - Optional companion: **`Directory.Packages.props`** for Central Package Management (`<PackageVersion Include="..." Version="..." />`). Used whenever a `<PackageReference>` omits `Version`. Any package still missing a version emits `AnalysisWarning(Code = "CPM_VERSION_UNRESOLVED")` and is skipped gracefully rather than crashing.
   - Optional companion: **`packages.lock.json`** to resolve transitive dependencies and construct `dependencyChain` paths.
   - Scope classification: `PrivateAssets="all"` or test package prefixes (`xunit`, `NUnit`, `MSTest`, `Moq`, `coverlet`, `Microsoft.NET.Test.Sdk`) → `test`/`dev`; otherwise `runtime`.

### 6.2 Registry Clients (`IRegistryClient`)

- Shared guardrails: `HttpClientFactory` named clients, `SemaphoreSlim(8)` (configurable via `AnalyzerOptions.MaxConcurrentRequests`), `IMemoryCache` with 15-minute TTL per package.
- **`NpmRegistryClient`**:
  - Fetches `https://registry.npmjs.org/{encodedName}` (abbreviated metadata header `Accept: application/vnd.npm.install-v1+json`, falling back to full metadata only when `repository.url` is missing).
  - Resolves `dist-tags.latest` (filtering prereleases unless `currentVersion` is prerelease).
  - Computes `latestCompatibleVersion`: highest non-prerelease version whose `engines.node` range satisfies `targetRuntime` (if known). If `targetRuntime` is unknown/absent, `latestCompatibleVersion = latestVersion`.
- **`NuGetRegistryClient`**:
  - Queries NuGet v3 Flat Container (`https://api.nuget.org/v3-flatcontainer/{id-lower}/index.json`) for the version list and Registration Index (`https://api.nuget.org/v3/registration5-gz-semver2/{id-lower}/index.json`, handling paged catalogs) for dependency groups, target framework compatibility, and repository URL.
  - Evaluates compatibility against the lowest TFM of the `.csproj`. If no TFM is present, `latestCompatibleVersion = latestVersion`.
- Partial failures emit `AnalysisWarning(Code = "REGISTRY_LOOKUP_FAILED", PackageName = ...)` and leave the affected package unscored/current rather than aborting the scan.

### 6.3 Security Advisories (`IAdvisoryClient` — `OsvAdvisoryClient`)

1. Sends all parsed packages in chunked/single `POST https://api.osv.dev/v1/querybatch` requests (`ecosystem: "npm"` or `"NuGet"`).
2. Because `/v1/querybatch` returns minimal `{ id, modified }` stubs, collects the **deduplicated** set of vulnerability IDs across all packages and hydrates each via `GET https://api.osv.dev/v1/vulns/{id}` (cached in `IMemoryCache` with 15-min TTL and throttled via `SemaphoreSlim(8)`).
3. Maps CVSS/database severity to `AdvisorySeverity` (`Critical`, `High`, `Medium`, `Low`, `Unknown`), extracts summary, reference URL, and the lowest `fixedInVersion` applicable to the package version.
4. **`totalCvesFixedByUpgrades`:** Counts **unique** advisory IDs where `fixedInVersion` is present and `currentVersion < fixedInVersion <= latestVersion`.
5. Upstream timeouts or HTTP errors emit `AnalysisWarning(Code = "OSV_LOOKUP_FAILED")` and leave `securityAdvisories` empty.

### 6.4 Changelog & Breaking-Change Analyzer (`IChangelogAnalyzer`)

- Interface `IChangelogAnalyzer` is kept narrow so an optional LLM-backed decorator can wrap `GitHubChangelogAnalyzer` post-MVP without modifying callers.
- **Rate-Limit Budget & Prioritization:**
  1. Skip `None` and `Patch` jumps completely.
  2. Always fetch GitHub Releases (`GET https://api.github.com/repos/{owner}/{repo}/releases?per_page=30`) for **direct** packages with `Minor` or `Major` jumps first.
  3. Only fetch **transitive** packages when `GITHUB_TOKEN` is configured; cap transitive fetches to the top `MaxTransitiveChangelogLookups` (default `25`) `Major`-jump packages. If skipped due to missing token or cap, record `AnalysisWarning(Code = "GITHUB_TRANSITIVE_SKIPPED")`.
  4. On `403` with `X-RateLimit-Remaining: 0` (or `429`), flip a per-scan circuit breaker, skip remaining GitHub calls, and emit `AnalysisWarning(Code = "GITHUB_RATE_LIMITED")`.
- **Deterministic Extraction:** Filter releases where `currentVersion < tagVersion <= latestVersion`. Scan headings and bullet lines matching case-insensitive markers (`BREAKING CHANGE`, `Breaking`, `Removed`, `Dropped support`, `Migration`, `Incompatible`, `Requires Node`, `Requires .NET`). Extract backticked identifiers into `matchedSymbols`.

### 6.5 Local Repo Discovery & Usage Scanner (`IRepoDiscoveryService`, `IUsageScanner`)

- **Security Guardrails (enforced on both discovery and scanning):**
  - API listens only on `127.0.0.1` by default.
  - Validate `repoPath` exists, is a directory, and canonicalize via `Path.GetFullPath`.
  - Skip symlinks/reparse points so traversal cannot escape `repoPath`.
  - Skip ignored directories: `node_modules`, `bin`, `obj`, `.git`, `dist`, `build`, `.next`, `coverage`.
  - Enforce configurable caps: `MaxFilesToScan` (default `5000`), `MaxFileSizeBytes` (default `1 MB`), and `MaxUsageLocationsPerPackage` (default `20`). Exceeding file caps records `AnalysisWarning(Code = "USAGE_SCAN_TRUNCATED")`.
- **`RepoDiscoveryService` (`POST /api/repo/discover`):**
  - Locates `package-lock.json` / `package.json` directories and `.csproj` files (pairing sibling/ancestor `Directory.Packages.props` and `packages.lock.json` automatically).
  - Returns `DiscoveredManifest[]` so the UI lets the user pick a single project per scan.
- **`LocalUsageScanner`:**
  - Runs only when `repoPath` is provided and only for `isDirect == true` packages with `semVerJump == Major` or `breakingChanges.Count > 0`.
  - **npm:** Matches `import ... from ['"]<pkg>(/.*)?['"]` and `require\(['"]<pkg>(/.*)?['"]\)`.
  - **NuGet:** Matches `using <NamespacePrefix>` / `global using <NamespacePrefix>` (derived from package ID segments) **plus** word-boundary regex matches for any `breakingChanges[].matchedSymbols`.

### 6.6 Deterministic Risk Scoring Engine (`IRiskScoringEngine`)

Exact rule weights from [design.md](../design.md):

| Signal | Delta | Condition |
| :--- | :--- | :--- |
| No Upgrade Available | `0` (Short-circuit → `Low`) | `currentVersion == latestVersion` (`semVerJump == None`) |
| Major SemVer Jump | `+45` | `semVerJump == Major` |
| Multi-Major Jump | `+15` | Major version delta `>= 2` |
| Minor SemVer Jump | `+15` | `semVerJump == Minor` |
| Patch SemVer Jump | `+5` | `semVerJump == Patch` |
| Direct Runtime Dependency | `+15` | `isDirect && scope == runtime` |
| Dev/Test-Only Discount | `-15` | `scope == dev \|\| scope == test` |
| Documented Breaking Changes | `+20` | `breakingChanges.Count > 0` |
| Confirmed Repo Usage | `+25` | `usageLocations.Count > 0 && (semVerJump == Major \|\| breakingChanges.Count > 0)` |
| Runtime Incompatibility | `+40` | `targetRuntime` is known AND `latestVersion` is incompatible with `targetRuntime` |

- **Clamping:** Short-circuit `semVerJump == None` to `riskScore = 0, riskLevel = Low`. For all upgradeable packages, clamp `riskScore = Math.Clamp(rawScore, 5, 100)`.
- **Tier Thresholds:**
  - `Critical`: `riskScore >= 75` OR (Runtime Incompatibility detected AND `isDirect && scope == runtime`)
  - `High`: `50 <= riskScore < 75`
  - `Medium`: `25 <= riskScore < 50`
  - `Low`: `riskScore < 25`
- **CVE Independence:** Security advisories **never** modify `riskScore` or `riskLevel`.
- **Quick Wins Definition:** `securityAdvisories.Count > 0 && riskLevel == Low && semVerJump != None`.
- Every rule that fires appends a human-readable explanation string to `riskFactors`.

### 6.7 Async Job Runner & SSE Store (`AnalysisJobRunner`, `AnalysisJobStore`)

- Bounded `Channel<AnalysisJob>` processed sequentially/concurrently by a `BackgroundService` inside `DepAnalyzer.Api`.
- Each job record holds: current `AnalysisStage`, ordered list of emitted `AnalysisProgressEvent`s (for late-subscriber replay), subscriber `Channel`s for live SSE fan-out, and final `AnalysisResponse` (or error details).
- Stored in `IMemoryCache` with a **60-minute sliding expiration**.
- `GET /api/analysis/{id}/events` replays any events already emitted, then streams subsequent events until `completed` or `failed` and cleanly closes the SSE response.

### 6.8 Report Export (`IReportGenerator`)

- Supports `minRiskLevel` filtering (applied to package listings while retaining summary context).
- **Markdown (`.md`):** GitHub-Flavored Markdown with Executive Summary table, **Quick Wins** section, Warnings section (if any), and grouped Critical/High upgrade sections including `latestCompatibleVersion`, breaking changes, `matchedSymbols`, CVEs, and usage snippets.
- **Standalone HTML (`.html`):** Single-file HTML with inline CSS, summary KPIs, Quick Wins highlight, and collapsible `<details>` sections per package. Proper HTML encoding on all external text (release notes, CVE summaries, code snippets).
- **JSON (`.json`):** Raw `AnalysisResponse` (with `packages` filtered if `minRiskLevel` is specified).

---

## 7. Frontend Architecture

```mermaid
flowchart TD
    APP["App.tsx (view state: upload | progress | dashboard)"]
    UP["UploadPanel.tsx (multi-file drop + Mode B repoPath discovery)"]
    PROG["ProgressStepper.tsx (SSE stage progress)"]
    WARN["WarningsBanner.tsx (collapsible non-fatal warnings)"]
    KPI["SummaryCards.tsx (4 KPI cards + Quick Wins toggle)"]
    MAT["RiskMatrix.tsx (4×5 Upgrade Risk × CVE Severity grid)"]
    TBL["DependencyTable.tsx (TanStack Table + search + filter chips)"]
    DRW["PackageDetailDrawer.tsx (riskFactors, breakingChanges, CVEs, usage, chain)"]
    EXP["ExportMenu.tsx (MD / HTML / JSON + minRiskLevel)"]

    APP --> UP
    APP --> PROG
    APP --> EXP
    APP --> WARN
    APP --> KPI
    APP --> MAT
    APP --> TBL
    APP --> DRW
```

### Cross-Filtering & State Model
Single client-side filter state held in `App.tsx` (reset on "New Scan"):
- `searchQuery`: case-insensitive package name substring.
- `riskTierFilter`: `RiskLevel | null` (set by clicking `SummaryCards`, `RiskMatrix` row header/cell, or filter chip).
- `cveSeverityFilter`: `AdvisorySeverity | 'None' | null` (set by clicking `RiskMatrix` column/cell).
- `quickWinsOnly`: `boolean` (`securityAdvisories.length > 0 && riskLevel === 'Low' && semVerJump !== 'None'`).
- `upgradeableOnly`: `boolean`.
- `directOnly`: `boolean`.
- `hasCvesOnly`: `boolean`.
- `selectedPackageId`: `string | null` (drives `PackageDetailDrawer`).

### `RiskMatrix.tsx` Design
- Interactive **4 × 5 matrix**: rows = Upgrade Risk (`Critical`, `High`, `Medium`, `Low`), columns = Highest Security Impact (`Critical`, `High`, `Medium`, `Low`, `None`).
- Clicking a cell cross-filters `DependencyTable` to that exact `(riskLevel, highestCveSeverity)` bucket (clicking again clears).
- Cells in the `Low` Risk × (`Critical` / `High` / `Medium` / `Low`) CVE columns carry a subtle **Quick Wins** visual accent.

---

## 8. Configuration, Security & Testing Strategy

### `AnalyzerOptions` (`backend/DepAnalyzer.Api/appsettings.json`)

```json
{
  "Urls": "http://127.0.0.1:5080",
  "Analyzer": {
    "MaxConcurrentRequests": 8,
    "PackageCacheTtlMinutes": 15,
    "AnalysisRetentionMinutes": 60,
    "MaxTransitiveChangelogLookups": 25,
    "MaxFilesToScan": 5000,
    "MaxFileSizeBytes": 1048576,
    "MaxUsageLocationsPerPackage": 20,
    "AllowedCorsOrigins": [ "http://localhost:5173" ]
  }
}
```

Environment variables:
- `GITHUB_TOKEN` (optional): Enables authenticated GitHub Releases API requests (5,000 req/hr) and unlocks capped transitive changelog lookups.

### Security Posture
- Binds to `127.0.0.1` by default (never `0.0.0.0` unless user explicitly overrides).
- Strict CORS allowlist (`http://localhost:5173` in dev; same-origin in prod).
- Local repo scanner rejects non-existent/invalid paths, skips symlinks, skips build/VCS dirs, and caps file size/count.
- HTML report generator encodes all untrusted external strings (CVE summaries, GitHub release notes, code snippets).
- Never logs or returns `GITHUB_TOKEN`.

### Automated Testing Strategy
- **Backend (`DepAnalyzer.Tests` — xUnit):**
  - Parser unit tests (lockfile v2/v3, `package.json` fallback, single/multi-target `.csproj`, `Directory.Packages.props` CPM, unresolved CPM version warning, `packages.lock.json`, deduplication).
  - External client tests via custom `HttpMessageHandler` stubs (npm, NuGet, OSV batch + hydration + dedupe, GitHub token gating, rate-limit short-circuit, breaking-change extraction).
  - `RiskScoringEngine` golden-path tests (`None → 0`, `[5,100]` clamp, runtime incompatibility, CVE non-inflation, non-empty `riskFactors`).
  - `RepoDiscoveryService` & `LocalUsageScanner` tests using isolated temp directories (npm/NuGet matches, `global using`, `matchedSymbols`, symlink skipping, ignored dirs, 20-match cap).
  - `ReportGenerator` tests (Markdown/HTML/JSON including empty optional fields and HTML escaping).
  - `WebApplicationFactory` integration test covering `POST /api/analyze/upload` → `202` → SSE stream → `GET /api/analysis/{id}` → `POST /api/reports/export`.
- **Frontend (Vitest + React Testing Library):**
  - `UploadPanel` validation, CPM file acceptance, and Mode B repo discovery flow.
  - `RiskMatrix` & `SummaryCards` cross-filtering and Quick Wins toggle (excluding `semVerJump === 'None'`).
  - `DependencyTable` search, filters, and default sort (`riskScore desc, isDirect desc`).
  - `PackageDetailDrawer` and `ExportMenu` rendering and download invocation.
