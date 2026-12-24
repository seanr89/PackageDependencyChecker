import { useId, useState } from 'react';
import { AlertTriangle, ChevronDown, ChevronUp } from 'lucide-react';
import type { AnalysisWarning } from '../types/analysis';

export interface WarningsBannerProps {
  warnings: AnalysisWarning[];
  defaultExpanded?: boolean;
}

export function WarningsBanner({
  warnings,
  defaultExpanded = false,
}: WarningsBannerProps) {
  const [isExpanded, setIsExpanded] = useState(defaultExpanded);
  const panelId = useId();

  if (warnings.length === 0) {
    return null;
  }

  const label =
    warnings.length === 1
      ? '1 analysis warning'
      : `${warnings.length} analysis warnings`;

  return (
    <section
      aria-label="Analysis warnings"
      className="rounded-xl border border-amber-200 bg-amber-50/80 text-amber-950 shadow-sm"
    >
      <button
        type="button"
        onClick={() => setIsExpanded((prev) => !prev)}
        aria-expanded={isExpanded}
        aria-controls={panelId}
        className="flex w-full items-center justify-between gap-3 rounded-xl px-4 py-3 text-left transition-colors hover:bg-amber-100/60 focus:outline-none focus-visible:ring-2 focus-visible:ring-amber-500 focus-visible:ring-offset-2"
      >
        <div className="flex min-w-0 items-center gap-2.5">
          <AlertTriangle
            className="h-4 w-4 shrink-0 text-amber-600"
            aria-hidden="true"
          />
          <span className="text-sm font-semibold text-amber-900">{label}</span>
          <span className="inline-flex items-center rounded-full bg-amber-200/80 px-2 py-0.5 text-xs font-semibold tabular-nums text-amber-900">
            {warnings.length}
          </span>
          <span className="hidden truncate text-xs text-amber-800/80 sm:inline">
            Scan completed with non-fatal degradation
          </span>
        </div>

        <span className="inline-flex shrink-0 items-center gap-1 text-xs font-medium text-amber-800">
          {isExpanded ? 'Hide' : 'Show'}
          {isExpanded ? (
            <ChevronUp className="h-4 w-4" aria-hidden="true" />
          ) : (
            <ChevronDown className="h-4 w-4" aria-hidden="true" />
          )}
        </span>
      </button>

      {isExpanded && (
        <div
          id={panelId}
          className="border-t border-amber-200/80 px-4 py-3"
        >
          <ul className="space-y-2">
            {warnings.map((warning, index) => (
              <li
                key={`${warning.code}-${warning.stage}-${warning.packageName ?? 'global'}-${index}`}
                className="flex flex-col gap-1.5 rounded-lg border border-amber-200/70 bg-white/85 px-3 py-2.5 text-sm sm:flex-row sm:items-start sm:justify-between sm:gap-3"
              >
                <div className="min-w-0 space-y-1">
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="inline-flex items-center rounded bg-amber-100 px-1.5 py-0.5 font-mono text-[11px] font-semibold text-amber-900 ring-1 ring-inset ring-amber-600/20">
                      {warning.code}
                    </span>
                    <span className="inline-flex items-center rounded bg-slate-100 px-1.5 py-0.5 text-[11px] font-medium capitalize text-slate-700">
                      {warning.stage}
                    </span>
                    {warning.packageName && (
                      <span className="font-mono text-xs font-medium text-slate-800">
                        {warning.packageName}
                      </span>
                    )}
                  </div>
                  <p className="text-xs leading-relaxed text-slate-700">
                    {warning.message}
                  </p>
                </div>
              </li>
            ))}
          </ul>
        </div>
      )}
    </section>
  );
}
