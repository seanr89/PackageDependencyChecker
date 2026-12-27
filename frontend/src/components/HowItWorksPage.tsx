import {
  Activity,
  ArrowLeft,
  BookOpen,
  Code2,
  Database,
  FileCode2,
  GitCompare,
  ShieldAlert,
  Sparkles,
} from 'lucide-react';
import { RISK_LEVEL_STYLES } from '../utils/risk';
import type { RiskLevel } from '../types/analysis';

export interface HowItWorksPageProps {
  onBack: () => void;
  backLabel?: string;
}

const SCAN_STEPS = [
  {
    step: '1',
    title: 'Parse Manifests',
    source: 'Local files / Repo',
    icon: FileCode2,
    description:
      'Reads npm (package-lock.json, package.json) or NuGet (.csproj, Directory.Packages.props, packages.lock.json) dependencies and identifies direct vs. transitive packages.',
  },
  {
    step: '2',
    title: 'Query Registries',
    source: 'registry.npmjs.org · api.nuget.org',
    icon: Database,
    description:
      'Fetches the latest published version and, when a target runtime is known, finds the highest compatible stepping-stone version.',
  },
  {
    step: '3',
    title: 'Check Advisories',
    source: 'api.osv.dev',
    icon: ShieldAlert,
    description:
      'Looks up known vulnerabilities (CVEs / GHSAs) affecting your current version and highlights which upgrades resolve them.',
  },
  {
    step: '4',
    title: 'Scan Release Notes',
    source: 'api.github.com',
    icon: GitCompare,
    description:
      'Inspects release notes on Minor and Major jumps for breaking-change signals. Setting GITHUB_TOKEN raises rate limits and enables capped transitive Major checks.',
  },
  {
    step: '5',
    title: 'Local Usage Scan (Optional)',
    source: 'Attached local repository',
    icon: Code2,
    description:
      'When a local repository path is provided, searches your source files for imports, using statements, and matched breaking-change symbols.',
  },
];

const RISK_GUIDANCE: Array<{
  level: RiskLevel;
  range: string;
  advice: string;
  summary: string;
}> = [
  {
    level: 'Low',
    range: '0 – 24',
    summary: 'Up to date or minor/patch bump with few risk signals.',
    advice:
      'Safe to batch and upgrade quickly. Prioritize any Low-risk package that also fixes a security advisory (Quick Wins).',
  },
  {
    level: 'Medium',
    range: '25 – 49',
    summary: 'Moderate change such as a minor jump with breaking notes or a direct runtime bump.',
    advice:
      'Review release notes briefly, upgrade in a focused PR, and run your normal automated test suite.',
  },
  {
    level: 'High',
    range: '50 – 74',
    summary: 'Major version jump, documented breaking changes, or confirmed usage on a risky update.',
    advice:
      'Plan carefully. Check matched symbols and changelog entries, prefer a compatible stepping-stone version if available, and test impacted flows thoroughly.',
  },
  {
    level: 'Critical',
    range: '75 – 100',
    summary: 'Multiple compounding risk factors or runtime incompatibility on a direct runtime dependency.',
    advice:
      'Do not blind-bump. Coordinate the upgrade with any required runtime update, inspect all codebase usage matches, and consider staged upgrades.',
  },
];

const SCORE_WEIGHTS: Array<{ factor: string; weight: string; note: string }> = [
  { factor: 'Major SemVer jump', weight: '+45', note: 'e.g. 1.x → 2.x' },
  { factor: 'Multi-major jump', weight: '+15', note: 'Spans 2+ major versions' },
  { factor: 'Minor SemVer jump', weight: '+15', note: 'e.g. 1.2.x → 1.3.x' },
  { factor: 'Patch SemVer jump', weight: '+5', note: 'e.g. 1.2.3 → 1.2.4' },
  { factor: 'Prerelease transition', weight: '+0', note: 'Prerelease version change' },
  { factor: 'Direct runtime dependency', weight: '+15', note: 'Not transitive, dev, or test' },
  { factor: 'Dev or test dependency', weight: '−15', note: 'Non-production discount' },
  { factor: 'Breaking changes detected', weight: '+20', note: 'From release notes / changelogs' },
  { factor: 'Confirmed repo usage', weight: '+25', note: 'On major or breaking upgrades' },
  {
    factor: 'Target runtime incompatible',
    weight: '+40',
    note: 'Direct runtime deps escalate to Critical',
  },
];

export function HowItWorksPage({ onBack, backLabel = 'Back' }: HowItWorksPageProps) {
  return (
    <div className="mx-auto max-w-5xl space-y-8">
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="space-y-1.5">
          <div className="flex items-center gap-2 text-blue-700">
            <BookOpen className="h-4 w-4" aria-hidden="true" />
            <span className="text-xs font-semibold uppercase tracking-wide">Guide</span>
          </div>
          <h2 className="text-2xl font-bold tracking-tight text-slate-900">
            How Registries Are Scanned &amp; Risk Advice
          </h2>
          <p className="max-w-2xl text-sm text-slate-600">
            A quick overview of what DepCheck checks during a scan and how to read upgrade
            risk tiers, security impact, and Quick Wins.
          </p>
        </div>

        <button
          type="button"
          onClick={onBack}
          className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3.5 py-2 text-sm font-medium text-slate-700 shadow-sm transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2"
        >
          <ArrowLeft className="h-4 w-4" aria-hidden="true" />
          {backLabel}
        </button>
      </div>

      {/* Pipeline overview */}
      <section
        aria-labelledby="how-scanning-works-heading"
        className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm"
      >
        <h3
          id="how-scanning-works-heading"
          className="text-base font-semibold text-slate-900"
        >
          How a Scan Works
        </h3>
        <p className="mt-1 text-sm text-slate-600">
          DepCheck queries public registries directly from your machine—no database, and no
          private credentials required.
        </p>

        <ol className="mt-5 grid gap-4 sm:grid-cols-2 lg:grid-cols-5">
          {SCAN_STEPS.map(({ step, title, source, icon: Icon, description }) => (
            <li
              key={step}
              className="flex flex-col rounded-lg border border-slate-200 bg-slate-50/70 p-4"
            >
              <div className="flex items-center justify-between gap-2">
                <span className="inline-flex h-6 w-6 items-center justify-center rounded-full bg-blue-600 text-xs font-semibold text-white">
                  {step}
                </span>
                <Icon className="h-4 w-4 text-slate-500" aria-hidden="true" />
              </div>
              <h4 className="mt-3 text-sm font-semibold text-slate-900">{title}</h4>
              <p className="mt-0.5 font-mono text-[11px] text-blue-700">{source}</p>
              <p className="mt-2 text-xs leading-relaxed text-slate-600">{description}</p>
            </li>
          ))}
        </ol>
      </section>

      {/* Risk levels */}
      <section
        aria-labelledby="risk-levels-heading"
        className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm"
      >
        <h3 id="risk-levels-heading" className="text-base font-semibold text-slate-900">
          What Each Risk Level Advises
        </h3>
        <p className="mt-1 text-sm text-slate-600">
          Upgrade Risk scores how likely an update is to break your app (0–100). Up-to-date
          packages always score <span className="font-mono font-semibold text-slate-900">0</span>{' '}
          (Low); upgradeable packages are clamped between{' '}
          <span className="font-mono font-semibold text-slate-900">5</span> and{' '}
          <span className="font-mono font-semibold text-slate-900">100</span>.
        </p>

        <div className="mt-5 grid gap-4 sm:grid-cols-2">
          {RISK_GUIDANCE.map(({ level, range, summary, advice }) => {
            const style = RISK_LEVEL_STYLES[level];
            return (
              <div
                key={level}
                className="rounded-lg border border-slate-200 bg-slate-50/50 p-4"
              >
                <div className="flex items-center justify-between gap-2">
                  <span
                    className={`inline-flex items-center gap-1.5 rounded-full px-2.5 py-0.5 text-xs font-semibold ring-1 ring-inset ${style.badge}`}
                  >
                    <span
                      className={`h-1.5 w-1.5 rounded-full ${style.dot}`}
                      aria-hidden="true"
                    />
                    {level} Risk
                  </span>
                  <span className="font-mono text-xs font-semibold text-slate-600">
                    Score {range}
                  </span>
                </div>
                <p className="mt-2.5 text-sm font-medium text-slate-900">{summary}</p>
                <p className="mt-1 text-xs leading-relaxed text-slate-600">
                  <span className="font-semibold text-slate-700">Advice:</span> {advice}
                </p>
              </div>
            );
          })}
        </div>
      </section>

      {/* Score breakdown & Security vs Risk */}
      <div className="grid gap-6 lg:grid-cols-3">
        <section
          aria-labelledby="scoring-weights-heading"
          className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm lg:col-span-2"
        >
          <h3
            id="scoring-weights-heading"
            className="text-base font-semibold text-slate-900"
          >
            Score Breakdown
          </h3>
          <p className="mt-1 text-sm text-slate-600">
            Each upgradeable package starts at 0 and adds or subtracts the factors below:
          </p>

          <div className="mt-4 overflow-x-auto">
            <table className="w-full border-collapse text-left text-sm">
              <thead>
                <tr className="border-b border-slate-200 text-xs font-semibold uppercase tracking-wide text-slate-500">
                  <th scope="col" className="py-2 pr-4">
                    Factor
                  </th>
                  <th scope="col" className="py-2 pr-4">
                    Weight
                  </th>
                  <th scope="col" className="py-2">
                    Notes
                  </th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-100">
                {SCORE_WEIGHTS.map((row) => (
                  <tr key={row.factor}>
                    <td className="py-2.5 pr-4 font-medium text-slate-800">
                      {row.factor}
                    </td>
                    <td
                      className={`py-2.5 pr-4 font-mono text-xs font-semibold tabular-nums ${
                        row.weight.startsWith('−')
                          ? 'text-emerald-700'
                          : 'text-slate-900'
                      }`}
                    >
                      {row.weight}
                    </td>
                    <td className="py-2.5 text-xs text-slate-600">{row.note}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </section>

        <div className="space-y-4">
          <section
            aria-labelledby="security-vs-risk-heading"
            className="rounded-xl border border-slate-200 bg-white p-5 shadow-sm"
          >
            <div className="flex items-center gap-2 text-slate-900">
              <ShieldAlert className="h-4 w-4 text-rose-600" aria-hidden="true" />
              <h3 id="security-vs-risk-heading" className="text-sm font-semibold">
                Upgrade Risk vs. Security Impact
              </h3>
            </div>
            <p className="mt-2 text-xs leading-relaxed text-slate-600">
              These are scored separately on purpose: a package with a{' '}
              <span className="font-semibold text-slate-800">Critical CVE</span> may only
              need a <span className="font-semibold text-slate-800">Low-risk patch</span>.
              Use the Risk Matrix to spot high-value security fixes with minimal breakage risk.
            </p>
          </section>

          <section
            aria-labelledby="quick-wins-heading"
            className="rounded-xl border border-emerald-200 bg-emerald-50/60 p-5 shadow-sm"
          >
            <div className="flex items-center gap-2 text-emerald-900">
              <Sparkles className="h-4 w-4 text-emerald-600" aria-hidden="true" />
              <h3 id="quick-wins-heading" className="text-sm font-semibold">
                Quick Wins
              </h3>
            </div>
            <p className="mt-2 text-xs leading-relaxed text-emerald-900/80">
              A package is flagged as a <span className="font-semibold">Quick Win</span>{' '}
              when it has at least one known security advisory, an available upgrade, and a{' '}
              <span className="font-semibold">Low</span> upgrade risk level. Up-to-date
              packages with no fix available are excluded.
            </p>
          </section>

          <section
            aria-labelledby="package-health-heading"
            className="rounded-xl border border-slate-200 bg-white p-5 shadow-sm"
          >
            <div className="flex items-center gap-2 text-slate-900">
              <Activity className="h-4 w-4 text-blue-600" aria-hidden="true" />
              <h3 id="package-health-heading" className="text-sm font-semibold">
                Package Health Signals
              </h3>
            </div>
            <p className="mt-2 text-xs leading-relaxed text-slate-600">
              Deprecation notices, staleness, GitHub archived status, and OpenSSF Scorecard
              scores are surfaced separately from Upgrade Risk so you can tell when to
              replace a package instead of upgrading it.
            </p>
          </section>
        </div>
      </div>
    </div>
  );
}
