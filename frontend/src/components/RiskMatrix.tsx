import { Fragment, useMemo } from 'react';
import { Sparkles, X } from 'lucide-react';
import type { PackageAnalysisResult, RiskLevel } from '../types/analysis';
import {
  ADVISORY_SEVERITY_STYLES,
  type CveSeverityBucket,
  getHighestAdvisorySeverity,
  MATRIX_CVE_COLUMNS,
  RISK_LEVEL_STYLES,
  RISK_LEVELS,
} from '../utils/risk';

export interface RiskMatrixProps {
  packages: PackageAnalysisResult[];
  riskTierFilter: RiskLevel | null;
  cveSeverityFilter: CveSeverityBucket | null;
  onSelectCell: (riskLevel: RiskLevel, cveSeverity: CveSeverityBucket) => void;
  onClearMatrixFilter?: () => void;
}

function makeCellKey(riskLevel: RiskLevel, cveSeverity: CveSeverityBucket): string {
  return `${riskLevel}::${cveSeverity}`;
}

export function RiskMatrix({
  packages,
  riskTierFilter,
  cveSeverityFilter,
  onSelectCell,
  onClearMatrixFilter,
}: RiskMatrixProps) {
  const { counts, unknownSeverityCount } = useMemo(() => {
    const map = new Map<string, number>();
    let unknownCount = 0;

    for (const pkg of packages) {
      const highest = getHighestAdvisorySeverity(pkg);
      if (highest === 'Unknown') {
        unknownCount += 1;
        continue;
      }
      const key = makeCellKey(pkg.riskLevel, highest);
      map.set(key, (map.get(key) ?? 0) + 1);
    }

    return { counts: map, unknownSeverityCount: unknownCount };
  }, [packages]);

  const hasSelection = riskTierFilter !== null && cveSeverityFilter !== null;

  return (
    <section
      aria-label="Upgrade risk by security impact matrix"
      className="rounded-xl border border-slate-200 bg-white p-5 shadow-sm"
    >
      <div className="mb-4 flex flex-wrap items-start justify-between gap-3">
        <div>
          <h2 className="text-sm font-semibold text-slate-900">
            Upgrade Risk × Security Impact Matrix
          </h2>
          <p className="mt-0.5 text-xs text-slate-500">
            Click any cell to cross-filter the dependency table. Click the active cell again to clear.
          </p>
        </div>

        <div className="flex flex-wrap items-center gap-3">
          <div className="inline-flex items-center gap-1.5 rounded-full border border-emerald-200 bg-emerald-50 px-2.5 py-1 text-[11px] font-medium text-emerald-800">
            <Sparkles className="h-3.5 w-3.5 text-emerald-600" aria-hidden="true" />
            <span>Quick Wins zone (excludes up-to-date packages in filter)</span>
          </div>

          {hasSelection && onClearMatrixFilter && (
            <button
              type="button"
              onClick={onClearMatrixFilter}
              className="inline-flex items-center gap-1 rounded-md border border-slate-300 bg-white px-2.5 py-1 text-xs font-medium text-slate-700 transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
            >
              <X className="h-3.5 w-3.5" aria-hidden="true" />
              Clear cell ({riskTierFilter} / {cveSeverityFilter})
            </button>
          )}
        </div>
      </div>

      <div className="overflow-x-auto">
        <div
          role="grid"
          aria-label="Risk matrix"
          className="grid min-w-[540px] grid-cols-[120px_repeat(5,minmax(0,1fr))] gap-2"
        >
          <div className="flex items-end justify-end pb-1 pr-2 text-[11px] font-medium uppercase tracking-wide text-slate-400">
            Risk \ CVE
          </div>
          {MATRIX_CVE_COLUMNS.map((cveCol) => {
            const isColActive = cveSeverityFilter === cveCol;
            return (
              <div
                key={cveCol}
                role="columnheader"
                className={`rounded-md px-2 py-1 text-center text-xs font-semibold ${
                  isColActive
                    ? 'bg-slate-100 text-slate-900 ring-1 ring-inset ring-slate-300'
                    : ADVISORY_SEVERITY_STYLES[cveCol].headerText
                }`}
              >
                {cveCol === 'None' ? 'No CVEs' : cveCol}
              </div>
            );
          })}

          {RISK_LEVELS.map((riskLevel) => {
            const riskStyle = RISK_LEVEL_STYLES[riskLevel];
            const isRowActive = riskTierFilter === riskLevel;

            return (
              <Fragment key={riskLevel}>
                <div
                  role="rowheader"
                  className={`flex items-center justify-end gap-2 rounded-md px-2 py-2 text-xs font-semibold ${
                    isRowActive
                      ? 'bg-slate-100 text-slate-900 ring-1 ring-inset ring-slate-300'
                      : 'text-slate-700'
                  }`}
                >
                  <span
                    className={`h-2 w-2 shrink-0 rounded-full ${riskStyle.dot}`}
                    aria-hidden="true"
                  />
                  <span>{riskLevel}</span>
                </div>

                {MATRIX_CVE_COLUMNS.map((cveCol) => {
                  const count = counts.get(makeCellKey(riskLevel, cveCol)) ?? 0;
                  const isActive =
                    riskTierFilter === riskLevel && cveSeverityFilter === cveCol;
                  const isQuickWinCell = riskLevel === 'Low' && cveCol !== 'None';

                  let cellClasses = '';
                  if (isActive) {
                    cellClasses = isQuickWinCell
                      ? 'border-emerald-600 bg-emerald-600 text-white shadow-sm ring-2 ring-emerald-500/40'
                      : 'border-blue-600 bg-blue-600 text-white shadow-sm ring-2 ring-blue-500/40';
                  } else if (isQuickWinCell) {
                    cellClasses =
                      count > 0
                        ? 'border-emerald-300 bg-emerald-50 text-emerald-900 hover:border-emerald-400 hover:bg-emerald-100'
                        : 'border-dashed border-emerald-200 bg-emerald-50/40 text-emerald-700/60 hover:border-emerald-300 hover:bg-emerald-50';
                  } else if (count > 0) {
                    cellClasses =
                      'border-slate-300 bg-slate-50 text-slate-900 hover:border-blue-400 hover:bg-blue-50/60';
                  } else {
                    cellClasses =
                      'border-slate-200 bg-white text-slate-300 hover:border-slate-300 hover:bg-slate-50 hover:text-slate-500';
                  }

                  const cveLabel =
                    cveCol === 'None' ? 'no CVEs' : `${cveCol} CVE severity`;
                  const ariaLabel = `${riskLevel} upgrade risk, ${cveLabel}: ${count} ${
                    count === 1 ? 'package' : 'packages'
                  }${isQuickWinCell ? ' (Quick Wins zone)' : ''}`;

                  return (
                    <button
                      key={makeCellKey(riskLevel, cveCol)}
                      type="button"
                      aria-label={ariaLabel}
                      aria-pressed={isActive}
                      data-risk={riskLevel}
                      data-cve={cveCol}
                      data-quick-win={isQuickWinCell ? 'true' : undefined}
                      title={
                        isQuickWinCell
                          ? `${riskLevel} risk with ${cveLabel}. Note: the Quick Wins toggle additionally excludes packages with semVerJump "None".`
                          : `${riskLevel} risk with ${cveLabel}`
                      }
                      onClick={() => onSelectCell(riskLevel, cveCol)}
                      className={`relative flex h-12 flex-col items-center justify-center rounded-lg border text-sm font-bold tabular-nums transition-all focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-1 ${cellClasses}`}
                    >
                      {isQuickWinCell && (
                        <Sparkles
                          className={`absolute right-1.5 top-1.5 h-3 w-3 ${
                            isActive ? 'text-emerald-100' : 'text-emerald-500/80'
                          }`}
                          aria-hidden="true"
                        />
                      )}
                      <span>{count}</span>
                    </button>
                  );
                })}
              </Fragment>
            );
          })}
        </div>
      </div>

      {unknownSeverityCount > 0 && (
        <p className="mt-3 text-xs text-slate-500">
          {unknownSeverityCount}{' '}
          {unknownSeverityCount === 1 ? 'package has' : 'packages have'} advisories with{' '}
          <span className="font-medium">Unknown</span> severity and{' '}
          {unknownSeverityCount === 1 ? 'is' : 'are'} not shown in the severity columns above.
        </p>
      )}
    </section>
  );
}
