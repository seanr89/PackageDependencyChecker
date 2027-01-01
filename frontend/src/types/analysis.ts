export type Ecosystem = 'npm' | 'nuget' | 'docker';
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
  | 'INVALID_MANIFEST_PART'
  | 'SCORECARD_UNAVAILABLE'
  | 'KEV_FEED_UNAVAILABLE'
  | 'EPSS_LOOKUP_FAILED';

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

export type WorkspaceKind =
  | 'dotnet-solution'
  | 'npm-workspace'
  | 'pnpm-workspace'
  | 'yarn-workspace';

export interface DiscoveredManifest {
  id: string;
  ecosystem: Ecosystem;
  displayName: string;
  primaryFile: string;        // relative to repoPath
  supportingFiles: string[];  // e.g., package.json, Directory.Packages.props, packages.lock.json
  hasLockfile: boolean;
}

export interface DiscoveredWorkspace {
  id: string;
  kind: WorkspaceKind;
  displayName: string;
  rootFile: string;
  manifestIds: string[];
}

export interface RepoDiscoveryResponse {
  repoPath: string;
  manifests: DiscoveredManifest[];
  warnings: string[];
  workspaces?: DiscoveredWorkspace[];
}

export interface DirectoryPickResponse {
  cancelled: boolean;
  repoPath: string | null;
}

export interface ProjectAnalysisSummary {
  manifestId: string;
  projectName: string;
  ecosystem: Ecosystem;
  primaryManifestFile: string;
  targetRuntime?: string;
  summary: AnalysisSummary;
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
  repoPath?: string;
  primaryManifestFile?: string;
  projects?: ProjectAnalysisSummary[];
}

export interface AnalysisSummary {
  totalPackages: number;
  upgradeablePackages: number;
  riskCounts: Record<RiskLevel, number>;
  totalCvesFixedByUpgrades: number; // Deduplicated advisory IDs where current < fixedIn <= latest
}

export type ParentResolutionLikelihood =
  | 'eliminates'
  | 'bumps-version'
  | 'unlikely'
  | 'unknown';

export interface ParentUpgradeRecommendation {
  parentPackageId: string;
  parentName: string;
  parentCurrentVersion: string;
  parentLatestVersion: string;
  parentLatestCompatibleVersion?: string | null;
  parentSemVerJump: SemVerJump;
  parentRiskLevel: RiskLevel;
  parentScope: DependencyScope;
  isDirectChild: boolean;
  resolutionLikelihood: ParentResolutionLikelihood;
  targetDependencyRange?: string | null;
  summary: string;
  paths: string[][];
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
  dependencyChains?: string[][] | null;
  totalDependencyChainCount?: number | null;
  parentRecommendations?: ParentUpgradeRecommendation[] | null;
  riskLevel: RiskLevel;
  riskScore: number; // 0 for SemVerJump.None; [5, 100] clamped for upgradeable packages
  riskFactors: string[];
  securityAdvisories: SecurityAdvisory[];
  breakingChanges: BreakingChangeItem[];
  usageLocations: UsageLocation[];
  repositoryUrl?: string;
  releaseNotesUrl?: string;
  health?: PackageHealth | null;
  projectName?: string | null;
  manifestId?: string | null;
  manifestFile?: string | null;
}

export interface PackageHealth {
  isDeprecated: boolean;
  deprecationMessage?: string | null;
  alternatePackage?: string | null;
  publishedAtUtc?: string | null;
  isStale: boolean;
  isArchived?: boolean | null;
  openSsfScore?: number | null;
  openSsfScorecardUrl?: string | null;
}

export interface SecurityAdvisory {
  id: string;
  severity: AdvisorySeverity;
  summary: string;
  fixedInVersion?: string;
  referenceUrl?: string;
  isKnownExploited?: boolean | null;
  epssScore?: number | null;
  epssPercentile?: number | null;
  kevDateAdded?: string | null;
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
  projectManifestId?: string;
  groupByProject?: boolean;
}

export type PackageUpdateStatus = 'updated' | 'skipped' | 'failed';
export type DiffLineKind = 'context' | 'added' | 'removed';
export type NpmSyncMode = 'package-lock-only' | 'full-install';
export type VerificationStepKind = 'lockfile-sync' | 'build' | 'test';
export type VerificationStepStatus = 'succeeded' | 'failed' | 'timed-out' | 'skipped';

export interface PostUpdateVerificationOptions {
  syncLockfile?: boolean;
  npmSyncMode?: NpmSyncMode;
  runBuild?: boolean;
  runTests?: boolean;
}

export interface PackageUpdateTargetRequest {
  packageId: string;
  targetVersion?: string;
}

export interface PackageUpdateRequest {
  packages: PackageUpdateTargetRequest[];
  verification?: PostUpdateVerificationOptions;
}

export interface PackageUpdateItemResult {
  packageId: string;
  packageName: string;
  status: PackageUpdateStatus;
  previousVersion: string;
  updatedVersion?: string | null;
  modifiedFiles: string[];
  message: string;
}

export interface DiffLine {
  kind: DiffLineKind;
  oldLineNumber?: number | null;
  newLineNumber?: number | null;
  content: string;
}

export interface ManifestFileDiff {
  filePath: string;
  ecosystem: Ecosystem;
  unifiedDiff: string;
  lines: DiffLine[];
  additions: number;
  deletions: number;
}

export interface PackageUpdatePreviewResponse {
  results: PackageUpdateItemResult[];
  fileDiffs: ManifestFileDiff[];
  hasChanges: boolean;
}

export interface VerificationCommandResult {
  kind: VerificationStepKind;
  ecosystem: Ecosystem;
  workingDirectory: string;
  command: string;
  status: VerificationStepStatus;
  exitCode?: number | null;
  durationMs: number;
  stdout: string;
  stderr: string;
  outputTruncated?: boolean;
  message?: string | null;
}

export interface PostUpdateVerificationResult {
  succeeded: boolean;
  lockfileRefreshed: boolean;
  refreshedLockfiles: string[];
  steps: VerificationCommandResult[];
}

export interface PackageUpdateResponse {
  results: PackageUpdateItemResult[];
  analysis: AnalysisResponse;
  fileDiffs?: ManifestFileDiff[] | null;
  rollbackId?: string | null;
  verification?: PostUpdateVerificationResult | null;
}

export interface PostUpdateVerifyRequest {
  rollbackId?: string | null;
  verification: PostUpdateVerificationOptions;
  modifiedFiles?: string[] | null;
}

export interface PostUpdateVerifyResponse {
  verification: PostUpdateVerificationResult;
  analysis: AnalysisResponse;
  rollbackId?: string | null;
}

export interface PackageUpdateRollbackRequest {
  rollbackId: string;
}

export interface PackageUpdateRollbackResponse {
  rollbackId: string;
  restoredFiles: string[];
  removedFiles: string[];
  analysis: AnalysisResponse;
  message: string;
}

export interface GitRepoStatusResponse {
  isGitRepository: boolean;
  currentBranch?: string | null;
  isDirty: boolean;
  dirtyFiles: string[];
  isDetachedHead: boolean;
  suggestedBranchName: string;
  warningMessage?: string | null;
}

export interface CreateQuickWinsBranchRequest {
  packages?: PackageUpdateTargetRequest[] | null;
  branchName?: string | null;
  allowDirtyWorkingTree?: boolean;
  commitChanges?: boolean;
  commitMessage?: string | null;
}

export interface CreateQuickWinsBranchResponse {
  branchName: string;
  previousBranch: string;
  committed: boolean;
  commitSha?: string | null;
  modifiedFiles: string[];
  updateResults: PackageUpdateItemResult[];
  analysis: AnalysisResponse;
  prTitle: string;
  prBodyMarkdown: string;
  suggestedPushCommand: string;
  suggestedGhPrCommand: string;
}
