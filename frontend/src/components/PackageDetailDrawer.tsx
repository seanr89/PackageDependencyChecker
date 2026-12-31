import { useEffect, useId, useRef, useState } from 'react';
import {
  Activity,
  AlertTriangle,
  ArrowRight,
  ArrowUpCircle,
  Check,
  ChevronRight,
  Code2,
  Copy,
  ExternalLink,
  GitBranch,
  Info,
  Loader2,
  ShieldAlert,
  ShieldCheck,
  Terminal,
  X,
} from 'lucide-react';
import type {
  PackageAnalysisResult,
  ParentResolutionLikelihood,
} from '../types/analysis';
import {
  ADVISORY_SEVERITY_STYLES,
  formatEpssPercent,
  formatEpssPercentile,
  formatPublishedDate,
  getEpssBadgeStyle,
  getScorecardBadgeStyle,
  getUsageFileCount,
  getUsageReachabilityStatus,
  hasCompatibleSteppingStone,
  hasKevAdvisory,
  RISK_LEVEL_STYLES,
  SEMVER_JUMP_STYLES,
} from '../utils/risk';
import { getManualUpgradeCommand } from '../utils/upgradeCommand';

export interface PackageDetailDrawerProps {
  pkg: PackageAnalysisResult | null;
  onClose: () => void;
  canUpdate?: boolean;
  isUpdating?: boolean;
  onUpdatePackage?: (pkg: PackageAnalysisResult) => void | Promise<void>;
  primaryManifestFile?: string;
  usageScanAvailable?: boolean;
  allPackages?: PackageAnalysisResult[];
  onSelectPackage?: (pkg: PackageAnalysisResult) => void;
}

const LIKELIHOOD_STYLES: Record<
  ParentResolutionLikelihood,
  { label: string; badge: string }
> = {
  eliminates: {
    label: 'Likely eliminates',
    badge: 'bg-emerald-50 text-emerald-700 ring-emerald-600/20',
  },
  'bumps-version': {
    label: 'Likely bumps version',
    badge: 'bg-blue-50 text-blue-700 ring-blue-600/20',
  },
  unknown: {
    label: 'May resolve',
    badge: 'bg-slate-100 text-slate-700 ring-slate-500/20',
  },
  unlikely: {
    label: 'Override likely needed',
    badge: 'bg-amber-50 text-amber-800 ring-amber-600/20',
  },
};

const HTTP_URL_PATTERN = /^https?:\/\//i;

function getSafeExternalUrl(url?: string): string | null {
  if (!url) {
    return null;
  }

  const trimmed = url.trim();
  if (!HTTP_URL_PATTERN.test(trimmed)) {
    return null;
  }

  try {
    const parsed = new URL(trimmed);
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
      return null;
    }
    return trimmed;
  } catch {
    return null;
  }
}

function getRegistryUrl(pkg: PackageAnalysisResult): string | null {
  if (pkg.ecosystem === 'npm') {
    const encodedName = pkg.name
      .split('/')
      .map((segment) =>
        segment.startsWith('@')
          ? `@${encodeURIComponent(segment.slice(1))}`
          : encodeURIComponent(segment),
      )
      .join('/');
    return getSafeExternalUrl(`https://www.npmjs.com/package/${encodedName}`);
  }

  if (pkg.ecosystem === 'docker') {
    if (!pkg.isDirect) {
      return null;
    }
    const trimmed = pkg.name.trim();
    if (trimmed.startsWith('mcr.microsoft.com/')) {
      return getSafeExternalUrl(
        `https://mcr.microsoft.com/en-us/artifact/mar/${trimmed.slice('mcr.microsoft.com/'.length)}/tags`,
      );
    }
    if (!trimmed.includes('.') && !trimmed.includes(':')) {
      return trimmed.includes('/')
        ? getSafeExternalUrl(`https://hub.docker.com/r/${trimmed}`)
        : getSafeExternalUrl(`https://hub.docker.com/_/${encodeURIComponent(trimmed)}`);
    }
    return null;
  }

  return getSafeExternalUrl(
    `https://www.nuget.org/packages/${encodeURIComponent(pkg.name)}`,
  );
}

export function PackageDetailDrawer({
  pkg,
  onClose,
  canUpdate = false,
  isUpdating = false,
  onUpdatePackage,
  primaryManifestFile,
  usageScanAvailable = false,
  allPackages,
  onSelectPackage,
}: PackageDetailDrawerProps) {
  const titleId = useId();
  const panelRef = useRef<HTMLDivElement>(null);
  const onCloseRef = useRef(onClose);
  const copyResetTimerRef = useRef<number | null>(null);
  const overrideCopyResetTimerRef = useRef<number | null>(null);
  const [copyStatus, setCopyStatus] = useState<'idle' | 'copied' | 'error'>('idle');
  const [overrideCopyStatus, setOverrideCopyStatus] = useState<'idle' | 'copied' | 'error'>('idle');

  useEffect(() => {
    onCloseRef.current = onClose;
  }, [onClose]);

  useEffect(() => {
    setCopyStatus('idle');
    setOverrideCopyStatus('idle');
    if (copyResetTimerRef.current !== null) {
      window.clearTimeout(copyResetTimerRef.current);
      copyResetTimerRef.current = null;
    }
    if (overrideCopyResetTimerRef.current !== null) {
      window.clearTimeout(overrideCopyResetTimerRef.current);
      overrideCopyResetTimerRef.current = null;
    }
  }, [pkg?.id]);

  useEffect(() => {
    return () => {
      if (copyResetTimerRef.current !== null) {
        window.clearTimeout(copyResetTimerRef.current);
        copyResetTimerRef.current = null;
      }
      if (overrideCopyResetTimerRef.current !== null) {
        window.clearTimeout(overrideCopyResetTimerRef.current);
        overrideCopyResetTimerRef.current = null;
      }
    };
  }, []);

  const handleCopyText = async (
    text: string,
    setStatus: (status: 'idle' | 'copied' | 'error') => void,
    timerRef: React.MutableRefObject<number | null>,
  ) => {
    if (timerRef.current !== null) {
      window.clearTimeout(timerRef.current);
      timerRef.current = null;
    }

    try {
      if (!navigator.clipboard?.writeText) {
        throw new Error('Clipboard API unavailable');
      }
      await navigator.clipboard.writeText(text);
      setStatus('copied');
    } catch {
      setStatus('error');
    }

    timerRef.current = window.setTimeout(() => {
      setStatus('idle');
      timerRef.current = null;
    }, 2000);
  };

  const handleCopyCommand = async (command: string) => {
    await handleCopyText(command, setCopyStatus, copyResetTimerRef);
  };

  const handleCopyOverride = async (snippet: string) => {
    await handleCopyText(snippet, setOverrideCopyStatus, overrideCopyResetTimerRef);
  };

  useEffect(() => {
    if (!pkg) {
      return;
    }

    const previousFocusedElement =
      document.activeElement instanceof HTMLElement ? document.activeElement : null;

    panelRef.current?.focus();

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault();
        onCloseRef.current();
      }
    };

    document.addEventListener('keydown', handleKeyDown);
    return () => {
      document.removeEventListener('keydown', handleKeyDown);
      previousFocusedElement?.focus?.();
    };
  }, [pkg?.id]);

  if (!pkg) {
    return null;
  }

  const registryUrl = getRegistryUrl(pkg);
  const repositoryUrl = getSafeExternalUrl(pkg.repositoryUrl);
  const releaseNotesUrl = getSafeExternalUrl(pkg.releaseNotesUrl);
  const riskStyle = RISK_LEVEL_STYLES[pkg.riskLevel];
  const showSteppingStone = hasCompatibleSteppingStone(pkg);
  const targetVersion = pkg.latestCompatibleVersion ?? pkg.latestVersion;
  const isUpdatable = pkg.semVerJump !== 'None' && pkg.currentVersion !== targetVersion;
  const manualUpgrade = getManualUpgradeCommand(pkg, primaryManifestFile);
  const reachabilityStatus = getUsageReachabilityStatus(pkg, usageScanAvailable);
  const usageFileCount = getUsageFileCount(pkg);
  const isCveOnlyUsage =
    pkg.securityAdvisories.length > 0 &&
    pkg.semVerJump !== 'Major' &&
    pkg.breakingChanges.length === 0;
  const health = pkg.health;
  const publishedDate = formatPublishedDate(health?.publishedAtUtc);
  const safeScorecardUrl = getSafeExternalUrl(health?.openSsfScorecardUrl ?? undefined);
  const hasHealthSection = Boolean(
    health &&
      (health.isDeprecated ||
        (health.isArchived !== null && health.isArchived !== undefined) ||
        health.isStale ||
        publishedDate ||
        (health.openSsfScore !== null && health.openSsfScore !== undefined)),
  );

  return (
    <div
      className="fixed inset-0 z-50 flex justify-end"
      role="dialog"
      aria-modal="true"
      aria-labelledby={titleId}
    >
      {/* Backdrop */}
      <div
        data-testid="drawer-backdrop"
        className="fixed inset-0 bg-slate-900/40 backdrop-blur-[1px] transition-opacity"
        onClick={onClose}
        aria-hidden="true"
      />

      {/* Slide-over panel */}
      <div
        ref={panelRef}
        tabIndex={-1}
        className="relative z-10 flex h-full w-full max-w-2xl flex-col bg-white shadow-2xl outline-none"
      >
        {/* Header */}
        <header className="border-b border-slate-200 bg-slate-50/80 px-6 py-5">
          <div className="flex items-start justify-between gap-4">
            <div className="min-w-0 flex-1 space-y-2">
              <div className="flex flex-wrap items-center gap-2">
                <span
                  className={`inline-flex items-center rounded-md px-2 py-0.5 text-xs font-medium ring-1 ring-inset ${
                    pkg.ecosystem === 'npm'
                      ? 'bg-amber-50 text-amber-800 ring-amber-600/20'
                      : pkg.ecosystem === 'nuget'
                        ? 'bg-indigo-50 text-indigo-700 ring-indigo-600/20'
                        : 'bg-sky-50 text-sky-700 ring-sky-600/20'
                  }`}
                >
                  {pkg.ecosystem === 'npm'
                    ? 'npm'
                    : pkg.ecosystem === 'nuget'
                      ? 'NuGet'
                      : 'Docker'}
                </span>
                <span
                  className={`inline-flex items-center rounded-md px-2 py-0.5 text-xs font-medium ring-1 ring-inset ${
                    pkg.isDirect
                      ? 'bg-blue-50 text-blue-700 ring-blue-600/20'
                      : 'bg-slate-100 text-slate-600 ring-slate-500/20'
                  }`}
                >
                  {pkg.isDirect ? 'Direct' : 'Transitive'}
                </span>
                <span className="inline-flex items-center rounded-md bg-slate-100 px-2 py-0.5 text-xs font-medium capitalize text-slate-700 ring-1 ring-inset ring-slate-500/20">
                  {pkg.scope}
                </span>
                {pkg.projectName && (
                  <span
                    className="inline-flex items-center rounded-md bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-700 ring-1 ring-inset ring-slate-500/20"
                    title={pkg.manifestFile ?? pkg.projectName}
                  >
                    Project: {pkg.projectName}
                  </span>
                )}
                {health?.isDeprecated && (
                  <span className="inline-flex items-center rounded-md bg-rose-50 px-2 py-0.5 text-xs font-semibold text-rose-700 ring-1 ring-inset ring-rose-600/20">
                    Deprecated
                  </span>
                )}
                {health?.isArchived === true && (
                  <span className="inline-flex items-center rounded-md bg-slate-200 px-2 py-0.5 text-xs font-semibold text-slate-700 ring-1 ring-inset ring-slate-400/30">
                    Archived
                  </span>
                )}
                {health?.isStale && (
                  <span className="inline-flex items-center rounded-md bg-amber-50 px-2 py-0.5 text-xs font-semibold text-amber-800 ring-1 ring-inset ring-amber-600/20">
                    Stale
                  </span>
                )}
                {hasKevAdvisory(pkg) && (
                  <span className="inline-flex items-center rounded-md bg-red-700 px-2 py-0.5 text-xs font-bold uppercase tracking-wide text-white">
                    CISA KEV
                  </span>
                )}
              </div>

              <h2
                id={titleId}
                className="break-words font-mono text-xl font-bold tracking-tight text-slate-900"
              >
                {pkg.name}
              </h2>

              <div className="flex flex-wrap items-center gap-2 text-sm">
                <span className="inline-flex items-center gap-1.5 font-mono text-slate-700">
                  <span className="rounded bg-white px-1.5 py-0.5 text-xs ring-1 ring-inset ring-slate-200">
                    {pkg.currentVersion}
                  </span>
                  <ArrowRight className="h-3.5 w-3.5 text-slate-400" aria-hidden="true" />
                  <span className="rounded bg-white px-1.5 py-0.5 text-xs font-semibold text-slate-900 ring-1 ring-inset ring-slate-300">
                    {pkg.latestVersion}
                  </span>
                </span>
                <span
                  className={`inline-flex items-center rounded-full px-2 py-0.5 text-xs font-medium ring-1 ring-inset ${SEMVER_JUMP_STYLES[pkg.semVerJump]}`}
                >
                  {pkg.semVerJump === 'None' ? 'Up to date' : `${pkg.semVerJump} jump`}
                </span>
              </div>

              {showSteppingStone && (
                <div
                  role="note"
                  className="mt-2 flex items-start gap-2 rounded-lg border border-blue-200 bg-blue-50 px-3 py-2 text-xs text-blue-900"
                >
                  <Info className="mt-0.5 h-3.5 w-3.5 shrink-0 text-blue-600" aria-hidden="true" />
                  <span>
                    Compatible stepping-stone:{' '}
                    <span className="font-mono font-semibold">
                      {pkg.latestCompatibleVersion}
                    </span>{' '}
                    supports your current target runtime (latest is{' '}
                    <span className="font-mono">{pkg.latestVersion}</span>).
                  </span>
                </div>
              )}

              {health?.isDeprecated && (
                <div
                  role="status"
                  aria-label="Deprecation notice"
                  className="mt-2 flex items-start gap-2 rounded-lg border border-rose-200 bg-rose-50 px-3 py-2 text-xs text-rose-900"
                >
                  <AlertTriangle className="mt-0.5 h-3.5 w-3.5 shrink-0 text-rose-600" aria-hidden="true" />
                  <div className="space-y-0.5">
                    <p className="font-semibold">Package deprecated</p>
                    <p className="leading-relaxed">
                      {health.deprecationMessage ?? 'This package has been deprecated by its publisher.'}
                    </p>
                    {health.alternatePackage && (
                      <p>
                        Suggested replacement:{' '}
                        <span className="font-mono font-semibold">{health.alternatePackage}</span>
                      </p>
                    )}
                  </div>
                </div>
              )}

              {(registryUrl || repositoryUrl || releaseNotesUrl || (onUpdatePackage && isUpdatable)) && (
                <div className="flex flex-wrap items-center gap-2 pt-1">
                  {onUpdatePackage && isUpdatable && (
                    <button
                      type="button"
                      disabled={!canUpdate || isUpdating}
                      onClick={() => void onUpdatePackage(pkg)}
                      title={
                        !canUpdate
                          ? 'Attach a local repository path to apply package updates'
                          : `Update ${pkg.name} to ${targetVersion}`
                      }
                      className="inline-flex items-center gap-1.5 rounded-md bg-blue-600 px-3 py-1 text-xs font-semibold text-white shadow-sm transition-colors hover:bg-blue-700 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-1 disabled:cursor-not-allowed disabled:bg-slate-300 disabled:text-slate-500"
                    >
                      {isUpdating ? (
                        <Loader2 className="h-3.5 w-3.5 animate-spin" aria-hidden="true" />
                      ) : (
                        <ArrowUpCircle className="h-3.5 w-3.5" aria-hidden="true" />
                      )}
                      {isUpdating ? 'Updating...' : `Update to ${targetVersion}`}
                    </button>
                  )}
                  {registryUrl && (
                    <a
                      href={registryUrl}
                      target="_blank"
                      rel="noopener noreferrer"
                      className="inline-flex items-center gap-1 rounded-md border border-slate-200 bg-white px-2.5 py-1 text-xs font-medium text-slate-700 transition-colors hover:border-slate-300 hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                    >
                      {pkg.ecosystem === 'npm'
                        ? 'npm Registry'
                        : pkg.ecosystem === 'nuget'
                          ? 'NuGet Gallery'
                          : 'Container Registry'}
                      <ExternalLink className="h-3 w-3 text-slate-400" aria-hidden="true" />
                    </a>
                  )}
                  {repositoryUrl && (
                    <a
                      href={repositoryUrl}
                      target="_blank"
                      rel="noopener noreferrer"
                      className="inline-flex items-center gap-1 rounded-md border border-slate-200 bg-white px-2.5 py-1 text-xs font-medium text-slate-700 transition-colors hover:border-slate-300 hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                    >
                      Repository
                      <ExternalLink className="h-3 w-3 text-slate-400" aria-hidden="true" />
                    </a>
                  )}
                  {releaseNotesUrl && (
                    <a
                      href={releaseNotesUrl}
                      target="_blank"
                      rel="noopener noreferrer"
                      className="inline-flex items-center gap-1 rounded-md border border-slate-200 bg-white px-2.5 py-1 text-xs font-medium text-slate-700 transition-colors hover:border-slate-300 hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                    >
                      Release Notes
                      <ExternalLink className="h-3 w-3 text-slate-400" aria-hidden="true" />
                    </a>
                  )}
                </div>
              )}

              {manualUpgrade && (
                <div className="pt-1.5 space-y-1.5">
                  {manualUpgrade.strategy === 'parent-upgrade' && (
                    <div className="flex flex-wrap items-center gap-1.5">
                      <span className="inline-flex items-center rounded-md bg-emerald-50 px-2 py-0.5 text-[11px] font-semibold text-emerald-700 ring-1 ring-inset ring-emerald-600/20">
                        Recommended: Upgrade direct parent
                      </span>
                    </div>
                  )}
                  {manualUpgrade.strategy === 'override' && (
                    <div className="flex flex-wrap items-center gap-1.5">
                      <span className="inline-flex items-center rounded-md bg-amber-50 px-2 py-0.5 text-[11px] font-semibold text-amber-800 ring-1 ring-inset ring-amber-600/20">
                        Transitive override / pin
                      </span>
                    </div>
                  )}
                  <div className="flex items-center gap-2 rounded-lg border border-slate-200 bg-white px-2.5 py-1.5 shadow-2xs">
                    <Terminal
                      className="h-3.5 w-3.5 shrink-0 text-slate-400"
                      aria-hidden="true"
                    />
                    <code
                      data-testid="manual-upgrade-command"
                      className="min-w-0 flex-1 overflow-x-auto whitespace-nowrap font-mono text-xs text-slate-800"
                    >
                      {manualUpgrade.command}
                    </code>
                    <button
                      type="button"
                      onClick={() => void handleCopyCommand(manualUpgrade.command)}
                      aria-label={
                        copyStatus === 'copied'
                          ? 'Copied upgrade command'
                          : 'Copy manual upgrade command'
                      }
                      className="inline-flex shrink-0 items-center gap-1 rounded-md border border-slate-200 bg-slate-50 px-2 py-1 text-xs font-medium text-slate-700 transition-colors hover:border-slate-300 hover:bg-slate-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                    >
                      {copyStatus === 'copied' ? (
                        <>
                          <Check className="h-3 w-3 text-emerald-600" aria-hidden="true" />
                          <span className="text-emerald-700">Copied</span>
                        </>
                      ) : copyStatus === 'error' ? (
                        <span className="text-rose-600">Copy failed</span>
                      ) : (
                        <>
                          <Copy className="h-3 w-3 text-slate-500" aria-hidden="true" />
                          <span>Copy</span>
                        </>
                      )}
                    </button>
                  </div>
                  {manualUpgrade.note && (
                    <p className="text-xs text-slate-500">{manualUpgrade.note}</p>
                  )}
                  {(manualUpgrade.overrideSnippet || manualUpgrade.overrideCommand) && (
                    <div className="space-y-1 pt-0.5">
                      <p className="text-[11px] font-medium text-slate-600">
                        {manualUpgrade.strategy === 'parent-upgrade'
                          ? manualUpgrade.overrideSnippet
                            ? 'Alternative: Pin via overrides'
                            : 'Alternative: Pin via direct PackageReference'
                          : 'package.json overrides snippet'}
                      </p>
                      <div className="flex items-center gap-2 rounded-lg border border-dashed border-slate-300 bg-slate-50/80 px-2.5 py-1.5">
                        <code
                          data-testid="manual-override-snippet"
                          className="min-w-0 flex-1 overflow-x-auto whitespace-nowrap font-mono text-xs text-slate-700"
                        >
                          {manualUpgrade.overrideSnippet ?? manualUpgrade.overrideCommand}
                        </code>
                        <button
                          type="button"
                          onClick={() =>
                            void handleCopyOverride(
                              (manualUpgrade.overrideSnippet ?? manualUpgrade.overrideCommand)!,
                            )
                          }
                          aria-label={
                            overrideCopyStatus === 'copied'
                              ? 'Copied override snippet'
                              : 'Copy override snippet'
                          }
                          className="inline-flex shrink-0 items-center gap-1 rounded-md border border-slate-200 bg-white px-2 py-1 text-xs font-medium text-slate-700 transition-colors hover:border-slate-300 hover:bg-slate-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                        >
                          {overrideCopyStatus === 'copied' ? (
                            <>
                              <Check className="h-3 w-3 text-emerald-600" aria-hidden="true" />
                              <span className="text-emerald-700">Copied</span>
                            </>
                          ) : overrideCopyStatus === 'error' ? (
                            <span className="text-rose-600">Copy failed</span>
                          ) : (
                            <>
                              <Copy className="h-3 w-3 text-slate-500" aria-hidden="true" />
                              <span>Copy</span>
                            </>
                          )}
                        </button>
                      </div>
                      {manualUpgrade.overrideNote && (
                        <p className="text-[11px] text-slate-500">{manualUpgrade.overrideNote}</p>
                      )}
                    </div>
                  )}
                </div>
              )}
            </div>

            <button
              type="button"
              onClick={onClose}
              aria-label="Close package details"
              className="rounded-lg p-1.5 text-slate-500 transition-colors hover:bg-slate-200/70 hover:text-slate-900 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
            >
              <X className="h-5 w-5" aria-hidden="true" />
            </button>
          </div>
        </header>

        {/* Scrollable body */}
        <div className="flex-1 space-y-6 overflow-y-auto px-6 py-5">
          {/* Why this score? */}
          <section aria-labelledby={`${titleId}-score`}>
            <div className="mb-3 flex items-center justify-between gap-2">
              <h3
                id={`${titleId}-score`}
                className="text-sm font-semibold text-slate-900"
              >
                Why this score?
              </h3>
              <div className="flex items-center gap-2">
                <span
                  className={`inline-flex items-center gap-1.5 rounded-full px-2.5 py-0.5 text-xs font-semibold ring-1 ring-inset ${riskStyle.badge}`}
                >
                  <span
                    className={`h-1.5 w-1.5 rounded-full ${riskStyle.dot}`}
                    aria-hidden="true"
                  />
                  {pkg.riskLevel}
                </span>
                <span className="font-mono text-sm font-bold tabular-nums text-slate-900">
                  {pkg.riskScore}
                  <span className="text-xs font-normal text-slate-500">/100</span>
                </span>
              </div>
            </div>

            {pkg.riskFactors.length > 0 ? (
              <ul className="list-disc space-y-1.5 rounded-xl border border-slate-200 bg-slate-50/60 py-3 pl-8 pr-4 text-sm text-slate-700">
                {pkg.riskFactors.map((factor, index) => (
                  <li key={`${factor}-${index}`}>{factor}</li>
                ))}
              </ul>
            ) : (
              <p className="rounded-xl border border-dashed border-slate-200 bg-slate-50/50 px-4 py-3 text-sm text-slate-500">
                No specific risk factors recorded for this package.
              </p>
            )}
          </section>

          {/* Package Health */}
          {hasHealthSection && health && (
            <section aria-labelledby={`${titleId}-health`}>
              <div className="mb-3 flex items-center gap-2">
                <Activity className="h-4 w-4 text-slate-600" aria-hidden="true" />
                <h3
                  id={`${titleId}-health`}
                  className="text-sm font-semibold text-slate-900"
                >
                  Package Health
                </h3>
              </div>

              <div className="space-y-3 rounded-xl border border-slate-200 bg-slate-50/60 p-4 text-sm text-slate-700">
                <div className="flex flex-wrap items-center gap-1.5">
                  {health.isDeprecated && (
                    <span className="inline-flex items-center rounded-full bg-rose-50 px-2.5 py-0.5 text-xs font-semibold text-rose-700 ring-1 ring-inset ring-rose-600/20">
                      Deprecated
                    </span>
                  )}
                  {health.isArchived === true && (
                    <span className="inline-flex items-center rounded-full bg-slate-200 px-2.5 py-0.5 text-xs font-semibold text-slate-700 ring-1 ring-inset ring-slate-400/30">
                      Archived on GitHub
                    </span>
                  )}
                  {health.isStale && (
                    <span className="inline-flex items-center rounded-full bg-amber-50 px-2.5 py-0.5 text-xs font-semibold text-amber-800 ring-1 ring-inset ring-amber-600/20">
                      Stale
                    </span>
                  )}
                  {!health.isDeprecated && health.isArchived !== true && !health.isStale && (
                    <span className="inline-flex items-center rounded-full bg-emerald-50 px-2.5 py-0.5 text-xs font-semibold text-emerald-700 ring-1 ring-inset ring-emerald-600/20">
                      Active
                    </span>
                  )}
                </div>

                {health.isDeprecated && (
                  <p className="leading-relaxed text-rose-900">
                    {health.deprecationMessage ?? 'This package has been deprecated by its publisher.'}
                    {health.alternatePackage && (
                      <>
                        {' '}
                        Suggested replacement:{' '}
                        <span className="font-mono font-semibold">{health.alternatePackage}</span>
                      </>
                    )}
                  </p>
                )}

                <dl className="grid gap-2 text-xs sm:grid-cols-2">
                  {publishedDate && (
                    <div className="rounded-lg border border-slate-200 bg-white px-3 py-2">
                      <dt className="font-medium text-slate-500">Last published</dt>
                      <dd className="mt-0.5 font-mono font-semibold text-slate-900">
                        {publishedDate}
                        {health.isStale ? (
                          <span className="ml-1.5 font-sans font-medium text-amber-700">
                            (stale)
                          </span>
                        ) : null}
                      </dd>
                    </div>
                  )}

                  {health.isArchived !== null && health.isArchived !== undefined && (
                    <div className="rounded-lg border border-slate-200 bg-white px-3 py-2">
                      <dt className="font-medium text-slate-500">Repository status</dt>
                      <dd className="mt-0.5 font-semibold text-slate-900">
                        {health.isArchived ? 'Archived on GitHub' : 'Active (not archived)'}
                      </dd>
                    </div>
                  )}

                  {health.openSsfScore !== null && health.openSsfScore !== undefined && (
                    <div className="rounded-lg border border-slate-200 bg-white px-3 py-2 sm:col-span-2">
                      <dt className="font-medium text-slate-500">OpenSSF Scorecard</dt>
                      <dd className="mt-1 flex flex-wrap items-center gap-2">
                        <span
                          className={`inline-flex items-center rounded-full px-2.5 py-0.5 text-xs font-semibold tabular-nums ring-1 ring-inset ${getScorecardBadgeStyle(health.openSsfScore)}`}
                        >
                          {health.openSsfScore.toFixed(1)} / 10
                        </span>
                        {safeScorecardUrl && (
                          <a
                            href={safeScorecardUrl}
                            target="_blank"
                            rel="noopener noreferrer"
                            className="inline-flex items-center gap-1 text-xs font-medium text-blue-700 hover:text-blue-800 hover:underline focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                          >
                            View Scorecard
                            <ExternalLink className="h-3 w-3" aria-hidden="true" />
                          </a>
                        )}
                      </dd>
                    </div>
                  )}
                </dl>
              </div>
            </section>
          )}

          {/* Breaking Changes */}
          <section aria-labelledby={`${titleId}-breaking`}>
            <div className="mb-3 flex items-center gap-2">
              <AlertTriangle className="h-4 w-4 text-amber-600" aria-hidden="true" />
              <h3
                id={`${titleId}-breaking`}
                className="text-sm font-semibold text-slate-900"
              >
                Breaking Changes
              </h3>
              <span className="inline-flex items-center rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium tabular-nums text-slate-600">
                {pkg.breakingChanges.length}
              </span>
            </div>

            {pkg.breakingChanges.length > 0 ? (
              <div className="space-y-2.5">
                {pkg.breakingChanges.map((item, index) => {
                  const safeSourceUrl = getSafeExternalUrl(item.sourceUrl);
                  return (
                    <details
                      key={`${item.version}-${item.title}-${index}`}
                      open={index === 0}
                      className="group rounded-xl border border-amber-200 bg-amber-50/40"
                    >
                      <summary className="flex cursor-pointer list-none items-center justify-between gap-3 px-4 py-3 text-left text-sm font-medium text-slate-900 focus:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-amber-500">
                        <div className="flex min-w-0 items-center gap-2">
                          <ChevronRight
                            className="h-4 w-4 shrink-0 text-amber-700 transition-transform group-open:rotate-90"
                            aria-hidden="true"
                          />
                          <span className="shrink-0 rounded bg-amber-100 px-1.5 py-0.5 font-mono text-xs font-semibold text-amber-900 ring-1 ring-inset ring-amber-600/20">
                            {item.version}
                          </span>
                          <span className="truncate">{item.title}</span>
                        </div>
                      </summary>

                      <div className="space-y-3 border-t border-amber-200/80 bg-white px-4 py-3 text-sm text-slate-700">
                        <p className="whitespace-pre-wrap leading-relaxed">
                          {item.description}
                        </p>

                        {item.matchedSymbols.length > 0 && (
                          <div className="space-y-1.5">
                            <p className="text-xs font-medium text-slate-500">
                              Matched symbols
                            </p>
                            <div className="flex flex-wrap gap-1.5">
                              {item.matchedSymbols.map((symbol) => (
                                <span
                                  key={symbol}
                                  className="inline-flex items-center rounded-md bg-amber-100 px-2 py-0.5 font-mono text-xs font-semibold text-amber-900 ring-1 ring-inset ring-amber-600/25"
                                >
                                  {symbol}
                                </span>
                              ))}
                            </div>
                          </div>
                        )}

                        {safeSourceUrl && (
                          <a
                            href={safeSourceUrl}
                            target="_blank"
                            rel="noopener noreferrer"
                            className="inline-flex items-center gap-1 text-xs font-medium text-blue-700 hover:text-blue-800 hover:underline focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                          >
                            View release source
                            <ExternalLink className="h-3 w-3" aria-hidden="true" />
                          </a>
                        )}
                      </div>
                    </details>
                  );
                })}
              </div>
            ) : (
              <p className="rounded-xl border border-dashed border-slate-200 bg-slate-50/50 px-4 py-3 text-sm text-slate-500">
                No breaking changes detected between the current and latest versions.
              </p>
            )}
          </section>

          {/* Security Advisories */}
          <section aria-labelledby={`${titleId}-advisories`}>
            <div className="mb-3 flex items-center gap-2">
              {pkg.securityAdvisories.length > 0 ? (
                <ShieldAlert className="h-4 w-4 text-red-600" aria-hidden="true" />
              ) : (
                <ShieldCheck className="h-4 w-4 text-emerald-600" aria-hidden="true" />
              )}
              <h3
                id={`${titleId}-advisories`}
                className="text-sm font-semibold text-slate-900"
              >
                Security Advisories
              </h3>
              <span className="inline-flex items-center rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium tabular-nums text-slate-600">
                {pkg.securityAdvisories.length}
              </span>
            </div>

            {pkg.securityAdvisories.length > 0 ? (
              <ul className="space-y-2.5">
                {pkg.securityAdvisories.map((advisory) => {
                  const severityStyle = ADVISORY_SEVERITY_STYLES[advisory.severity];
                  const safeRefUrl = getSafeExternalUrl(advisory.referenceUrl);
                  const isKev = advisory.isKnownExploited === true;
                  const epssLabel = formatEpssPercent(advisory.epssScore);
                  const epssPctLabel = formatEpssPercentile(advisory.epssPercentile);

                  return (
                    <li
                      key={advisory.id}
                      className={`space-y-2 rounded-xl border p-4 shadow-sm ${
                        isKev
                          ? 'border-rose-300 bg-rose-50/40'
                          : 'border-slate-200 bg-white'
                      }`}
                    >
                      <div className="flex flex-wrap items-center justify-between gap-2">
                        <div className="flex flex-wrap items-center gap-2">
                          <span
                            className={`inline-flex items-center rounded-full px-2 py-0.5 text-xs font-semibold ring-1 ring-inset ${severityStyle.badge}`}
                          >
                            {advisory.severity}
                          </span>
                          <span className="font-mono text-xs font-semibold text-slate-900">
                            {advisory.id}
                          </span>
                          {isKev && (
                            <span className="inline-flex items-center gap-1 rounded-full bg-red-700 px-2 py-0.5 text-[11px] font-bold text-white">
                              CISA KEV · Actively Exploited
                            </span>
                          )}
                          {isKev && advisory.kevDateAdded && (
                            <span className="text-[11px] font-medium text-red-800">
                              Added {advisory.kevDateAdded}
                            </span>
                          )}
                        </div>

                        {advisory.fixedInVersion && (
                          <span className="rounded-md bg-emerald-50 px-2 py-0.5 text-xs font-medium text-emerald-800 ring-1 ring-inset ring-emerald-600/20">
                            Fixed in{' '}
                            <span className="font-mono font-semibold">
                              {advisory.fixedInVersion}
                            </span>
                          </span>
                        )}
                      </div>

                      {epssLabel !== null && (
                        <div className="flex flex-wrap items-center gap-2">
                          <span
                            className={`inline-flex items-center rounded-md px-2 py-0.5 text-xs font-semibold tabular-nums ring-1 ring-inset ${getEpssBadgeStyle(advisory.epssScore!)}`}
                          >
                            EPSS {epssLabel}
                          </span>
                          {epssPctLabel && (
                            <span className="text-xs text-slate-600">
                              ({epssPctLabel} percentile)
                            </span>
                          )}
                        </div>
                      )}

                      <p className="text-sm leading-relaxed text-slate-700">
                        {advisory.summary}
                      </p>

                      {safeRefUrl && (
                        <a
                          href={safeRefUrl}
                          target="_blank"
                          rel="noopener noreferrer"
                          className="inline-flex items-center gap-1 text-xs font-medium text-blue-700 hover:text-blue-800 hover:underline focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                        >
                          Advisory reference
                          <ExternalLink className="h-3 w-3" aria-hidden="true" />
                        </a>
                      )}
                    </li>
                  );
                })}
              </ul>
            ) : (
              <p className="rounded-xl border border-dashed border-slate-200 bg-slate-50/50 px-4 py-3 text-sm text-slate-500">
                No known security advisories affect this version.
              </p>
            )}
          </section>

          {/* Codebase Usage */}
          <section aria-labelledby={`${titleId}-usage`}>
            <div className="mb-3 flex flex-wrap items-center gap-2">
              <Code2 className="h-4 w-4 text-slate-600" aria-hidden="true" />
              <h3
                id={`${titleId}-usage`}
                className="text-sm font-semibold text-slate-900"
              >
                Codebase Usage
              </h3>
              <span className="inline-flex items-center rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium tabular-nums text-slate-600">
                {pkg.usageLocations.length}
              </span>
              {reachabilityStatus === 'imported' && (
                <span className="inline-flex items-center rounded-full bg-indigo-50 px-2.5 py-0.5 text-xs font-semibold text-indigo-700 ring-1 ring-inset ring-indigo-600/20">
                  Imported in repo
                </span>
              )}
              {reachabilityStatus === 'no-direct-imports' && (
                <span className="inline-flex items-center rounded-full bg-slate-100 px-2.5 py-0.5 text-xs font-medium text-slate-600 ring-1 ring-inset ring-slate-400/25">
                  No direct imports found
                </span>
              )}
            </div>

            {reachabilityStatus === 'imported' ? (
              <div className="space-y-2.5">
                <div
                  role="status"
                  aria-label="Codebase reachability summary"
                  className="flex items-start gap-2 rounded-lg border border-indigo-200 bg-indigo-50/70 px-3 py-2 text-xs text-indigo-950"
                >
                  <Info className="mt-0.5 h-3.5 w-3.5 shrink-0 text-indigo-600" aria-hidden="true" />
                  <div className="space-y-0.5">
                    <p>
                      <span className="font-semibold">Imported in repo:</span>{' '}
                      {pkg.usageLocations.length}{' '}
                      {pkg.usageLocations.length === 1 ? 'match' : 'matches'} across{' '}
                      {usageFileCount} {usageFileCount === 1 ? 'file' : 'files'}.
                    </p>
                    {isCveOnlyUsage && (
                      <p className="text-indigo-900/80">
                        Collected for CVE reachability triage. Does not add the +25 upgrade risk
                        penalty reserved for Major or breaking upgrades.
                      </p>
                    )}
                  </div>
                </div>
                <ul className="space-y-2.5">
                  {pkg.usageLocations.map((location, index) => (
                    <li
                      key={`${location.filePath}:${location.lineNumber}-${index}`}
                      className="overflow-hidden rounded-xl border border-slate-200 bg-white"
                    >
                      <div className="border-b border-slate-200 bg-slate-50 px-3 py-1.5 font-mono text-xs font-medium text-slate-700">
                        {location.filePath}:{location.lineNumber}
                      </div>
                      <pre className="overflow-x-auto bg-slate-950 px-3 py-2.5 font-mono text-xs leading-relaxed text-slate-100">
                        <code>{location.snippet}</code>
                      </pre>
                    </li>
                  ))}
                </ul>
              </div>
            ) : reachabilityStatus === 'no-direct-imports' ? (
              <div
                role="status"
                aria-label="No direct imports caveat"
                className="flex items-start gap-2 rounded-xl border border-dashed border-slate-300 bg-slate-50/70 px-4 py-3 text-sm text-slate-700"
              >
                <Info className="mt-0.5 h-4 w-4 shrink-0 text-slate-500" aria-hidden="true" />
                <div className="space-y-1">
                  <p className="font-medium text-slate-800">
                    No direct imports found in scanned source files.
                  </p>
                  <p className="text-xs leading-relaxed text-slate-600">
                    Static scanning does not guarantee the package is unreachable. Transitive
                    dependencies, indirect calls, dynamic imports, reflection, dependency
                    injection, or runtime plugins may still invoke it.
                  </p>
                </div>
              </div>
            ) : usageScanAvailable && !pkg.isDirect ? (
              <p className="rounded-xl border border-dashed border-slate-200 bg-slate-50/50 px-4 py-3 text-sm text-slate-500">
                Direct import scanning runs for direct npm and NuGet dependencies only. This
                transitive package may still be reachable indirectly through parent dependencies.
              </p>
            ) : (
              <p className="rounded-xl border border-dashed border-slate-200 bg-slate-50/50 px-4 py-3 text-sm text-slate-500">
                No codebase usage locations captured. Provide a local repository path when scanning
                direct Major, breaking, or vulnerable packages to inspect references.
              </p>
            )}
          </section>

          {/* Why is this installed? / Dependency Paths */}
          <section aria-labelledby={`${titleId}-chain`}>
            {(() => {
              const parentRecs = pkg.parentRecommendations ?? [];
              const allChains =
                pkg.dependencyChains && pkg.dependencyChains.length > 0
                  ? pkg.dependencyChains
                  : pkg.dependencyChain.length > 0
                    ? [pkg.dependencyChain]
                    : [];
              const totalChainCount = pkg.totalDependencyChainCount ?? allChains.length;
              const isTruncated = totalChainCount > allChains.length;

              const findMatchingPackage = (
                name: string,
                explicitId?: string,
              ): PackageAnalysisResult | undefined => {
                if (!allPackages || allPackages.length === 0) {
                  return undefined;
                }
                if (explicitId) {
                  const byId = allPackages.find((p) => p.id === explicitId);
                  if (byId) return byId;
                }
                const targetManifestId = pkg.manifestId ?? null;
                const lower = name.toLowerCase();
                return allPackages.find(
                  (p) =>
                    p.id !== pkg.id &&
                    (p.manifestId ?? null) === targetManifestId &&
                    p.name.toLowerCase() === lower,
                );
              };

              const renderChainRow = (chain: string[], key: string) => (
                <li
                  key={key}
                  className="flex flex-wrap items-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-2"
                >
                  {chain.map((node, nodeIdx) => {
                    const isLeaf = nodeIdx === chain.length - 1;
                    const match =
                      !isLeaf && onSelectPackage ? findMatchingPackage(node) : undefined;
                    return (
                      <span
                        key={`${node}-${nodeIdx}`}
                        className="inline-flex items-center gap-1.5"
                      >
                        {nodeIdx > 0 && (
                          <ChevronRight
                            className="h-3.5 w-3.5 text-slate-400"
                            aria-hidden="true"
                          />
                        )}
                        {match && onSelectPackage ? (
                          <button
                            type="button"
                            onClick={() => onSelectPackage(match)}
                            aria-label={`Jump to ${node}`}
                            className="rounded-md bg-slate-50 px-2 py-0.5 font-mono text-xs text-blue-700 ring-1 ring-inset ring-slate-200 transition-colors hover:bg-blue-50 hover:ring-blue-300 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                          >
                            {node}
                          </button>
                        ) : (
                          <span
                            className={`rounded-md px-2 py-0.5 font-mono text-xs ring-1 ring-inset ${
                              isLeaf
                                ? 'bg-blue-50 font-semibold text-blue-800 ring-blue-600/20'
                                : 'bg-white text-slate-700 ring-slate-200'
                            }`}
                          >
                            {node}
                          </span>
                        )}
                      </span>
                    );
                  })}
                </li>
              );

              return (
                <>
                  <div className="mb-3 flex flex-wrap items-center gap-2">
                    <GitBranch className="h-4 w-4 text-slate-600" aria-hidden="true" />
                    <h3
                      id={`${titleId}-chain`}
                      className="text-sm font-semibold text-slate-900"
                    >
                      Why is this installed?
                    </h3>
                    {parentRecs.length > 0 && (
                      <span className="inline-flex items-center rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium tabular-nums text-slate-600">
                        {parentRecs.length}{' '}
                        {parentRecs.length === 1 ? 'direct parent' : 'direct parents'} ·{' '}
                        {allChains.length} {allChains.length === 1 ? 'path' : 'paths'}
                      </span>
                    )}
                    {parentRecs.length === 0 && allChains.length > 1 && (
                      <span className="inline-flex items-center rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium tabular-nums text-slate-600">
                        {allChains.length} paths
                      </span>
                    )}
                    {isTruncated && (
                      <span className="text-xs text-slate-500">
                        Showing {allChains.length} of {totalChainCount} paths
                      </span>
                    )}
                  </div>

                  {parentRecs.length > 0 ? (
                    <nav aria-label="Dependency path" className="space-y-3">
                      <ul className="space-y-3">
                        {parentRecs.map((rec) => {
                          const targetVersion =
                            rec.parentLatestCompatibleVersion || rec.parentLatestVersion;
                          const likelihoodStyle = LIKELIHOOD_STYLES[rec.resolutionLikelihood];
                          const parentRiskStyle = RISK_LEVEL_STYLES[rec.parentRiskLevel];
                          const parentMatch = findMatchingPackage(
                            rec.parentName,
                            rec.parentPackageId,
                          );
                          const hasParentUpgrade =
                            rec.parentSemVerJump !== 'None' &&
                            rec.parentCurrentVersion !== targetVersion;

                          return (
                            <li
                              key={rec.parentPackageId}
                              className="space-y-2.5 rounded-xl border border-slate-200 bg-slate-50/70 p-4"
                            >
                              <div className="flex flex-wrap items-start justify-between gap-2">
                                <div className="flex flex-wrap items-center gap-2">
                                  {parentMatch && onSelectPackage ? (
                                    <button
                                      type="button"
                                      onClick={() => onSelectPackage(parentMatch)}
                                      aria-label={`Jump to parent package ${rec.parentName}`}
                                      className="inline-flex items-center gap-1 rounded-md bg-white px-2.5 py-1 font-mono text-sm font-semibold text-blue-700 shadow-2xs ring-1 ring-inset ring-slate-300 transition-colors hover:bg-blue-50 hover:ring-blue-400 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                                    >
                                      {rec.parentName}
                                      <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
                                    </button>
                                  ) : (
                                    <span className="font-mono text-sm font-semibold text-slate-900">
                                      {rec.parentName}
                                    </span>
                                  )}

                                  <span className="inline-flex items-center gap-1 font-mono text-xs text-slate-600">
                                    <span>{rec.parentCurrentVersion}</span>
                                    {hasParentUpgrade && (
                                      <>
                                        <ArrowRight
                                          className="h-3 w-3 text-slate-400"
                                          aria-hidden="true"
                                        />
                                        <span className="font-semibold text-slate-900">
                                          {targetVersion}
                                        </span>
                                      </>
                                    )}
                                  </span>
                                </div>

                                <div className="flex flex-wrap items-center gap-1.5">
                                  <span
                                    className={`inline-flex items-center rounded-full px-2 py-0.5 text-[11px] font-semibold ring-1 ring-inset ${likelihoodStyle.badge}`}
                                  >
                                    {likelihoodStyle.label}
                                  </span>
                                  <span
                                    className={`inline-flex items-center rounded-full px-2 py-0.5 text-[11px] font-medium ring-1 ring-inset ${parentRiskStyle.badge}`}
                                  >
                                    {rec.parentRiskLevel}
                                  </span>
                                  <span className="inline-flex items-center rounded-md bg-white px-1.5 py-0.5 text-[11px] font-medium capitalize text-slate-600 ring-1 ring-inset ring-slate-200">
                                    {rec.parentScope}
                                  </span>
                                  {rec.targetDependencyRange && (
                                    <span className="inline-flex items-center rounded-md bg-white px-1.5 py-0.5 font-mono text-[11px] text-slate-700 ring-1 ring-inset ring-slate-200">
                                      range: {rec.targetDependencyRange}
                                    </span>
                                  )}
                                </div>
                              </div>

                              <p className="text-xs leading-relaxed text-slate-700">
                                {rec.summary}
                              </p>

                              {rec.paths.length > 0 && (
                                <ul className="space-y-1.5">
                                  {rec.paths.map((chain, chainIdx) =>
                                    renderChainRow(chain, `${rec.parentPackageId}-path-${chainIdx}`),
                                  )}
                                </ul>
                              )}
                            </li>
                          );
                        })}
                      </ul>
                    </nav>
                  ) : allChains.length > 0 ? (
                    <nav
                      aria-label="Dependency path"
                      className="rounded-xl border border-slate-200 bg-slate-50/70 p-3"
                    >
                      <ul className="space-y-1.5">
                        {allChains.map((chain, chainIdx) =>
                          renderChainRow(chain, `chain-${chainIdx}`),
                        )}
                      </ul>
                    </nav>
                  ) : (
                    <p className="rounded-xl border border-dashed border-slate-200 bg-slate-50/50 px-4 py-3 text-sm text-slate-500">
                      No dependency chain path recorded for this package.
                    </p>
                  )}
                </>
              );
            })()}
          </section>
        </div>
      </div>
    </div>
  );
}
