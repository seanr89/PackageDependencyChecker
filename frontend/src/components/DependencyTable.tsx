import { useMemo, useState } from 'react';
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
  ArrowUpDown,
  FileCode2,
  PackageSearch,
  Search,
  ShieldAlert,
  Sparkles,
  X,
} from 'lucide-react';
import type { PackageAnalysisResult, RiskLevel } from '../types/analysis';
import {
  ADVISORY_SEVERITY_STYLES,
  type CveSeverityBucket,
  filterPackages,
  getHighestAdvisorySeverity,
  getSecurityImpactSortValue,
  getSemVerJumpSortValue,
  getUsageFileCount,
  hasActiveFilters,
  hasCompatibleSteppingStone,
  isQuickWin,
  RISK_LEVEL_STYLES,
  SEMVER_JUMP_STYLES,
} from '../utils/risk';

export interface DependencyTableProps {
  packages: PackageAnalysisResult[];
  searchQuery: string;
  riskTierFilter: RiskLevel | null;
  cveSeverityFilter: CveSeverityBucket | null;
  quickWinsOnly: boolean;
  upgradeableOnly: boolean;
  directOnly: boolean;
  hasCvesOnly: boolean;
  selectedPackageId: string | null;
  onSearchChange: (value: string) => void;
  onToggleUpgradeable: () => void;
  onToggleDirect: () => void;
  onToggleHasCves: () => void;
  onSelectAllChip: () => void;
  onClearRiskFilter: () => void;
  onClearCveFilter: () => void;
  onClearQuickWins: () => void;
  onClearAllFilters: () => void;
  onSelectPackage: (pkg: PackageAnalysisResult) => void;
}

const columnHelper = createColumnHelper<PackageAnalysisResult>();

const DEFAULT_SORT: SortingState = [
  { id: 'riskScore', desc: true },
  { id: 'isDirect', desc: true },
];

export function DependencyTable({
  packages,
  searchQuery,
  riskTierFilter,
  cveSeverityFilter,
  quickWinsOnly,
  upgradeableOnly,
  directOnly,
  hasCvesOnly,
  selectedPackageId,
  onSearchChange,
  onToggleUpgradeable,
  onToggleDirect,
  onToggleHasCves,
  onSelectAllChip,
  onClearRiskFilter,
  onClearCveFilter,
  onClearQuickWins,
  onClearAllFilters,
  onSelectPackage,
}: DependencyTableProps) {
  const [sorting, setSorting] = useState<SortingState>(DEFAULT_SORT);

  const filters = useMemo(
    () => ({
      searchQuery,
      riskTierFilter,
      cveSeverityFilter,
      quickWinsOnly,
      upgradeableOnly,
      directOnly,
      hasCvesOnly,
    }),
    [
      searchQuery,
      riskTierFilter,
      cveSeverityFilter,
      quickWinsOnly,
      upgradeableOnly,
      directOnly,
      hasCvesOnly,
    ],
  );

  const anyFilterActive = hasActiveFilters(filters);

  const filteredPackages = useMemo(
    () => filterPackages(packages, filters),
    [packages, filters],
  );

  // Determine Usage Matches visibility from the full package list so columns do not flicker under filters.
  const showUsageColumn = useMemo(
    () => packages.some((pkg) => pkg.usageLocations.length > 0),
    [packages],
  );

  const columns = useMemo(
    () => [
      columnHelper.accessor('name', {
        id: 'name',
        header: 'Package Name',
        cell: (info) => {
          const pkg = info.row.original;
          const quickWin = isQuickWin(pkg);
          return (
            <div className="min-w-[180px] space-y-1">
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
              <div className="flex flex-wrap items-center gap-1.5">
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
              </div>
            </div>
          );
        },
      }),
      columnHelper.accessor((row) => getSemVerJumpSortValue(row), {
        id: 'versionDelta',
        header: 'Version Delta',
        cell: (info) => {
          const pkg = info.row.original;
          const isUpToDate =
            pkg.semVerJump === 'None' && pkg.currentVersion === pkg.latestVersion;
          const showCompatible = hasCompatibleSteppingStone(pkg);

          return (
            <div className="min-w-[170px] space-y-1">
              <div className="flex flex-wrap items-center gap-1.5 font-mono text-xs">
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
                <span
                  className={`inline-flex items-center rounded px-1.5 py-0.5 font-sans text-[10px] font-semibold ring-1 ring-inset ${SEMVER_JUMP_STYLES[pkg.semVerJump]}`}
                >
                  {pkg.semVerJump === 'None' ? 'Up to date' : pkg.semVerJump}
                </span>
              </div>
              {showCompatible && (
                <div
                  className="text-[11px] text-amber-700"
                  title="Highest version compatible with your target runtime"
                >
                  Compatible:{' '}
                  <span className="font-mono font-semibold">
                    {pkg.latestCompatibleVersion}
                  </span>
                </div>
              )}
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
          return (
            <div className="flex items-center gap-2 whitespace-nowrap">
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
          );
        },
      }),
      columnHelper.accessor((row) => getSecurityImpactSortValue(row), {
        id: 'securityImpact',
        header: 'Security Impact',
        cell: (info) => {
          const pkg = info.row.original;
          const count = pkg.securityAdvisories.length;
          if (count === 0) {
            return <span className="text-xs text-slate-400">None</span>;
          }

          const highest = getHighestAdvisorySeverity(pkg);
          const sevStyle = ADVISORY_SEVERITY_STYLES[highest];

          return (
            <div className="flex flex-wrap items-center gap-1.5 whitespace-nowrap">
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
          );
        },
      }),
      columnHelper.accessor((row) => row.breakingChanges.length, {
        id: 'breakingChanges',
        header: 'Breaking Changes',
        cell: (info) => {
          const count = info.getValue();
          if (count === 0) {
            return <span className="text-xs tabular-nums text-slate-400">0</span>;
          }
          return (
            <span className="inline-flex items-center gap-1 rounded bg-amber-50 px-2 py-0.5 text-xs font-semibold tabular-nums text-amber-800 ring-1 ring-inset ring-amber-600/20">
              <AlertOctagon className="h-3 w-3 text-amber-600" aria-hidden="true" />
              {count}
            </span>
          );
        },
      }),
      columnHelper.accessor((row) => getUsageFileCount(row), {
        id: 'usageMatches',
        header: 'Usage Matches',
        cell: (info) => {
          const fileCount = info.getValue();
          const totalHits = info.row.original.usageLocations.length;
          if (fileCount === 0) {
            return <span className="text-xs text-slate-400">—</span>;
          }
          return (
            <span
              className="inline-flex items-center gap-1 rounded bg-slate-100 px-2 py-0.5 text-xs font-medium tabular-nums text-slate-800"
              title={`${totalHits} match${totalHits === 1 ? '' : 'es'} across ${fileCount} file${fileCount === 1 ? '' : 's'}`}
            >
              <FileCode2 className="h-3 w-3 text-slate-500" aria-hidden="true" />
              {fileCount} {fileCount === 1 ? 'file' : 'files'}
            </span>
          );
        },
      }),
      // Hidden tie-breaker column enabling default sort: riskScore desc, isDirect desc.
      columnHelper.accessor((row) => (row.isDirect ? 1 : 0), {
        id: 'isDirect',
        header: 'Direct',
        enableHiding: true,
      }),
    ],
    [],
  );

  const table = useReactTable({
    data: filteredPackages,
    columns,
    state: {
      sorting,
      columnVisibility: {
        isDirect: false,
        usageMatches: showUsageColumn,
      },
    },
    onSortingChange: setSorting,
    getCoreRowModel: getCoreRowModel(),
    getSortedRowModel: getSortedRowModel(),
    getRowId: (row) => row.id,
  });

  const visibleColumnCount = table.getVisibleLeafColumns().length;
  const rows = table.getRowModel().rows;

  return (
    <section
      aria-label="Dependency upgrade table"
      className="rounded-xl border border-slate-200 bg-white shadow-sm"
    >
      <div className="space-y-3 border-b border-slate-200 p-4">
        <div className="flex flex-col gap-3 lg:flex-row lg:items-center lg:justify-between">
          <div className="relative w-full lg:max-w-sm">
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
          </div>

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
                      className="whitespace-nowrap px-4 py-3 text-xs font-semibold uppercase tracking-wide text-slate-600"
                    >
                      {canSort ? (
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
                      if (event.key === 'Enter' || event.key === ' ') {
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
                        className="px-4 py-3 align-middle"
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
