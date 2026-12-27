import {
  ArrowUpCircle,
  Check,
  Copy,
  GitBranch,
  ShieldAlert,
  Sparkles,
} from 'lucide-react';
import type {
  AnalysisSummary,
  PackageAnalysisResult,
  RiskLevel,
} from '../types/analysis';
import { isQuickWin, RISK_LEVEL_STYLES, RISK_LEVELS } from '../utils/risk';

export interface SummaryCardsProps {
  summary: AnalysisSummary;
  packages: PackageAnalysisResult[];
  riskTierFilter: RiskLevel | null;
  quickWinsOnly: boolean;
  onToggleRiskTier: (level: RiskLevel) => void;
  onToggleQuickWins: () => void;
  canCreateGitBranch?: boolean;
  quickWinsPrCopyStatus?: 'idle' | 'copied' | 'error';
  onCopyQuickWinsPr?: () => void;
  onOpenQuickWinsBranch?: () => void;
}

export function SummaryCards({
  summary,
  packages,
  riskTierFilter,
  quickWinsOnly,
  onToggleRiskTier,
  onToggleQuickWins,
  canCreateGitBranch = false,
  quickWinsPrCopyStatus = 'idle',
  onCopyQuickWinsPr,
  onOpenQuickWinsBranch,
}: SummaryCardsProps) {
  const quickWinsCount = packages.filter(isQuickWin).length;

  return (
    <section aria-label="Risk summary" className="space-y-4">
      <div className="grid grid-cols-2 gap-3 lg:grid-cols-4">
        {RISK_LEVELS.map((level) => {
          const style = RISK_LEVEL_STYLES[level];
          const count = summary.riskCounts[level] ?? 0;
          const isActive = riskTierFilter === level;

          return (
            <button
              key={level}
              type="button"
              onClick={() => onToggleRiskTier(level)}
              aria-pressed={isActive}
              data-risk-card={level}
              className={`group flex flex-col justify-between rounded-xl border p-4 text-left shadow-sm transition-all focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2 ${
                isActive ? style.cardActive : style.cardBase
              }`}
            >
              <div className="flex w-full items-center justify-between gap-2">
                <span className="inline-flex items-center gap-2 text-xs font-semibold uppercase tracking-wide text-slate-600">
                  <span
                    className={`h-2.5 w-2.5 rounded-full ${style.dot}`}
                    aria-hidden="true"
                  />
                  {level} Risk
                </span>
                {isActive && (
                  <span className="rounded bg-white/90 px-1.5 py-0.5 text-[10px] font-semibold uppercase tracking-wide text-slate-700 ring-1 ring-inset ring-slate-300">
                    Active
                  </span>
                )}
              </div>

              <div className="mt-3 flex items-baseline justify-between gap-2">
                <span
                  className={`text-3xl font-bold tabular-nums tracking-tight ${style.valueText}`}
                >
                  {count}
                </span>
                <span className="text-xs text-slate-500">
                  {count === 1 ? 'package' : 'packages'}
                </span>
              </div>
            </button>
          );
        })}
      </div>

      <div className="flex flex-wrap items-center gap-3">
        <div className="inline-flex items-center gap-2 rounded-full border border-slate-200 bg-white px-3.5 py-1.5 text-sm shadow-sm">
          <ArrowUpCircle className="h-4 w-4 text-blue-600" aria-hidden="true" />
          <span className="text-slate-600">Upgradeable Packages</span>
          <span className="font-bold tabular-nums text-slate-900">
            {summary.upgradeablePackages}
          </span>
        </div>

        <div className="inline-flex items-center gap-2 rounded-full border border-slate-200 bg-white px-3.5 py-1.5 text-sm shadow-sm">
          <ShieldAlert className="h-4 w-4 text-rose-600" aria-hidden="true" />
          <span className="text-slate-600">CVEs Fixed by Upgrades</span>
          <span className="font-bold tabular-nums text-slate-900">
            {summary.totalCvesFixedByUpgrades}
          </span>
        </div>

        <button
          type="button"
          onClick={onToggleQuickWins}
          aria-pressed={quickWinsOnly}
          title="Low-risk upgradeable packages with security advisories (excludes up-to-date packages)"
          className={`inline-flex items-center gap-2 rounded-full border px-3.5 py-1.5 text-sm font-medium shadow-sm transition-all focus:outline-none focus-visible:ring-2 focus-visible:ring-emerald-500 focus-visible:ring-offset-2 ${
            quickWinsOnly
              ? 'border-emerald-600 bg-emerald-600 text-white hover:bg-emerald-700'
              : 'border-emerald-300 bg-emerald-50 text-emerald-800 hover:bg-emerald-100'
          }`}
        >
          <Sparkles
            className={`h-4 w-4 ${quickWinsOnly ? 'text-emerald-100' : 'text-emerald-600'}`}
            aria-hidden="true"
          />
          <span>Quick Wins</span>
          <span
            className={`inline-flex items-center rounded-full px-2 py-0.5 text-xs font-bold tabular-nums ${
              quickWinsOnly
                ? 'bg-emerald-500/40 text-white'
                : 'bg-emerald-200/80 text-emerald-900'
            }`}
          >
            {quickWinsCount}
          </span>
        </button>

        {quickWinsCount > 0 && onCopyQuickWinsPr && (
          <button
            type="button"
            onClick={onCopyQuickWinsPr}
            className="inline-flex items-center gap-1.5 rounded-full border border-slate-300 bg-white px-3.5 py-1.5 text-sm font-medium text-slate-700 shadow-sm transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2"
          >
            {quickWinsPrCopyStatus === 'copied' ? (
              <>
                <Check className="h-4 w-4 text-emerald-600" aria-hidden="true" />
                <span className="text-emerald-700">Copied PR!</span>
              </>
            ) : (
              <>
                <Copy className="h-4 w-4 text-slate-500" aria-hidden="true" />
                <span>Copy Quick Wins PR</span>
              </>
            )}
          </button>
        )}

        {quickWinsCount > 0 && onOpenQuickWinsBranch && (
          <button
            type="button"
            onClick={onOpenQuickWinsBranch}
            disabled={!canCreateGitBranch}
            title={
              canCreateGitBranch
                ? 'Create a local Git branch and apply all security Quick Win upgrades'
                : 'Attach a local Git repository (Mode B) to create a Quick Wins branch'
            }
            className="inline-flex items-center gap-1.5 rounded-full border border-blue-200 bg-blue-50 px-3.5 py-1.5 text-sm font-medium text-blue-700 shadow-sm transition-colors hover:border-blue-300 hover:bg-blue-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2 disabled:cursor-not-allowed disabled:border-slate-200 disabled:bg-slate-50 disabled:text-slate-400"
          >
            <GitBranch className="h-4 w-4" aria-hidden="true" />
            <span>Create Quick Wins Branch</span>
          </button>
        )}
      </div>
    </section>
  );
}
