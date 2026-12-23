# Dependency Upgrade Risk Analyzer — Technical Design Specification

## 1. Overview & Objectives

Build a local-first web application that ingests Node.js (`package-lock.json`, `package.json`) and .NET (`.csproj`, optional `packages.lock.json`) dependency manifests, queries upstream package registries and vulnerability databases, identifies available upgrades and breaking changes, scores upgrade risk (`Critical`, `High`, `Medium`, `Low`), visualizes results in an interactive dashboard, and exports actionable reports.

### Design Principles
- **Local-First & Zero-Database:** Runs locally with no external database required. Uses in-memory caching (`IMemoryCache`) for registry and release-note lookups.
- **Ecosystem-Agnostic Core:** Parsers normalize npm and NuGet manifests into a single unified dependency model before risk scoring or UI rendering.
- **Deterministic Risk Scoring:** Risk tiers are computed via transparent, testable rules rather than opaque heuristics. Every risk score includes human-readable `RiskFactors`.
- **Two-Tier Analysis Scope:**
  - **Mode A (MVP — Manifest Upload):** Upload or paste manifest files for immediate SemVer, runtime compatibility, CVE, and changelog-based risk analysis.
  - **Mode B (Optional — Local Repo Path):** Supply a local directory path to scan source files (`.ts`, `.tsx`, `.js`, `.cs`) for direct import/using references to packages with breaking changes, elevating confirmed usage to higher risk.

---

## 2. Tech Stack & Repository Structure

### Stack
- **Backend:** .NET 8+ Minimal API (C#), `System.Text.Json`, `System.Xml.Linq`, `HttpClientFactory`, `IMemoryCache`.
- **Frontend:** React 18+, TypeScript, Vite, Tailwind CSS, Lucide Icons, TanStack Table (or lightweight custom sorting/filtering).
- **Testing:** xUnit + `Moq`/custom `HttpMessageHandler` stubs (Backend); Vitest + React Testing Library (Frontend).

### Monorepo Layout
```text
dep-risk-analyzer/
├── backend/
│   ├── DepAnalyzer.Api/
│   │   ├── Program.cs
│   │   ├── Endpoints/
│   │   │   ├── AnalysisEndpoints.cs
│   │   │   └── ReportEndpoints.cs
│   │   ├── Models/
│   │   │   ├── AnalysisModels.cs
│   │   │   └── ReportModels.cs
│   │   ├── Services/
│   │   │   ├── Parsers/
│   │   │   │   ├── IManifestParser.cs
│   │   │   │   ├── NpmManifestParser.cs
│   │   │   │   └── NuGetManifestParser.cs
│   │   │   ├── Registries/
│   │   │   │   ├── IRegistryClient.cs
│   │   │   │   ├── NpmRegistryClient.cs
│   │   │   │   └── NuGetRegistryClient.cs
│   │   │   ├── Advisories/
│   │   │   │   ├── IAdvisoryClient.cs
│   │   │   │   └── OsvAdvisoryClient.cs
│   │   │   ├── Changelogs/
│   │   │   │   ├── IChangelogAnalyzer.cs
│   │   │   │   └── GitHubChangelogAnalyzer.cs
│   │   │   ├── RepoScanner/
│   │   │   │   ├── IUsageScanner.cs
│   │   │   │   └── LocalUsageScanner.cs
│   │   │   ├── Scoring/
│   │   │   │   ├── IRiskScoringEngine.cs
│   │   │   │   └── RiskScoringEngine.cs
│   │   │   └── Reporting/
│   │   │       ├── IReportGenerator.cs
│   │   │       └── ReportGenerator.cs
│   │   └── appsettings.json
│   └── DepAnalyzer.Tests/
│       ├── Parsers/
│       ├── Scoring/
│       └── Reporting/
├── frontend/
│   ├── src/
│   │   ├── api/
│   │   │   └── analyzerClient.ts
│   │   ├── types/
│   │   │   └── analysis.ts
│   │   ├── components/
│   │   │   ├── UploadPanel.tsx
│   │   │   ├── SummaryCards.tsx
│   │   │   ├── RiskMatrix.tsx
│   │   │   ├── DependencyTable.tsx
│   │   │   ├── PackageDetailDrawer.tsx
│   │   │   └── ExportMenu.tsx
│   │   ├── App.tsx
│   │   └── main.tsx
│   ├── package.json
│   ├── tailwind.config.js
│   └── vite.config.ts
└── README.md
```

---

## 3. Unified Data Contracts (C# & TypeScript)

Both backend DTOs (camelCase JSON serialization) and frontend TypeScript interfaces must adhere strictly to this contract.

```typescript
// frontend/src/types/analysis.ts

export type Ecosystem = 'npm' | 'nuget';
export type DependencyScope = 'runtime' | 'dev' | 'test';
export type RiskLevel = 'Critical' | 'High' | 'Medium' | 'Low';
export type SemVerJump = 'None' | 'Patch' | 'Minor' | 'Major' | 'Prerelease';

export interface AnalysisResponse {
  analysisId: string;
  generatedAtUtc: string;
  ecosystem: Ecosystem;
  projectName: string;
  targetRuntime?: string; // e.g., "net8.0" or "node >=20"
  summary: AnalysisSummary;
  packages: PackageAnalysisResult[];
}

export interface AnalysisSummary {
  totalPackages: number;
  upgradeablePackages: number;
  riskCounts: Record<RiskLevel, number>;
  totalCvesFixedByUpgrades: number;
}

export interface PackageAnalysisResult {
  name: string;
  ecosystem: Ecosystem;
  currentVersion: string;
  latestVersion: string;
  latestCompatibleVersion?: string;
  semVerJump: SemVerJump;
  isDirect: boolean;
  scope: DependencyScope;
  dependencyChain: string[]; // e.g., ["root", "express", "body-parser"]
  riskLevel: RiskLevel;
  riskScore: number; // 0 - 100
  riskFactors: string[]; // Human-readable justifications
  securityAdvisories: SecurityAdvisory[];
  breakingChanges: BreakingChangeItem[];
  usageLocations: UsageLocation[]; // Populated when repoPath is provided
  repositoryUrl?: string;
  releaseNotesUrl?: string;
}

export interface SecurityAdvisory {
  id: string; // e.g., "GHSA-xxxx" or "CVE-2025-xxxx"
  severity: 'Critical' | 'High' | 'Medium' | 'Low' | 'Unknown';
  summary: string;
  fixedInVersion?: string;
  referenceUrl?: string;
}

export interface BreakingChangeItem {
  version: string;
  title: string;
  description: string;
  matchedSymbols: string[]; // Extracted API/class/method names if found
  sourceUrl?: string;
}

export interface UsageLocation {
  filePath: string;
  lineNumber: number;
  snippet: string;
}
```

---

## 4. Backend Specification (.NET Minimal API)

### 4.1 API Endpoints

| Method | Route | Description |
| :--- | :--- | :--- |
| `GET` | `/api/health` | Returns `{ status: "ok" }`. |
| `POST` | `/api/analyze/upload` | Accepts `multipart/form-data` with one or more manifest files (`package-lock.json`, optional `package.json`, or `.csproj`, optional `packages.lock.json`) and optional `repoPath` string. Returns `AnalysisResponse`. |
| `GET` | `/api/analysis/{id}` | Retrieves a cached `AnalysisResponse` from `IMemoryCache` (sliding expiration: 60 mins). |
| `POST` | `/api/reports/export` | Accepts `{ analysisId: string, format: "markdown" | "html" | "json", minRiskLevel?: RiskLevel }`. Returns downloadable file stream with appropriate `Content-Type` and `Content-Disposition`. |

### 4.2 Manifest Parsers (`IManifestParser`)

1. **`NpmManifestParser`**:
   - Supports `package-lock.json` lockfileVersion `2` and `3` (reading the `packages` map).
   - If `package.json` is also uploaded (or inferred from `packages[""]` in lockfile v2/v3), mark direct `dependencies` as `isDirect = true, scope = runtime` and `devDependencies` as `isDirect = true, scope = dev`.
   - All nested entries under `node_modules/...` not in root direct lists are marked `isDirect = false`.
   - Extract `engines.node` from root entry as `targetRuntime` if present.
2. **`NuGetManifestParser`**:
   - Parses `.csproj` XML via `XDocument`:
     - Extract `<TargetFramework>` or `<TargetFrameworks>` as `targetRuntime`.
     - Extract all `<PackageReference Include="..." Version="..." />` nodes as `isDirect = true`.
     - Mark packages with `PrivateAssets="all"` or known test prefixes (`xunit`, `NUnit`, `MSTest`, `Moq`, `coverlet`, `Microsoft.NET.Test.Sdk`) as `scope = dev` or `test`.
   - If `packages.lock.json` is also provided, parse resolved transitive dependencies and map `dependencyChain`.

### 4.3 External Lookups & Rate-Limit Guardrails

All external HTTP calls must use `SemaphoreSlim` concurrency throttling (max `8` concurrent requests) and `IMemoryCache` (15-minute TTL per package).

1. **Registry Clients (`IRegistryClient`)**:
   - **npm:** `GET https://registry.npmjs.org/{packageName}` (use abbreviated metadata header `Accept: application/vnd.npm.install-v1+json` where possible, falling back to full metadata for `repository.url`). Read `dist-tags.latest` and version-level `engines` / `peerDependencies`.
   - **NuGet:** Query NuGet v3 Flat Container `GET https://api.nuget.org/v3-flatcontainer/{id-lower}/index.json` for version list, and Registration Index for package metadata, target framework compatibility, and repository URL. Filter out prerelease versions unless `currentVersion` is already a prerelease.
2. **Security Advisories (`IAdvisoryClient` — OSV.dev)**:
   - Use the batch endpoint `POST https://api.osv.dev/v1/querybatch` to query all packages in a single request (`ecosystem: "npm"` or `"NuGet"`).
   - Map returned vulnerabilities to `SecurityAdvisory[]`.
3. **Changelog & Breaking Change Extraction (`IChangelogAnalyzer`)**:
   - Triggered **only** for packages with a `Minor` or `Major` upgrade available (skip `None` and `Patch` to preserve API rate limits).
   - Resolve GitHub `owner/repo` from registry metadata.
   - Fetch releases via `GET https://api.github.com/repos/{owner}/{repo}/releases?per_page=30` (support optional `GITHUB_TOKEN` env var in `Authorization: Bearer` header to raise rate limits from 60/hr to 5000/hr).
   - Filter releases where `currentVersion < tagVersion <= latestVersion`.
   - **Deterministic Extraction Rules:** Scan release bodies for headings or bullet lines matching case-insensitive patterns: `BREAKING CHANGE`, `Breaking`, `Removed`, `Dropped support`, `Migration`, `Incompatible`, `Requires Node`, `Requires .NET`. Extract backticked identifiers (e.g., `` `createServer` ``, `` `AddNewtonsoftJson` ``) into `matchedSymbols`.
   - Design `IChangelogAnalyzer` so an optional LLM-backed decorator can be plugged in later without changing callers.

### 4.4 Optional Local Usage Scanner (`IUsageScanner`)
- Only executes if the user explicitly provides a valid local `repoPath` and only for `isDirect == true` packages with `Major` jumps or detected `BreakingChangeItem`s.
- Recursively scans source files (ignoring `node_modules`, `bin`, `obj`, `.git`, `dist`, `build`):
  - **npm:** Regex match `import ... from ['"]<pkg>(/.*)?['"]` and `require\(['"]<pkg>(/.*)?['"]\)`.
  - **NuGet:** Regex match `using <PackageNamespacePrefix>` (derived from package name) and any `matchedSymbols` extracted from breaking changes.
- Cap results at 20 `UsageLocation` entries per package.

---

## 5. Deterministic Risk Scoring Engine (`IRiskScoringEngine`)

Compute a numeric score (`0–100`) and map to `RiskLevel`. Every rule that fires must append a clear explanation string to `riskFactors`.

### Scoring Rules
| Signal | Score Delta | Condition |
| :--- | :--- | :--- |
| **No Upgrade Available** | `0` (Short-circuit → `Low`) | `currentVersion == latestVersion` |
| **Major SemVer Jump** | `+45` | `semVerJump == Major` |
| **Multi-Major Jump** | `+15` | Major version delta `>= 2` (e.g., `v2 → v4`) |
| **Minor SemVer Jump** | `+15` | `semVerJump == Minor` |
| **Patch SemVer Jump** | `+5` | `semVerJump == Patch` |
| **Direct Runtime Dependency** | `+15` | `isDirect == true && scope == runtime` |
| **Dev/Test-Only Discount** | `-15` | `scope == dev || scope == test` (floor at `5`) |
| **Documented Breaking Changes** | `+20` | `breakingChanges.Count > 0` |
| **Confirmed Repo Usage** | `+25` | `usageLocations.Count > 0 && (semVerJump == Major || breakingChanges.Count > 0)` |
| **Runtime Incompatibility** | `+40` | Target package requires newer Node or .NET TFM than `targetRuntime` |

### Tier Thresholds
- **Critical:** `score >= 75` OR Runtime Incompatibility detected on a direct runtime package.
- **High:** `score >= 50 && score < 75`
- **Medium:** `score >= 25 && score < 50`
- **Low:** `score < 25`

*(Note: Security advisories do **not** inflate Upgrade Risk. They are displayed alongside Risk Level so users can easily spot "High CVE + Low Upgrade Risk" quick wins.)*

---

## 6. Frontend Specification (React + TypeScript + Tailwind)

### 6.1 Layout & User Flow
1. **Top Bar:** App title, ecosystem badge (`npm` / `NuGet`), "New Scan" reset button, and **Export Report** dropdown (`Markdown (.md)`, `Standalone HTML (.html)`, `JSON (.json)`).
2. **Input / Upload Panel (Initial View):**
   - Drag-and-drop file zone accepting `.json` (`package-lock.json`, `package.json`, `packages.lock.json`) and `.csproj`.
   - Multi-file support (e.g., dropping both `package.json` and `package-lock.json` together).
   - Optional text input: *"Local Repository Path (optional — scans source files for breaking-change usage)"*.
   - Primary CTA: **"Analyze Dependencies"** with loading state & progress indicator.
3. **Executive Summary Row (Post-Analysis):**
   - 4 clickable KPI cards for `Critical`, `High`, `Medium`, `Low` counts (clicking a card filters the table to that tier).
   - Secondary stat pill: Total Upgradeable Packages & Total CVEs Fixed by Upgrading.
   - **Quick Wins Filter Toggle:** Filters to packages with `securityAdvisories.length > 0 && riskLevel === 'Low'`.
4. **Interactive Dependency Table:**
   - Search input (package name) + filter chips (`All`, `Upgradeable Only`, `Direct Only`, `Has CVEs`, `Risk Tier`).
   - Columns:
     - Package Name (with `Direct` / `Transitive` and `dev` badges)
     - Version Delta (`currentVersion → latestVersion` with SemVer jump badge)
     - Upgrade Risk (color-coded pill + numeric score)
     - Security Impact (CVE count badge, highest severity)
     - Breaking Changes (count indicator)
     - Usage Matches (file count if repo scan ran)
   - Default sort: `riskScore` descending, then `isDirect` descending.
5. **Package Detail Slide-Over Drawer (Row Click):**
   - Header with package name, version jump, links to Registry & GitHub Releases.
   - **Why this score?** Bulleted list of `riskFactors`.
   - **Breaking Changes:** Expandable list of versioned `BreakingChangeItem`s with highlighted `matchedSymbols`.
   - **Security Advisories:** List of CVEs with severity badge and `fixedInVersion`.
   - **Codebase Usage:** File paths, line numbers, and code snippets (if repo scan ran).
   - **Dependency Path:** Breadcrumb showing `dependencyChain`.

### 6.2 Report Export Formats (`IReportGenerator`)
- **Markdown (`.md`):** Clean GFM report containing Executive Summary table, Quick Wins (CVE fixes with Low risk), and grouped sections for Critical/High upgrades with breaking-change notes—ready to paste into a GitHub Issue or PR.
- **Standalone HTML (`.html`):** Self-contained single-file HTML report with inline CSS styling and collapsible `<details>` sections per package.
- **JSON (`.json`):** Raw `AnalysisResponse` payload.

---

## 7. Testing & Verification Requirements

Agents must write and pass the following automated tests before marking a phase complete:

### Backend (`DepAnalyzer.Tests` — xUnit)
1. **Parser Tests:**
   - `NpmManifestParser` correctly parses lockfile v2 and v3, distinguishes direct vs. transitive, separates `devDependencies`, and extracts `engines.node`.
   - `NuGetManifestParser` parses single and multi-targeted `.csproj` files, handles missing `Version` attributes gracefully (e.g., Central Package Management), and merges `packages.lock.json` when provided.
2. **Risk Scoring Tests:**
   - Golden-path tests covering `Low` (patch), `Medium` (minor/dev major), `High` (direct major with breaking changes), and `Critical` (runtime incompatibility or confirmed repo usage of breaking major).
   - Verify `riskFactors` is never empty for upgradeable packages.
   - Verify CVEs do not alter `riskScore`.
3. **Changelog Extractor Tests:**
   - Given sample GitHub release Markdown, verifies extraction of `BREAKING CHANGE` sections and backticked symbol names.
4. **Report Generator Tests:**
   - Verify Markdown and HTML exports render valid output even when optional fields (`breakingChanges`, `usageLocations`, `securityAdvisories`) are empty.

### Frontend (Vitest + React Testing Library)
1. `UploadPanel` validates accepted file extensions and enables submit when at least one manifest is selected.
2. `DependencyTable` filters correctly by risk tier, search query, and "Quick Wins" toggle.
3. `PackageDetailDrawer` renders `riskFactors`, `breakingChanges`, and `usageLocations` accurately when a row is selected.

---

## 8. Phased Implementation Plan for Agents

Execute in strict sequence, verifying builds and tests at each milestone:

- **Phase 1 — Backend Core & Parsers:** Scaffold `DepAnalyzer.Api` and `DepAnalyzer.Tests`. Implement unified models, `NpmManifestParser`, `NuGetManifestParser`, and parser unit tests. Configure CORS for local Vite dev server (`http://localhost:5173`).
- **Phase 2 — Registry, OSV & Changelog Integrations:** Implement `NpmRegistryClient`, `NuGetRegistryClient`, `OsvAdvisoryClient`, and `GitHubChangelogAnalyzer` with `IMemoryCache` and `SemaphoreSlim` throttling.
- **Phase 3 — Scoring, Usage Scanner & Report Export:** Implement `RiskScoringEngine`, `LocalUsageScanner`, `ReportGenerator` (Markdown/HTML/JSON), and all API endpoints. Complete backend unit test suite.
- **Phase 4 — Frontend Dashboard:** Scaffold Vite + React + TypeScript + Tailwind in `frontend/`. Implement API client, `UploadPanel`, `SummaryCards`, `DependencyTable`, `PackageDetailDrawer`, and `ExportMenu`.
- **Phase 5 — End-to-End Verification:** Run backend and frontend locally, test with a real `package-lock.json` and a real `.csproj` (including the backend's own `DepAnalyzer.Api.csproj`), and verify all three report export formats.

