import { Fragment, useEffect, useId, useMemo, useRef, useState } from 'react';
import {
  createColumnHelper,
  flexRender,
  getCoreRowModel,
  getSortedRowModel,
  type SortingState,
  useReactTable,
} from '@tanstack/react-table';
import {
  AlertOctagon,
  ArrowDown,
  ArrowRight,
  ArrowUp,
  ArrowUpCircle,
  ArrowUpDown,
  Check,
  CheckCircle2,
  Copy,
  FileCode2,
  FolderGit2,
  GitBranch,
  Info,
  Layers,
  Loader2,
  PackageSearch,
  Search,
  ShieldAlert,
  Sparkles,
  X,
} from 'lucide-react';
import type {
  PackageAnalysisResult,
  ProjectAnalysisSummary,
  RiskLevel,
} from '../types/analysis';
import {
  ADVISORY_SEVERITY_STYLES,
  type CveSeverityBucket,
  filterPackages,
  formatEpssPercent,
  formatEpssPercentile,
  formatPublishedDate,
  getEpssBadgeStyle,
  getHighestAdvisorySeverity,
  getMaxEpssAdvisory,
  getMaxEpssScore,
  getScorecardBadgeStyle,
  getSecurityImpactSortValue,
  getSemVerJumpSortValue,
  getUsageFileCount,
  getUsageReachabilityStatus,
  hasActiveFilters,
  hasCompatibleSteppingStone,
  hasKevAdvisory,
  hasPackageHealthSignals,
  isQuickWin,
  RISK_LEVEL_STYLES,
  SEMVER_JUMP_STYLES,
} from '../utils/risk';

export interface DependencyTableProps {
  packages: PackageAnalysisResult[];
  projects?: ProjectAnalysisSummary[];
  projectFilter?: string | null;
  onProjectFilterChange?: (manifestId: string | null) => void;
  searchQuery: string;
  riskTierFilter: RiskLevel | null;
  cveSeverityFilter: CveSeverityBucket | null;
  quickWinsOnly: boolean;
  upgradeableOnly: boolean;
  directOnly: boolean;
  hasCvesOnly: boolean;
  kevOnly?: boolean;
  usedInCodeOnly?: boolean;
  deprecatedOnly?: boolean;
  staleOnly?: boolean;
  archivedOnly?: boolean;
  usageScanAvailable?: boolean;
  selectedPackageId: string | null;
  onSearchChange: (value: string) => void;
  onToggleUpgradeable: () => void;
  onToggleDirect: () => void;
  onToggleHasCves: () => void;
  onToggleKev?: () => void;
  onToggleUsedInCode?: () => void;
  onToggleDeprecated?: () => void;
  onToggleStale?: () => void;
  onToggleArchived?: () => void;
  onSelectAllChip: () => void;
  onClearRiskFilter: () => void;
  onClearCveFilter: () => void;
  onClearQuickWins: () => void;
  onClearKev?: () => void;
  onClearUsedInCode?: () => void;
  onClearAllFilters: () => void;
  onSelectPackage: (pkg: PackageAnalysisResult) => void;
  canUpdatePackages?: boolean;
  updatingPackageIds?: ReadonlySet<string>;
  onUpdatePackages?: (packages: PackageAnalysisResult[]) => void | Promise<void>;
  onCopyPrDescription?: (packages: PackageAnalysisResult[]) => void | Promise<void>;
  prCopyStatus?: 'idle' | 'copied' | 'error';
  onCreateBranchForSelection?: (packages: PackageAnalysisResult[]) => void;
}

function getPreferredTargetVersion(pkg: PackageAnalysisResult): string {
  return pkg.latestCompatibleVersion ?? pkg.latestVersion;
}

function isPackageUpdatable(pkg: PackageAnalysisResult): boolean {
  return pkg.semVerJump !== 'None' && pkg.currentVersion !== getPreferredTargetVersion(pkg);
}

const columnHelper = createColumnHelper<PackageAnalysisResult>();

const DEFAULT_SORT: SortingState = [
  { id: 'riskScore', desc: true },
  { id: 'isDirect', desc: true },
];

export function DependencyTable({
  packages,
  projects,
  projectFilter = null,
  onProjectFilterChange,
  searchQuery,
  riskTierFilter,
  cveSeverityFilter,
  quickWinsOnly,
  upgradeableOnly,
  directOnly,
  hasCvesOnly,
  kevOnly = false,
  usedInCodeOnly = false,
  deprecatedOnly = false,
  staleOnly = false,
  archivedOnly = false,
  usageScanAvailable = false,
  selectedPackageId,
  onSearchChange,
  onToggleUpgradeable,
  onToggleDirect,
  onToggleHasCves,
  onToggleKev,
  onToggleUsedInCode,
  onToggleDeprecated,
  onToggleStale,
  onToggleArchived,
  onSelectAllChip,
  onClearRiskFilter,
  onClearCveFilter,
  onClearQuickWins,
  onClearKev,
  onClearUsedInCode,
  onClearAllFilters,
  onSelectPackage,
  canUpdatePackages = false,
  updatingPackageIds,
  onUpdatePackages,
  onCopyPrDescription,
  prCopyStatus = 'idle',
  onCreateBranchForSelection,
}: DependencyTableProps) {
  const [sorting, setSorting] = useState<SortingState>(DEFAULT_SORT);
  const [checkedIds, setCheckedIds] = useState<Set<string>>(() => new Set());
  const [groupByProject, setGroupByProject] = useState(false);
  const selectAllRef = useRef<HTMLInputElement>(null);
  const epssTooltipId = useId();

  const hasMultipleProjects = Boolean(projects && projects.length > 1);
  const selectedProjectSummary = useMemo(
    () =>
      projectFilter && projects
        ? projects.find((p) => p.manifestId === projectFilter) ?? null
        : null,
    [projectFilter, projects],
  );

  const filters = useMemo(
    () => ({
      searchQuery,
      riskTierFilter,
      cveSeverityFilter,
      projectFilter,
      quickWinsOnly,
      upgradeableOnly,
      directOnly,
      hasCvesOnly,
      kevOnly,
      usedInCodeOnly,
      deprecatedOnly,
      staleOnly,
      archivedOnly,
    }),
    [
      searchQuery,
      riskTierFilter,
      cveSeverityFilter,
      projectFilter,
      quickWinsOnly,
      upgradeableOnly,
      directOnly,
      hasCvesOnly,
      kevOnly,
      usedInCodeOnly,
      deprecatedOnly,
      staleOnly,
      archivedOnly,
    ],
  );

  const anyFilterActive = hasActiveFilters(filters);

  const filteredPackages = useMemo(
    () => filterPackages(packages, filters),
    [packages, filters],
  );

  // Determine optional column visibility from the full package list so columns do not flicker under filters.
  const showEpssColumn = useMemo(
    () => packages.some((pkg) => hasKevAdvisory(pkg) || getMaxEpssScore(pkg) !== null),
    [packages],
  );

  const showUpdateControls = Boolean(onUpdatePackages);

  const updatablePackagesById = useMemo(() => {
    const map = new Map<string, PackageAnalysisResult>();
    for (const pkg of packages) {
      if (isPackageUpdatable(pkg)) {
        map.set(pkg.id, pkg);
      }
    }
    return map;
  }, [packages]);

  const selectedPackages = useMemo(() => {
    const list: PackageAnalysisResult[] = [];
    for (const id of checkedIds) {
      const pkg = updatablePackagesById.get(id);
      if (pkg) {
        list.push(pkg);
      }
    }
    return list;
  }, [checkedIds, updatablePackagesById]);

  const visibleUpdatablePackages = useMemo(
    () => filteredPackages.filter(isPackageUpdatable),
    [filteredPackages],
  );

  const visibleCheckedCount = useMemo(
    () => visibleUpdatablePackages.filter((pkg) => checkedIds.has(pkg.id)).length,
    [visibleUpdatablePackages, checkedIds],
  );

  const allVisibleSelected =
    visibleUpdatablePackages.length > 0 &&
    visibleCheckedCount === visibleUpdatablePackages.length;

  const someVisibleSelected =
    visibleCheckedCount > 0 && visibleCheckedCount < visibleUpdatablePackages.length;

  useEffect(() => {
    if (selectAllRef.current) {
      selectAllRef.current.indeterminate = someVisibleSelected;
    }
  }, [someVisibleSelected]);

  const isAnyUpdating = (updatingPackageIds?.size ?? 0) > 0;

  const toggleSelectAllVisible = () => {
    setCheckedIds((prev) => {
      const next = new Set(prev);
      if (allVisibleSelected) {
        for (const pkg of visibleUpdatablePackages) {
          next.delete(pkg.id);
        }
      } else {
        for (const pkg of visibleUpdatablePackages) {
          next.add(pkg.id);
        }
      }
      return next;
    });
  };

  const toggleSelectOne = (pkgId: string) => {
    setCheckedIds((prev) => {
      const next = new Set(prev);
      if (next.has(pkgId)) {
        next.delete(pkgId);
      } else {
        next.add(pkgId);
      }
      return next;
    });
  };

  const handleUpdateSelected = () => {
    if (!onUpdatePackages || selectedPackages.length === 0 || !canUpdatePackages || isAnyUpdating) {
      return;
    }
    void onUpdatePackages(selectedPackages);
  };

  const columns = useMemo(
    () => [
      columnHelper.display({
        id: 'select',
        enableSorting: false,
        header: () => (
          <input
            ref={selectAllRef}
            type="checkbox"
            checked={allVisibleSelected}
            disabled={!canUpdatePackages || visibleUpdatablePackages.length === 0 || isAnyUpdating}
            onChange={toggleSelectAllVisible}
            aria-label="Select all upgradeable packages"
            title={
              !canUpdatePackages
                ? 'Attach a local repository path to select packages for update'
                : 'Select all visible upgradeable packages'
            }
            className="h-4 w-4 rounded border-slate-300 text-blue-600 accent-blue-600 focus:ring-2 focus:ring-blue-500 disabled:cursor-not-allowed disabled:opacity-40"
          />
        ),
        cell: (info) => {
          const pkg = info.row.original;
          const updatable = isPackageUpdatable(pkg);
          const checked = updatable && checkedIds.has(pkg.id);
          return (
            <input
              type="checkbox"
              checked={checked}
              disabled={!canUpdatePackages || !updatable || isAnyUpdating}
              onClick={(event) => event.stopPropagation()}
              onChange={() => toggleSelectOne(pkg.id)}
              aria-label={`Select ${pkg.name}`}
              title={
                !canUpdatePackages
                  ? 'Attach a local repository path to update packages'
                  : !updatable
                    ? `${pkg.name} is already up to date`
                    : `Select ${pkg.name} for update`
              }
              className="h-4 w-4 rounded border-slate-300 text-blue-600 accent-blue-600 focus:ring-2 focus:ring-blue-500 disabled:cursor-not-allowed disabled:opacity-40"
            />
          );
        },
      }),
      columnHelper.accessor('name', {
        id: 'name',
        header: 'Package',
        cell: (info) => {
          const pkg = info.row.original;
          const quickWin = isQuickWin(pkg);
          const health = pkg.health;
          const publishedLabel = formatPublishedDate(health?.publishedAtUtc);
          return (
            <div className="min-w-[150px] max-w-[280px] space-y-1">
              <div className="flex flex-wrap items-center gap-1.5">
                <span className="font-mono text-sm font-semibold text-slate-900">
                  {pkg.name}
                </span>
                {quickWin && (
                  <span
                    className="inline-flex items-center gap-0.5 rounded bg-emerald-50 px-1.5 py-0.5 text-[10px] font-semibold text-emerald-700 ring-1 ring-inset ring-emerald-600/20"
                    title="Quick Win: low-risk upgradeable package with security advisory"
                  >
                    <Sparkles className="h-2.5 w-2.5" aria-hidden="true" />
                    Quick Win
                  </span>
                )}
              </div>
              <div className="flex flex-wrap items-center gap-1">
                {pkg.projectName && (
                  <span
                    className={`inline-flex items-center gap-0.5 rounded px-1.5 py-0.5 text-[10px] font-semibold ring-1 ring-inset ${
                      pkg.ecosystem === 'npm'
                        ? 'bg-amber-50 text-amber-800 ring-amber-600/20'
                        : pkg.ecosystem === 'nuget'
                          ? 'bg-indigo-50 text-indigo-700 ring-indigo-600/20'
                          : 'bg-sky-50 text-sky-700 ring-sky-600/20'
                    }`}
                    title={pkg.manifestFile ?? pkg.projectName}
                  >
                    <FolderGit2 className="h-2.5 w-2.5" aria-hidden="true" />
                    {pkg.projectName}
                  </span>
                )}
                <span
                  className={`inline-flex items-center rounded px-1.5 py-0.5 text-[10px] font-semibold uppercase tracking-wide ring-1 ring-inset ${
                    pkg.isDirect
                      ? 'bg-blue-50 text-blue-700 ring-blue-600/20'
                      : 'bg-slate-100 text-slate-600 ring-slate-500/20'
                  }`}
                >
                  {pkg.isDirect ? 'Direct' : 'Transitive'}
                </span>
                {(pkg.scope === 'dev' || pkg.scope === 'test') && (
                  <span className="inline-flex items-center rounded bg-violet-50 px-1.5 py-0.5 text-[10px] font-semibold uppercase tracking-wide text-violet-700 ring-1 ring-inset ring-violet-600/20">
                    {pkg.scope}
                  </span>
                )}
                {health && hasPackageHealthSignals(pkg) && (
                  <>
                    {health.isDeprecated && (
                      <span
                        className="inline-flex items-center rounded bg-rose-50 px-1.5 py-0.5 text-[10px] font-semibold text-rose-700 ring-1 ring-inset ring-rose-600/20"
                        title={health.deprecationMessage ?? 'Deprecated package'}
                      >
                        Deprecated
                      </span>
                    )}
                    {health.isArchived === true && (
                      <span
                        className="inline-flex items-center rounded bg-slate-200 px-1.5 py-0.5 text-[10px] font-semibold text-slate-700 ring-1 ring-inset ring-slate-400/30"
                        title="GitHub repository is archived"
                      >
                        Archived
                      </span>
                    )}
                    {health.isStale && (
                      <span
                        className="inline-flex items-center rounded bg-amber-50 px-1.5 py-0.5 text-[10px] font-semibold text-amber-800 ring-1 ring-inset ring-amber-600/20"
                        title={
                          publishedLabel
                            ? `Last published ${publishedLabel}`
                            : 'Package has not published a release recently'
                        }
                      >
                        Stale
                      </span>
                    )}
                    {health.openSsfScore !== null && health.openSsfScore !== undefined && (
                      <span
                        className={`inline-flex items-center rounded px-1.5 py-0.5 text-[10px] font-semibold tabular-nums ring-1 ring-inset ${getScorecardBadgeStyle(health.openSsfScore)}`}
                        title={`OpenSSF Scorecard: ${health.openSsfScore.toFixed(1)}/10`}
                      >
                        Scorecard {health.openSsfScore.toFixed(1)}/10
                      </span>
                    )}
                  </>
                )}
              </div>
              {health?.isDeprecated && (
                <p
                  className="max-w-xs truncate text-[11px] font-medium text-rose-700"
                  title={health.deprecationMessage ?? 'Deprecated package'}
                >
                  Deprecated: {health.deprecationMessage ?? 'This package is deprecated.'}
                  {health.alternatePackage &&
                  !(health.deprecationMessage ?? '')
                    .toLowerCase()
                    .includes(health.alternatePackage.toLowerCase())
                    ? ` · Use ${health.alternatePackage}`
                    : ''}
                </p>
              )}
            </div>
          );
        },
      }),
      columnHelper.accessor((row) => getSemVerJumpSortValue(row), {
        id: 'versionDelta',
        header: 'Version',
        cell: (info) => {
          const pkg = info.row.original;
          const isUpToDate =
            pkg.semVerJump === 'None' && pkg.currentVersion === pkg.latestVersion;
          const showCompatible = hasCompatibleSteppingStone(pkg);

          return (
            <div className="min-w-[125px] space-y-1">
              <div className="flex flex-wrap items-center gap-1 font-mono text-xs">
                <span className="text-slate-700">{pkg.currentVersion}</span>
                {!isUpToDate && (
                  <>
                    <ArrowRight
                      className="h-3 w-3 shrink-0 text-slate-400"
                      aria-hidden="true"
                    />
                    <span className="font-semibold text-slate-900">
                      {pkg.latestVersion}
                    </span>
                  </>
                )}
              </div>
              <div className="flex flex-wrap items-center gap-1.5">
                <span
                  className={`inline-flex items-center rounded px-1.5 py-0.5 font-sans text-[10px] font-semibold ring-1 ring-inset ${SEMVER_JUMP_STYLES[pkg.semVerJump]}`}
                >
                  {pkg.semVerJump === 'None' ? 'Up to date' : pkg.semVerJump}
                </span>
                {showCompatible && (
                  <span
                    className="text-[11px] text-amber-700"
                    title="Highest version compatible with your target runtime"
                  >
                    Compatible:{' '}
                    <span className="font-mono font-semibold">
                      {pkg.latestCompatibleVersion}
                    </span>
                  </span>
                )}
              </div>
            </div>
          );
        },
      }),
      columnHelper.accessor('riskScore', {
        id: 'riskScore',
        header: 'Upgrade Risk',
        cell: (info) => {
          const pkg = info.row.original;
          const style = RISK_LEVEL_STYLES[pkg.riskLevel];
          const breakingCount = pkg.breakingChanges.length;
          const fileCount = getUsageFileCount(pkg);
          const totalHits = pkg.usageLocations.length;
          const reachabilityStatus = getUsageReachabilityStatus(pkg, usageScanAvailable);
          const hasVulnerabilities = pkg.securityAdvisories.length > 0;
          return (
            <div className="space-y-1 whitespace-nowrap">
              <div className="flex items-center gap-2">
                <span
                  className={`inline-flex items-center gap-1 rounded-full px-2.5 py-0.5 text-xs font-semibold ring-1 ring-inset ${style.badge}`}
                >
                  <span
                    className={`h-1.5 w-1.5 rounded-full ${style.dot}`}
                    aria-hidden="true"
                  />
                  {pkg.riskLevel}
                </span>
                <span className="font-mono text-xs font-semibold tabular-nums text-slate-700">
                  {pkg.riskScore}
                </span>
              </div>
              {(breakingCount > 0 || reachabilityStatus !== 'not-scanned') && (
                <div className="flex flex-wrap items-center gap-1">
                  {breakingCount > 0 && (
                    <span
                      className="inline-flex items-center gap-0.5 rounded bg-amber-50 px-1.5 py-0.5 text-[10px] font-semibold tabular-nums text-amber-800 ring-1 ring-inset ring-amber-600/20"
                      title={`${breakingCount} documented breaking ${breakingCount === 1 ? 'change' : 'changes'}`}
                    >
                      <AlertOctagon className="h-2.5 w-2.5 text-amber-600" aria-hidden="true" />
                      {breakingCount} breaking
                    </span>
                  )}
                  {reachabilityStatus === 'imported' && (
                    <span
                      className={`inline-flex items-center gap-1 rounded px-1.5 py-0.5 text-[10px] font-semibold ring-1 ring-inset ${
                        hasVulnerabilities
                          ? 'bg-indigo-50 text-indigo-800 ring-indigo-600/25'
                          : 'bg-slate-100 text-slate-700 ring-slate-500/20'
                      }`}
                      title={`Imported in repo: ${totalHits} match${totalHits === 1 ? '' : 'es'} across ${fileCount} file${fileCount === 1 ? '' : 's'}`}
                    >
                      <FileCode2
                        className={`h-2.5 w-2.5 ${hasVulnerabilities ? 'text-indigo-600' : 'text-slate-500'}`}
                        aria-hidden="true"
                      />
                      <span>Imported in repo</span>
                      <span className="font-mono tabular-nums opacity-80">
                        {fileCount} {fileCount === 1 ? 'file' : 'files'}
                      </span>
                    </span>
                  )}
                  {reachabilityStatus === 'no-direct-imports' && (
                    <span
                      className="inline-flex items-center gap-0.5 rounded bg-slate-50 px-1.5 py-0.5 text-[10px] font-medium text-slate-500 ring-1 ring-inset ring-slate-400/25"
                      title="No direct imports found in scanned source files. Caveat: transitive dependencies, indirect calls, dynamic imports, or reflection may still invoke this package."
                    >
                      No direct imports found
                    </span>
                  )}
                </div>
              )}
            </div>
          );
        },
      }),
      columnHelper.accessor((row) => getSecurityImpactSortValue(row), {
        id: 'securityImpact',
        header: 'Security',
        cell: (info) => {
          const pkg = info.row.original;
          const count = pkg.securityAdvisories.length;
          if (count === 0) {
            return <span className="text-xs text-slate-400">None</span>;
          }

          const highest = getHighestAdvisorySeverity(pkg);
          const sevStyle = ADVISORY_SEVERITY_STYLES[highest];
          const isKev = hasKevAdvisory(pkg);

          return (
            <div className="space-y-1 whitespace-nowrap">
              <div className="flex items-center gap-1.5">
                <span className="inline-flex items-center gap-1 rounded bg-slate-100 px-1.5 py-0.5 text-xs font-semibold tabular-nums text-slate-800">
                  <ShieldAlert className="h-3 w-3 text-rose-500" aria-hidden="true" />
                  {count} {count === 1 ? 'CVE' : 'CVEs'}
                </span>
                <span
                  className={`inline-flex items-center rounded px-1.5 py-0.5 text-[10px] font-semibold ring-1 ring-inset ${sevStyle.badge}`}
                >
                  {highest}
                </span>
              </div>
              {isKev && (
                <div>
                  <span
                    className="inline-flex items-center rounded bg-red-700 px-1.5 py-0.5 text-[10px] font-bold uppercase tracking-wide text-white"
                    title="Actively exploited in the wild (CISA KEV)"
                  >
                    CISA KEV
                  </span>
                </div>
              )}
            </div>
          );
        },
      }),
      columnHelper.accessor((row) => getMaxEpssScore(row) ?? -1, {
        id: 'epss',
        header: 'EPSS',
        cell: (info) => {
          const pkg = info.row.original;
          const maxAdv = getMaxEpssAdvisory(pkg);
          const isKev = hasKevAdvisory(pkg);
          const scoreLabel = formatEpssPercent(maxAdv?.epssScore);
          const pctLabel = formatEpssPercentile(maxAdv?.epssPercentile);

          if (scoreLabel === null) {
            if (isKev) {
              return (
                <span
                  className="inline-flex items-center rounded bg-red-700 px-1.5 py-0.5 text-[10px] font-bold uppercase tracking-wide text-white"
                  title="Actively exploited in the wild (CISA KEV)"
                >
                  CISA KEV
                </span>
              );
            }
            return <span className="text-xs text-slate-400">—</span>;
          }

          return (
            <div className="space-y-0.5 whitespace-nowrap">
              <span
                className={`inline-flex items-center rounded px-1.5 py-0.5 text-xs font-semibold tabular-nums ring-1 ring-inset ${getEpssBadgeStyle(maxAdv!.epssScore!)}`}
                title={`FIRST EPSS 30-day exploitation probability: ${scoreLabel}${pctLabel ? ` (${pctLabel} percentile)` : ''}`}
              >
                {scoreLabel}
              </span>
              {pctLabel && (
                <div className="text-[10px] tabular-nums text-slate-500">
                  {pctLabel} pct
                </div>
              )}
            </div>
          );
        },
      }),
      // Hidden tie-breaker column enabling default sort: riskScore desc, isDirect desc.
      columnHelper.accessor((row) => (row.isDirect ? 1 : 0), {
        id: 'isDirect',
        header: 'Direct',
        enableHiding: true,
      }),
      columnHelper.display({
        id: 'actions',
        header: 'Actions',
        enableSorting: false,
        cell: (info) => {
          const pkg = info.row.original;
          const updatable = isPackageUpdatable(pkg);
          if (!updatable) {
            return (
              <span className="inline-flex items-center gap-1 text-xs font-medium text-emerald-700">
                <CheckCircle2 className="h-3.5 w-3.5" aria-hidden="true" />
                Up to date
              </span>
            );
          }

          const targetVersion = getPreferredTargetVersion(pkg);
          const isRowUpdating = Boolean(updatingPackageIds?.has(pkg.id));

          return (
            <button
              type="button"
              disabled={!canUpdatePackages || isAnyUpdating}
              onClick={(event) => {
                event.stopPropagation();
                void onUpdatePackages?.([pkg]);
              }}
              aria-label={`Update ${pkg.name} to ${targetVersion}`}
              title={
                !canUpdatePackages
                  ? 'Attach a local repository path to apply package updates'
                  : `Update ${pkg.name} to ${targetVersion}`
              }
              className="inline-flex items-center gap-1.5 whitespace-nowrap rounded-lg border border-blue-200 bg-blue-50 px-2.5 py-1 text-xs font-semibold text-blue-700 transition-colors hover:border-blue-300 hover:bg-blue-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-1 disabled:cursor-not-allowed disabled:border-slate-200 disabled:bg-slate-50 disabled:text-slate-400"
            >
              {isRowUpdating ? (
                <Loader2 className="h-3.5 w-3.5 animate-spin" aria-hidden="true" />
              ) : (
                <ArrowUpCircle className="h-3.5 w-3.5" aria-hidden="true" />
              )}
              {isRowUpdating ? 'Updating...' : 'Update'}
            </button>
          );
        },
      }),
    ],
    [
      allVisibleSelected,
      canUpdatePackages,
      checkedIds,
      isAnyUpdating,
      onUpdatePackages,
      updatingPackageIds,
      usageScanAvailable,
      visibleUpdatablePackages.length,
    ],
  );

  const table = useReactTable({
    data: filteredPackages,
    columns,
    state: {
      sorting,
      columnVisibility: {
        isDirect: false,
        epss: showEpssColumn,
        select: showUpdateControls,
        actions: showUpdateControls,
      },
    },
    onSortingChange: setSorting,
    getCoreRowModel: getCoreRowModel(),
    getSortedRowModel: getSortedRowModel(),
    getRowId: (row) => row.id,
  });

  const visibleColumnCount = table.getVisibleLeafColumns().length;
  const rows = table.getRowModel().rows;

  const groupedRows = useMemo(() => {
    if (!groupByProject || !hasMultipleProjects || !projects) {
      return null;
    }

    const groups: Array<{
      project: ProjectAnalysisSummary;
      rows: typeof rows;
    }> = [];

    for (const project of projects) {
      const matching = rows.filter(
        (r) => r.original.manifestId === project.manifestId,
      );
      if (matching.length > 0) {
        groups.push({ project, rows: matching });
      }
    }

    return groups;
  }, [groupByProject, hasMultipleProjects, projects, rows]);

  return (
    <section
      aria-label="Dependency upgrade table"
      className="rounded-xl border border-slate-200 bg-white shadow-sm"
    >
      <div className="space-y-3 border-b border-slate-200 p-4">
        <div className="flex flex-col gap-3 lg:flex-row lg:items-center lg:justify-between">
          <div className="flex w-full flex-col gap-2 sm:flex-row sm:items-center lg:max-w-xl">
            <div className="relative flex-1">
              <Search
                className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-slate-400"
                aria-hidden="true"
              />
              <input
                type="search"
                value={searchQuery}
                onChange={(event) => onSearchChange(event.target.value)}
                placeholder="Search packages..."
                aria-label="Search packages"
                className="w-full rounded-lg border border-slate-300 bg-white py-2 pl-9 pr-9 text-sm text-slate-900 placeholder:text-slate-400 focus:border-blue-500 focus:outline-none focus:ring-2 focus:ring-blue-500/20"
              />
              {searchQuery && (
                <button
                  type="button"
                  onClick={() => onSearchChange('')}
                  aria-label="Clear search"
                  className="absolute right-2.5 top-1/2 -translate-y-1/2 rounded p-0.5 text-slate-400 hover:bg-slate-100 hover:text-slate-600 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                >
                  <X className="h-3.5 w-3.5" aria-hidden="true" />
                </button>
              )}
            </div>

            {hasMultipleProjects && projects && onProjectFilterChange && (
              <div className="flex items-center gap-2">
                <select
                  aria-label="Filter by project"
                  value={projectFilter ?? ''}
                  onChange={(event) =>
                    onProjectFilterChange(event.target.value || null)
                  }
                  className="rounded-lg border border-slate-300 bg-white px-2.5 py-2 text-xs font-medium text-slate-800 shadow-2xs focus:border-blue-500 focus:outline-none focus:ring-2 focus:ring-blue-500/20"
                >
                  <option value="">All Projects ({projects.length})</option>
                  {projects.map((project) => (
                    <option key={project.manifestId} value={project.manifestId}>
                      {project.projectName} ({project.summary.totalPackages})
                    </option>
                  ))}
                </select>
                <button
                  type="button"
                  onClick={() => setGroupByProject((prev) => !prev)}
                  aria-pressed={groupByProject}
                  className={`inline-flex items-center gap-1 whitespace-nowrap rounded-lg border px-2.5 py-2 text-xs font-medium transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 ${
                    groupByProject
                      ? 'border-blue-600 bg-blue-600 text-white'
                      : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
                  }`}
                >
                  <Layers className="h-3.5 w-3.5" aria-hidden="true" />
                  Group by Project
                </button>
              </div>
            )}
          </div>

          <div
            role="group"
            aria-label="Quick filter chips"
            className="flex flex-wrap items-center gap-2"
          >
            <button
              type="button"
              onClick={onSelectAllChip}
              aria-pressed={!anyFilterActive}
              className={`rounded-full border px-3 py-1 text-xs font-medium transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 ${
                !anyFilterActive
                  ? 'border-slate-900 bg-slate-900 text-white'
                  : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
              }`}
            >
              All
            </button>

            <button
              type="button"
              onClick={onToggleUpgradeable}
              aria-pressed={upgradeableOnly}
              className={`rounded-full border px-3 py-1 text-xs font-medium transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 ${
                upgradeableOnly
                  ? 'border-blue-600 bg-blue-600 text-white'
                  : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
              }`}
            >
              Upgradeable Only
            </button>

            <button
              type="button"
              onClick={onToggleDirect}
              aria-pressed={directOnly}
              className={`rounded-full border px-3 py-1 text-xs font-medium transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 ${
                directOnly
                  ? 'border-blue-600 bg-blue-600 text-white'
                  : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
              }`}
            >
              Direct Only
            </button>

            <button
              type="button"
              onClick={onToggleHasCves}
              aria-pressed={hasCvesOnly}
              className={`rounded-full border px-3 py-1 text-xs font-medium transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 ${
                hasCvesOnly
                  ? 'border-rose-600 bg-rose-600 text-white'
                  : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
              }`}
            >
              Has CVEs
            </button>

            {onToggleKev && (
              <button
                type="button"
                onClick={onToggleKev}
                aria-pressed={kevOnly}
                className={`rounded-full border px-3 py-1 text-xs font-medium transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-red-500 ${
                  kevOnly
                    ? 'border-red-700 bg-red-700 text-white'
                    : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
                }`}
              >
                CISA KEV
              </button>
            )}

            {onToggleUsedInCode && (
              <button
                type="button"
                onClick={onToggleUsedInCode}
                aria-pressed={usedInCodeOnly}
                className={`rounded-full border px-3 py-1 text-xs font-medium transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-indigo-500 ${
                  usedInCodeOnly
                    ? 'border-indigo-600 bg-indigo-600 text-white'
                    : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
                }`}
              >
                Used in code
              </button>
            )}

            {onToggleDeprecated && (
              <button
                type="button"
                onClick={onToggleDeprecated}
                aria-pressed={deprecatedOnly}
                className={`rounded-full border px-3 py-1 text-xs font-medium transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-rose-500 ${
                  deprecatedOnly
                    ? 'border-rose-600 bg-rose-600 text-white'
                    : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
                }`}
              >
                Deprecated
              </button>
            )}

            {onToggleStale && (
              <button
                type="button"
                onClick={onToggleStale}
                aria-pressed={staleOnly}
                className={`rounded-full border px-3 py-1 text-xs font-medium transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-amber-500 ${
                  staleOnly
                    ? 'border-amber-600 bg-amber-600 text-white'
                    : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
                }`}
              >
                Stale
              </button>
            )}

            {onToggleArchived && (
              <button
                type="button"
                onClick={onToggleArchived}
                aria-pressed={archivedOnly}
                className={`rounded-full border px-3 py-1 text-xs font-medium transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-slate-500 ${
                  archivedOnly
                    ? 'border-slate-700 bg-slate-700 text-white'
                    : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
                }`}
              >
                Archived
              </button>
            )}
          </div>
        </div>

        <div className="flex flex-wrap items-center justify-between gap-2 text-xs text-slate-600">
          <div className="flex flex-wrap items-center gap-2">
            <span>
              Showing{' '}
              <span className="font-semibold tabular-nums text-slate-900">
                {filteredPackages.length}
              </span>{' '}
              of{' '}
              <span className="font-semibold tabular-nums text-slate-900">
                {packages.length}
              </span>{' '}
              {packages.length === 1 ? 'package' : 'packages'}
            </span>

            {selectedProjectSummary && onProjectFilterChange && (
              <span className="inline-flex items-center gap-1 rounded-full border border-blue-300 bg-blue-50 px-2.5 py-0.5 text-[11px] font-medium text-blue-800">
                Project: {selectedProjectSummary.projectName}
                <button
                  type="button"
                  onClick={() => onProjectFilterChange(null)}
                  aria-label={`Remove project filter ${selectedProjectSummary.projectName}`}
                  className="rounded-full p-0.5 hover:bg-blue-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                >
                  <X className="h-3 w-3" aria-hidden="true" />
                </button>
              </span>
            )}

            {riskTierFilter && (
              <span className="inline-flex items-center gap-1 rounded-full border border-slate-300 bg-slate-100 px-2.5 py-0.5 text-[11px] font-medium text-slate-800">
                Risk: {riskTierFilter}
                <button
                  type="button"
                  onClick={onClearRiskFilter}
                  aria-label={`Remove risk filter ${riskTierFilter}`}
                  className="rounded-full p-0.5 hover:bg-slate-200 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                >
                  <X className="h-3 w-3" aria-hidden="true" />
                </button>
              </span>
            )}

            {cveSeverityFilter && (
              <span className="inline-flex items-center gap-1 rounded-full border border-slate-300 bg-slate-100 px-2.5 py-0.5 text-[11px] font-medium text-slate-800">
                CVE: {cveSeverityFilter === 'None' ? 'No CVEs' : cveSeverityFilter}
                <button
                  type="button"
                  onClick={onClearCveFilter}
                  aria-label={`Remove CVE filter ${cveSeverityFilter}`}
                  className="rounded-full p-0.5 hover:bg-slate-200 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                >
                  <X className="h-3 w-3" aria-hidden="true" />
                </button>
              </span>
            )}

            {quickWinsOnly && (
              <span className="inline-flex items-center gap-1 rounded-full border border-emerald-300 bg-emerald-50 px-2.5 py-0.5 text-[11px] font-medium text-emerald-800">
                Quick Wins Only
                <button
                  type="button"
                  onClick={onClearQuickWins}
                  aria-label="Remove Quick Wins filter"
                  className="rounded-full p-0.5 hover:bg-emerald-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-emerald-500"
                >
                  <X className="h-3 w-3" aria-hidden="true" />
                </button>
              </span>
            )}

            {kevOnly && (
              <span className="inline-flex items-center gap-1 rounded-full border border-red-300 bg-red-50 px-2.5 py-0.5 text-[11px] font-medium text-red-800">
                CISA KEV Only
                {onClearKev && (
                  <button
                    type="button"
                    onClick={onClearKev}
                    aria-label="Remove CISA KEV filter"
                    className="rounded-full p-0.5 hover:bg-red-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-red-500"
                  >
                    <X className="h-3 w-3" aria-hidden="true" />
                  </button>
                )}
              </span>
            )}

            {usedInCodeOnly && (
              <span className="inline-flex items-center gap-1 rounded-full border border-indigo-300 bg-indigo-50 px-2.5 py-0.5 text-[11px] font-medium text-indigo-800">
                Used in code
                {onClearUsedInCode && (
                  <button
                    type="button"
                    onClick={onClearUsedInCode}
                    aria-label="Remove Used in code filter"
                    className="rounded-full p-0.5 hover:bg-indigo-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-indigo-500"
                  >
                    <X className="h-3 w-3" aria-hidden="true" />
                  </button>
                )}
              </span>
            )}
          </div>

          {onCopyPrDescription &&
            selectedPackages.length === 0 &&
            visibleUpdatablePackages.length > 0 && (
              <button
                type="button"
                onClick={() => void onCopyPrDescription(visibleUpdatablePackages)}
                className="inline-flex items-center gap-1 font-medium text-slate-600 hover:text-slate-900 focus:outline-none focus-visible:underline"
              >
                {prCopyStatus === 'copied' ? (
                  <>
                    <Check className="h-3.5 w-3.5 text-emerald-600" aria-hidden="true" />
                    <span className="text-emerald-700">Copied PR</span>
                  </>
                ) : (
                  <>
                    <Copy className="h-3.5 w-3.5" aria-hidden="true" />
                    <span>Copy PR Description</span>
                  </>
                )}
              </button>
            )}

          {anyFilterActive && (
            <button
              type="button"
              onClick={onClearAllFilters}
              className="inline-flex items-center gap-1 font-medium text-blue-600 hover:text-blue-700 focus:outline-none focus-visible:underline"
            >
              <X className="h-3.5 w-3.5" aria-hidden="true" />
              Clear Filters
            </button>
          )}
        </div>

        {showUpdateControls && selectedPackages.length > 0 && (
          <div
            role="region"
            aria-label="Bulk update actions"
            className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-blue-200 bg-blue-50/80 px-3.5 py-2.5 text-sm"
          >
            <div className="flex items-center gap-2 text-blue-950">
              <span className="font-semibold tabular-nums">
                {selectedPackages.length}{' '}
                {selectedPackages.length === 1 ? 'package' : 'packages'} selected
              </span>
            </div>

            <div className="flex flex-wrap items-center gap-2">
              {onCopyPrDescription && (
                <button
                  type="button"
                  onClick={() => void onCopyPrDescription(selectedPackages)}
                  disabled={isAnyUpdating}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-blue-200 bg-white px-3 py-1.5 text-xs font-medium text-slate-700 transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 disabled:cursor-not-allowed disabled:opacity-50"
                >
                  {prCopyStatus === 'copied' ? (
                    <>
                      <Check className="h-3.5 w-3.5 text-emerald-600" aria-hidden="true" />
                      <span className="text-emerald-700">Copied PR</span>
                    </>
                  ) : (
                    <>
                      <Copy className="h-3.5 w-3.5" aria-hidden="true" />
                      <span>Copy PR Description</span>
                    </>
                  )}
                </button>
              )}
              {onCreateBranchForSelection && canUpdatePackages && (
                <button
                  type="button"
                  onClick={() => onCreateBranchForSelection(selectedPackages)}
                  disabled={isAnyUpdating}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-blue-300 bg-white px-3 py-1.5 text-xs font-semibold text-blue-700 transition-colors hover:bg-blue-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 disabled:cursor-not-allowed disabled:opacity-50"
                >
                  <GitBranch className="h-3.5 w-3.5" aria-hidden="true" />
                  <span>Create Branch</span>
                </button>
              )}
              <button
                type="button"
                onClick={() => setCheckedIds(new Set())}
                disabled={isAnyUpdating}
                className="rounded-lg border border-blue-200 bg-white px-3 py-1.5 text-xs font-medium text-slate-700 transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 disabled:cursor-not-allowed disabled:opacity-50"
              >
                Clear selection
              </button>
              <button
                type="button"
                onClick={handleUpdateSelected}
                disabled={!canUpdatePackages || isAnyUpdating}
                className="inline-flex items-center gap-1.5 rounded-lg bg-blue-600 px-3.5 py-1.5 text-xs font-semibold text-white shadow-sm transition-colors hover:bg-blue-700 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-1 disabled:cursor-not-allowed disabled:opacity-50"
              >
                {isAnyUpdating ? (
                  <Loader2 className="h-3.5 w-3.5 animate-spin" aria-hidden="true" />
                ) : (
                  <ArrowUpCircle className="h-3.5 w-3.5" aria-hidden="true" />
                )}
                {isAnyUpdating
                  ? 'Updating...'
                  : `Update Selected (${selectedPackages.length})`}
              </button>
            </div>
          </div>
        )}
      </div>

      <div className="overflow-x-auto">
        <table className="w-full border-collapse text-left text-sm">
          <thead>
            {table.getHeaderGroups().map((headerGroup) => (
              <tr key={headerGroup.id} className="border-b border-slate-200 bg-slate-50/80">
                {headerGroup.headers.map((header) => {
                  const sorted = header.column.getIsSorted();
                  const canSort = header.column.getCanSort();
                  return (
                    <th
                      key={header.id}
                      scope="col"
                      aria-sort={
                        sorted === 'asc'
                          ? 'ascending'
                          : sorted === 'desc'
                            ? 'descending'
                            : 'none'
                      }
                      className="whitespace-nowrap px-3 py-3 text-xs font-semibold uppercase tracking-wide text-slate-600"
                    >
                      {canSort ? (
                        header.column.id === 'epss' ? (
                          <div className="inline-flex items-center gap-1">
                            <button
                              type="button"
                              onClick={header.column.getToggleSortingHandler()}
                              className="inline-flex items-center gap-1 rounded py-0.5 text-left transition-colors hover:text-slate-900 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                            >
                              {flexRender(
                                header.column.columnDef.header,
                                header.getContext(),
                              )}
                              {sorted === 'asc' ? (
                                <ArrowUp className="h-3.5 w-3.5 text-blue-600" aria-hidden="true" />
                              ) : sorted === 'desc' ? (
                                <ArrowDown className="h-3.5 w-3.5 text-blue-600" aria-hidden="true" />
                              ) : (
                                <ArrowUpDown className="h-3.5 w-3.5 text-slate-400" aria-hidden="true" />
                              )}
                            </button>
                            <span className="group relative inline-flex items-center">
                              <button
                                type="button"
                                aria-label="About EPSS scores"
                                aria-describedby={epssTooltipId}
                                className="rounded-full p-0.5 text-slate-400 transition-colors hover:bg-slate-200/70 hover:text-slate-700 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                              >
                                <Info className="h-3.5 w-3.5" aria-hidden="true" />
                              </button>
                              <span
                                id={epssTooltipId}
                                role="tooltip"
                                className="pointer-events-none invisible absolute right-0 top-full z-20 mt-1.5 w-64 whitespace-normal rounded-lg border border-slate-700 bg-slate-900 p-2.5 text-left text-[11px] font-normal normal-case leading-relaxed tracking-normal text-slate-100 opacity-0 shadow-lg transition-opacity group-hover:visible group-hover:opacity-100 group-focus-within:visible group-focus-within:opacity-100"
                              >
                                <strong className="font-semibold text-white">
                                  EPSS (Exploit Prediction Scoring System)
                                </strong>{' '}
                                estimates the probability (0–100%) that a CVE will be exploited in
                                the wild within the next 30 days (via FIRST). Percentile shows how
                                it ranks against all scored CVEs. Scored separately from Upgrade
                                Risk.
                              </span>
                            </span>
                          </div>
                        ) : (
                          <button
                            type="button"
                            onClick={header.column.getToggleSortingHandler()}
                            className="inline-flex items-center gap-1 rounded py-0.5 text-left transition-colors hover:text-slate-900 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                          >
                            {flexRender(
                              header.column.columnDef.header,
                              header.getContext(),
                            )}
                            {sorted === 'asc' ? (
                              <ArrowUp className="h-3.5 w-3.5 text-blue-600" aria-hidden="true" />
                            ) : sorted === 'desc' ? (
                              <ArrowDown className="h-3.5 w-3.5 text-blue-600" aria-hidden="true" />
                            ) : (
                              <ArrowUpDown className="h-3.5 w-3.5 text-slate-400" aria-hidden="true" />
                            )}
                          </button>
                        )
                      ) : (
                        flexRender(
                          header.column.columnDef.header,
                          header.getContext(),
                        )
                      )}
                    </th>
                  );
                })}
              </tr>
            ))}
          </thead>

          <tbody className="divide-y divide-slate-100">
            {rows.length === 0 ? (
              <tr>
                <td
                  colSpan={visibleColumnCount}
                  className="px-4 py-12 text-center"
                >
                  <div className="mx-auto flex max-w-sm flex-col items-center gap-2">
                    <PackageSearch
                      className="h-8 w-8 text-slate-300"
                      aria-hidden="true"
                    />
                    <p className="text-sm font-medium text-slate-700">
                      No packages match the current filters
                    </p>
                    <p className="text-xs text-slate-500">
                      Try clearing your search query, risk matrix selection, or filter chips.
                    </p>
                    {onCopyPrDescription &&
            selectedPackages.length === 0 &&
            visibleUpdatablePackages.length > 0 && (
              <button
                type="button"
                onClick={() => void onCopyPrDescription(visibleUpdatablePackages)}
                className="inline-flex items-center gap-1 font-medium text-slate-600 hover:text-slate-900 focus:outline-none focus-visible:underline"
              >
                {prCopyStatus === 'copied' ? (
                  <>
                    <Check className="h-3.5 w-3.5 text-emerald-600" aria-hidden="true" />
                    <span className="text-emerald-700">Copied PR</span>
                  </>
                ) : (
                  <>
                    <Copy className="h-3.5 w-3.5" aria-hidden="true" />
                    <span>Copy PR Description</span>
                  </>
                )}
              </button>
            )}

          {anyFilterActive && (
                      <button
                        type="button"
                        onClick={onClearAllFilters}
                        className="mt-2 inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-xs font-medium text-slate-700 shadow-sm hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                      >
                        <X className="h-3.5 w-3.5" aria-hidden="true" />
                        Clear Filters
                      </button>
                    )}
                  </div>
                </td>
              </tr>
            ) : groupedRows ? (
              groupedRows.map(({ project, rows: projectRows }) => (
                <Fragment key={project.manifestId}>
                  <tr className="bg-slate-100/90">
                    <td
                      colSpan={visibleColumnCount}
                      className="px-3 py-2 text-xs font-semibold text-slate-800"
                    >
                      <div className="flex flex-wrap items-center gap-2">
                        <FolderGit2 className="h-3.5 w-3.5 text-slate-500" aria-hidden="true" />
                        <span>{project.projectName}</span>
                        <span
                          className={`inline-flex items-center rounded px-1.5 py-0.5 text-[10px] font-medium ring-1 ring-inset ${
                            project.ecosystem === 'npm'
                              ? 'bg-amber-50 text-amber-800 ring-amber-600/20'
                              : project.ecosystem === 'nuget'
                                ? 'bg-indigo-50 text-indigo-700 ring-indigo-600/20'
                                : 'bg-sky-50 text-sky-700 ring-sky-600/20'
                          }`}
                        >
                          {project.ecosystem === 'npm'
                            ? 'npm'
                            : project.ecosystem === 'nuget'
                              ? 'NuGet'
                              : 'Docker'}
                        </span>
                        <span className="font-mono text-[11px] font-normal text-slate-500">
                          {project.primaryManifestFile}
                        </span>
                        <span className="rounded-full bg-white px-2 py-0.5 text-[10px] font-semibold tabular-nums text-slate-600 ring-1 ring-inset ring-slate-200">
                          {projectRows.length}{' '}
                          {projectRows.length === 1 ? 'package' : 'packages'}
                        </span>
                      </div>
                    </td>
                  </tr>
                  {projectRows.map((row) => {
                    const pkg = row.original;
                    const isSelected = selectedPackageId === pkg.id;

                    return (
                      <tr
                        key={row.id}
                        tabIndex={0}
                        data-package-id={pkg.id}
                        aria-selected={isSelected}
                        onClick={() => onSelectPackage(pkg)}
                        onKeyDown={(event) => {
                          if (
                            event.target === event.currentTarget &&
                            (event.key === 'Enter' || event.key === ' ')
                          ) {
                            event.preventDefault();
                            onSelectPackage(pkg);
                          }
                        }}
                        className={`cursor-pointer transition-colors focus:outline-none focus-visible:bg-blue-50/70 focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-blue-500 ${
                          isSelected
                            ? 'bg-blue-50/80 hover:bg-blue-50'
                            : 'bg-white hover:bg-slate-50'
                        }`}
                      >
                        {row.getVisibleCells().map((cell) => (
                          <td key={cell.id} className="px-3 py-3 align-middle">
                            {flexRender(
                              cell.column.columnDef.cell,
                              cell.getContext(),
                            )}
                          </td>
                        ))}
                      </tr>
                    );
                  })}
                </Fragment>
              ))
            ) : (
              rows.map((row) => {
                const pkg = row.original;
                const isSelected = selectedPackageId === pkg.id;

                return (
                  <tr
                    key={row.id}
                    tabIndex={0}
                    data-package-id={pkg.id}
                    aria-selected={isSelected}
                    onClick={() => onSelectPackage(pkg)}
                    onKeyDown={(event) => {
                      if (
                        event.target === event.currentTarget &&
                        (event.key === 'Enter' || event.key === ' ')
                      ) {
                        event.preventDefault();
                        onSelectPackage(pkg);
                      }
                    }}
                    className={`cursor-pointer transition-colors focus:outline-none focus-visible:bg-blue-50/70 focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-blue-500 ${
                      isSelected
                        ? 'bg-blue-50/80 hover:bg-blue-50'
                        : 'bg-white hover:bg-slate-50'
                    }`}
                  >
                    {row.getVisibleCells().map((cell) => (
                      <td
                        key={cell.id}
                        className="px-3 py-3 align-middle"
                      >
                        {flexRender(
                          cell.column.columnDef.cell,
                          cell.getContext(),
                        )}
                      </td>
                    ))}
                  </tr>
                );
              })
            )}
          </tbody>
        </table>
      </div>
    </section>
  );
}
