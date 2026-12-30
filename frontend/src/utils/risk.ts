import type {
  AdvisorySeverity,
  AnalysisSummary,
  PackageAnalysisResult,
  RiskLevel,
  SecurityAdvisory,
  SemVerJump,
} from '../types/analysis';

export const RISK_LEVELS: readonly RiskLevel[] = ['Critical', 'High', 'Medium', 'Low'];

export const MATRIX_CVE_COLUMNS: readonly CveSeverityBucket[] = [
  'Critical',
  'High',
  'Medium',
  'Low',
  'None',
];

export type CveSeverityBucket = Exclude<AdvisorySeverity, 'Unknown'> | 'None';

export interface DashboardFilters {
  searchQuery: string;
  riskTierFilter: RiskLevel | null;
  cveSeverityFilter: CveSeverityBucket | null;
  projectFilter?: string | null;
  quickWinsOnly: boolean;
  upgradeableOnly: boolean;
  directOnly: boolean;
  hasCvesOnly: boolean;
  kevOnly?: boolean;
  usedInCodeOnly?: boolean;
  deprecatedOnly?: boolean;
  staleOnly?: boolean;
  archivedOnly?: boolean;
}

const ADVISORY_SEVERITY_RANK: Record<AdvisorySeverity, number> = {
  Critical: 5,
  High: 4,
  Medium: 3,
  Low: 2,
  Unknown: 1,
};

const SEMVER_JUMP_RANK: Record<SemVerJump, number> = {
  Major: 4,
  Minor: 3,
  Prerelease: 2,
  Patch: 1,
  None: 0,
};

/**
 * Returns the highest severity across a package's security advisories,
 * or 'None' when no advisories are attached.
 */
export function getHighestAdvisorySeverity(
  pkg: PackageAnalysisResult,
): AdvisorySeverity | 'None' {
  if (pkg.securityAdvisories.length === 0) {
    return 'None';
  }

  let highest: AdvisorySeverity = pkg.securityAdvisories[0].severity;
  let highestRank = ADVISORY_SEVERITY_RANK[highest] ?? 0;

  for (let i = 1; i < pkg.securityAdvisories.length; i += 1) {
    const severity = pkg.securityAdvisories[i].severity;
    const rank = ADVISORY_SEVERITY_RANK[severity] ?? 0;
    if (rank > highestRank) {
      highest = severity;
      highestRank = rank;
    }
  }

  return highest;
}

/**
 * Numeric rank suitable for sorting packages by Security Impact.
 */
export function getSecurityImpactSortValue(pkg: PackageAnalysisResult): number {
  const highest = getHighestAdvisorySeverity(pkg);
  if (highest === 'None') {
    return 0;
  }
  return ADVISORY_SEVERITY_RANK[highest] * 1000 + pkg.securityAdvisories.length;
}

/**
 * Numeric rank suitable for sorting packages by SemVer jump magnitude.
 */
export function getSemVerJumpSortValue(pkg: PackageAnalysisResult): number {
  return SEMVER_JUMP_RANK[pkg.semVerJump] ?? 0;
}

/**
 * Quick Wins are low-risk upgradeable packages that resolve at least one advisory.
 * Packages with semVerJump === 'None' are strictly excluded.
 */
export function isQuickWin(pkg: PackageAnalysisResult): boolean {
  return (
    pkg.securityAdvisories.length > 0 &&
    pkg.riskLevel === 'Low' &&
    pkg.semVerJump !== 'None'
  );
}

/**
 * True when a runtime-compatible stepping-stone version exists and differs from latestVersion.
 */
export function hasCompatibleSteppingStone(pkg: PackageAnalysisResult): boolean {
  return Boolean(
    pkg.latestCompatibleVersion && pkg.latestCompatibleVersion !== pkg.latestVersion,
  );
}

export type UsageReachabilityStatus =
  | 'imported'
  | 'no-direct-imports'
  | 'not-scanned';

/**
 * Count distinct source files containing usage matches for a package.
 */
export function getUsageFileCount(pkg: PackageAnalysisResult): number {
  if (pkg.usageLocations.length === 0) {
    return 0;
  }
  return new Set(pkg.usageLocations.map((loc) => loc.filePath)).size;
}

/**
 * True when direct import/usage matches were captured for this package.
 */
export function isUsedInCode(pkg: PackageAnalysisResult): boolean {
  return pkg.usageLocations.length > 0;
}

/**
 * True when a package qualifies for Mode B local usage scanning:
 * direct npm/NuGet dependency that is Major, has breaking changes, or has security advisories.
 */
export function isUsageScanEligible(pkg: PackageAnalysisResult): boolean {
  return (
    pkg.isDirect &&
    (pkg.ecosystem === 'npm' || pkg.ecosystem === 'nuget') &&
    (pkg.semVerJump === 'Major' ||
      pkg.breakingChanges.length > 0 ||
      pkg.securityAdvisories.length > 0)
  );
}

/**
 * Classifies reachability evidence for display in tables and detail drawers.
 */
export function getUsageReachabilityStatus(
  pkg: PackageAnalysisResult,
  usageScanAvailable: boolean,
): UsageReachabilityStatus {
  if (pkg.usageLocations.length > 0) {
    return 'imported';
  }
  if (usageScanAvailable && isUsageScanEligible(pkg)) {
    return 'no-direct-imports';
  }
  return 'not-scanned';
}

export function isPackageDeprecated(pkg: PackageAnalysisResult): boolean {
  return Boolean(pkg.health?.isDeprecated);
}

export function isPackageStale(pkg: PackageAnalysisResult): boolean {
  return Boolean(pkg.health?.isStale);
}

export function isPackageArchived(pkg: PackageAnalysisResult): boolean {
  return pkg.health?.isArchived === true;
}

export function hasPackageHealthSignals(pkg: PackageAnalysisResult): boolean {
  const health = pkg.health;
  if (!health) {
    return false;
  }
  return Boolean(
    health.isDeprecated ||
      health.isArchived === true ||
      health.isStale ||
      (health.openSsfScore !== null && health.openSsfScore !== undefined),
  );
}

export function getHealthSortValue(pkg: PackageAnalysisResult): number {
  const health = pkg.health;
  if (!health) {
    return 0;
  }

  let value = 0;
  if (health.isDeprecated) {
    value += 400;
  }
  if (health.isArchived === true) {
    value += 200;
  }
  if (health.isStale) {
    value += 100;
  }
  if (health.openSsfScore !== null && health.openSsfScore !== undefined) {
    value += Math.max(0, Math.round((10 - health.openSsfScore) * 5));
  }
  return value;
}

export function getScorecardBadgeStyle(score: number): string {
  if (score >= 7) {
    return 'bg-emerald-50 text-emerald-700 ring-emerald-600/20';
  }
  if (score >= 4) {
    return 'bg-amber-50 text-amber-800 ring-amber-600/20';
  }
  return 'bg-rose-50 text-rose-700 ring-rose-600/20';
}

export function formatPublishedDate(iso?: string | null): string | null {
  if (!iso) {
    return null;
  }
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return null;
  }
  return date.toISOString().slice(0, 10);
}

/**
 * Returns true if any dashboard filter is currently narrowing results.
 */
export function isAdvisoryKev(advisory: SecurityAdvisory): boolean {
  return advisory.isKnownExploited === true;
}

export function hasKevAdvisory(pkg: PackageAnalysisResult): boolean {
  return pkg.securityAdvisories.some(isAdvisoryKev);
}

export function getKevPackageCount(packages: PackageAnalysisResult[]): number {
  return packages.filter(hasKevAdvisory).length;
}

export function getKevAdvisoryCount(packages: PackageAnalysisResult[]): number {
  const ids = new Set<string>();
  for (const pkg of packages) {
    for (const advisory of pkg.securityAdvisories) {
      if (isAdvisoryKev(advisory)) {
        ids.add(advisory.id);
      }
    }
  }
  return ids.size;
}

export function getMaxEpssAdvisory(pkg: PackageAnalysisResult): SecurityAdvisory | null {
  let best: SecurityAdvisory | null = null;
  for (const advisory of pkg.securityAdvisories) {
    if (
      advisory.epssScore === null ||
      advisory.epssScore === undefined ||
      Number.isNaN(advisory.epssScore)
    ) {
      continue;
    }
    if (
      best === null ||
      best.epssScore === null ||
      best.epssScore === undefined ||
      advisory.epssScore > best.epssScore
    ) {
      best = advisory;
    }
  }
  return best;
}

export function getMaxEpssScore(pkg: PackageAnalysisResult): number | null {
  const best = getMaxEpssAdvisory(pkg);
  return best?.epssScore ?? null;
}

export function getPeakEpssScore(packages: PackageAnalysisResult[]): number | null {
  let peak: number | null = null;
  for (const pkg of packages) {
    const score = getMaxEpssScore(pkg);
    if (score !== null && (peak === null || score > peak)) {
      peak = score;
    }
  }
  return peak;
}

export function formatEpssPercent(score?: number | null): string | null {
  if (score === null || score === undefined || Number.isNaN(score)) {
    return null;
  }
  if (score === 0) {
    return '0.0%';
  }
  if (score > 0 && score < 0.001) {
    return '<0.1%';
  }
  return `${(score * 100).toFixed(1)}%`;
}

export function formatEpssPercentile(percentile?: number | null): string | null {
  if (percentile === null || percentile === undefined || Number.isNaN(percentile)) {
    return null;
  }
  return `${(percentile * 100).toFixed(1)}%`;
}

export function getEpssBadgeStyle(score: number): string {
  if (score >= 0.5) {
    return 'bg-rose-50 text-rose-700 ring-rose-600/20';
  }
  if (score >= 0.1) {
    return 'bg-amber-50 text-amber-800 ring-amber-600/20';
  }
  return 'bg-slate-100 text-slate-700 ring-slate-500/20';
}

export function hasActiveFilters(filters: DashboardFilters): boolean {
  return (
    filters.searchQuery.trim().length > 0 ||
    filters.riskTierFilter !== null ||
    filters.cveSeverityFilter !== null ||
    Boolean(filters.projectFilter) ||
    filters.quickWinsOnly ||
    filters.upgradeableOnly ||
    filters.directOnly ||
    filters.hasCvesOnly ||
    Boolean(filters.kevOnly) ||
    Boolean(filters.usedInCodeOnly) ||
    Boolean(filters.deprecatedOnly) ||
    Boolean(filters.staleOnly) ||
    Boolean(filters.archivedOnly)
  );
}

/**
 * Applies all unified dashboard cross-filters consistently.
 */
export function filterPackages(
  packages: PackageAnalysisResult[],
  filters: DashboardFilters,
): PackageAnalysisResult[] {
  const normalizedQuery = filters.searchQuery.trim().toLowerCase();

  return packages.filter((pkg) => {
    if (filters.projectFilter && pkg.manifestId !== filters.projectFilter) {
      return false;
    }
    if (normalizedQuery && !pkg.name.toLowerCase().includes(normalizedQuery)) {
      return false;
    }
    if (filters.riskTierFilter !== null && pkg.riskLevel !== filters.riskTierFilter) {
      return false;
    }
    if (
      filters.cveSeverityFilter !== null &&
      getHighestAdvisorySeverity(pkg) !== filters.cveSeverityFilter
    ) {
      return false;
    }
    if (filters.quickWinsOnly && !isQuickWin(pkg)) {
      return false;
    }
    if (filters.upgradeableOnly && pkg.semVerJump === 'None') {
      return false;
    }
    if (filters.directOnly && !pkg.isDirect) {
      return false;
    }
    if (filters.hasCvesOnly && pkg.securityAdvisories.length === 0) {
      return false;
    }
    if (filters.kevOnly && !hasKevAdvisory(pkg)) {
      return false;
    }
    if (filters.usedInCodeOnly && !isUsedInCode(pkg)) {
      return false;
    }
    if (filters.deprecatedOnly && !isPackageDeprecated(pkg)) {
      return false;
    }
    if (filters.staleOnly && !isPackageStale(pkg)) {
      return false;
    }
    if (filters.archivedOnly && !isPackageArchived(pkg)) {
      return false;
    }
    return true;
  });
}

export function computeSummaryForPackages(packages: PackageAnalysisResult[]): AnalysisSummary {
  const riskCounts: Record<RiskLevel, number> = {
    Critical: 0,
    High: 0,
    Medium: 0,
    Low: 0,
  };

  let upgradeablePackages = 0;
  const fixedAdvisoryIds = new Set<string>();

  for (const pkg of packages) {
    riskCounts[pkg.riskLevel] = (riskCounts[pkg.riskLevel] ?? 0) + 1;
    if (pkg.semVerJump !== 'None') {
      upgradeablePackages += 1;
      for (const adv of pkg.securityAdvisories) {
        if (adv.fixedInVersion) {
          fixedAdvisoryIds.add(adv.id);
        }
      }
    }
  }

  return {
    totalPackages: packages.length,
    upgradeablePackages,
    riskCounts,
    totalCvesFixedByUpgrades: fixedAdvisoryIds.size,
  };
}

export const RISK_LEVEL_STYLES: Record<
  RiskLevel,
  {
    badge: string;
    cardBase: string;
    cardActive: string;
    valueText: string;
    dot: string;
    label: string;
  }
> = {
  Critical: {
    badge: 'bg-red-50 text-red-700 ring-red-600/20',
    cardBase: 'border-slate-200 bg-white hover:border-red-300 hover:bg-red-50/40',
    cardActive: 'border-red-500 bg-red-50/70 ring-2 ring-red-500/30',
    valueText: 'text-red-700',
    dot: 'bg-red-500',
    label: 'Critical',
  },
  High: {
    badge: 'bg-orange-50 text-orange-700 ring-orange-600/20',
    cardBase: 'border-slate-200 bg-white hover:border-orange-300 hover:bg-orange-50/40',
    cardActive: 'border-orange-500 bg-orange-50/70 ring-2 ring-orange-500/30',
    valueText: 'text-orange-700',
    dot: 'bg-orange-500',
    label: 'High',
  },
  Medium: {
    badge: 'bg-amber-50 text-amber-800 ring-amber-600/20',
    cardBase: 'border-slate-200 bg-white hover:border-amber-300 hover:bg-amber-50/40',
    cardActive: 'border-amber-500 bg-amber-50/70 ring-2 ring-amber-500/30',
    valueText: 'text-amber-700',
    dot: 'bg-amber-500',
    label: 'Medium',
  },
  Low: {
    badge: 'bg-emerald-50 text-emerald-700 ring-emerald-600/20',
    cardBase: 'border-slate-200 bg-white hover:border-emerald-300 hover:bg-emerald-50/40',
    cardActive: 'border-emerald-500 bg-emerald-50/70 ring-2 ring-emerald-500/30',
    valueText: 'text-emerald-700',
    dot: 'bg-emerald-500',
    label: 'Low',
  },
};

export const ADVISORY_SEVERITY_STYLES: Record<
  AdvisorySeverity | 'None',
  {
    badge: string;
    headerText: string;
  }
> = {
  Critical: {
    badge: 'bg-red-50 text-red-700 ring-red-600/20',
    headerText: 'text-red-700',
  },
  High: {
    badge: 'bg-orange-50 text-orange-700 ring-orange-600/20',
    headerText: 'text-orange-700',
  },
  Medium: {
    badge: 'bg-amber-50 text-amber-800 ring-amber-600/20',
    headerText: 'text-amber-700',
  },
  Low: {
    badge: 'bg-sky-50 text-sky-700 ring-sky-600/20',
    headerText: 'text-sky-700',
  },
  Unknown: {
    badge: 'bg-slate-100 text-slate-700 ring-slate-500/20',
    headerText: 'text-slate-600',
  },
  None: {
    badge: 'bg-slate-50 text-slate-500 ring-slate-400/20',
    headerText: 'text-slate-500',
  },
};

export const SEMVER_JUMP_STYLES: Record<SemVerJump, string> = {
  Major: 'bg-red-50 text-red-700 ring-red-600/20',
  Minor: 'bg-blue-50 text-blue-700 ring-blue-600/20',
  Patch: 'bg-emerald-50 text-emerald-700 ring-emerald-600/20',
  Prerelease: 'bg-purple-50 text-purple-700 ring-purple-600/20',
  None: 'bg-slate-100 text-slate-600 ring-slate-500/20',
};
