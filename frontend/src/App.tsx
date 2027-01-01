import { useEffect, useMemo, useRef, useState } from 'react';
import {
  AlertCircle,
  BookOpen,
  CheckCircle2,
  RotateCcw,
  ShieldCheck,
  X,
} from 'lucide-react';
import {
  getAnalysis,
  rollbackPackageUpdates,
  subscribeAnalysisEvents,
} from './api/analyzerClient';
import { DependencyTable } from './components/DependencyTable';
import { ExportMenu } from './components/ExportMenu';
import { HowItWorksPage } from './components/HowItWorksPage';
import { PackageDetailDrawer } from './components/PackageDetailDrawer';
import { PackageUpdateModal } from './components/PackageUpdateModal';
import { ProgressStepper } from './components/ProgressStepper';
import { QuickWinsBranchModal } from './components/QuickWinsBranchModal';
import { RiskMatrix } from './components/RiskMatrix';
import { SummaryCards } from './components/SummaryCards';
import { UploadPanel } from './components/UploadPanel';
import { WarningsBanner } from './components/WarningsBanner';
import type {
  AnalysisJobAccepted,
  AnalysisProgressEvent,
  AnalysisResponse,
  AnalysisStage,
  CreateQuickWinsBranchResponse,
  PackageAnalysisResult,
  PackageUpdateRollbackResponse,
  RiskLevel,
} from './types/analysis';
import { generatePrDescription } from './utils/prDescription';
import {
  computeSummaryForPackages,
  type CveSeverityBucket,
  isQuickWin,
} from './utils/risk';

type ViewState = 'upload' | 'progress' | 'dashboard';

interface UpdateFeedback {
  kind: 'success' | 'warning' | 'error';
  title: string;
  details: string[];
  rollbackId?: string | null;
}

function createInitialProgress(accepted: AnalysisJobAccepted): AnalysisProgressEvent {
  return {
    analysisId: accepted.analysisId,
    stage: accepted.status,
    percent: 0,
    completedItems: 0,
    totalItems: 0,
    message: 'Analysis job queued. Waiting to start...',
    timestampUtc: new Date().toISOString(),
  };
}

export function App() {
  const [view, setView] = useState<ViewState>('upload');
  const [analysisId, setAnalysisId] = useState<string | null>(null);
  const [progress, setProgress] = useState<AnalysisProgressEvent | null>(null);
  const [lastActiveStage, setLastActiveStage] =
    useState<Exclude<AnalysisStage, 'failed'>>('queued');
  const [analysis, setAnalysis] = useState<AnalysisResponse | null>(null);
  const [searchQuery, setSearchQuery] = useState('');
  const [riskTierFilter, setRiskTierFilter] = useState<RiskLevel | null>(null);
  const [cveSeverityFilter, setCveSeverityFilter] = useState<CveSeverityBucket | null>(null);
  const [projectFilter, setProjectFilter] = useState<string | null>(null);
  const [quickWinsOnly, setQuickWinsOnly] = useState(false);
  const [upgradeableOnly, setUpgradeableOnly] = useState(false);
  const [directOnly, setDirectOnly] = useState(false);
  const [hasCvesOnly, setHasCvesOnly] = useState(false);
  const [kevOnly, setKevOnly] = useState(false);
  const [usedInCodeOnly, setUsedInCodeOnly] = useState(false);
  const [deprecatedOnly, setDeprecatedOnly] = useState(false);
  const [staleOnly, setStaleOnly] = useState(false);
  const [archivedOnly, setArchivedOnly] = useState(false);
  const [selectedPackageId, setSelectedPackageId] = useState<string | null>(null);
  const [updatingPackageIds] = useState<Set<string>>(() => new Set());
  const [updateFeedback, setUpdateFeedback] = useState<UpdateFeedback | null>(null);
  const [updateModalPackages, setUpdateModalPackages] = useState<PackageAnalysisResult[] | null>(null);
  const [revertingFeedback, setRevertingFeedback] = useState(false);
  const [branchModalPackages, setBranchModalPackages] = useState<PackageAnalysisResult[] | null>(null);
  const [branchModalIsQuickWins, setBranchModalIsQuickWins] = useState(false);
  const [quickWinsPrCopyStatus, setQuickWinsPrCopyStatus] = useState<'idle' | 'copied' | 'error'>('idle');
  const [tablePrCopyStatus, setTablePrCopyStatus] = useState<'idle' | 'copied' | 'error'>('idle');
  const [showGuide, setShowGuide] = useState(false);
  const cleanupRef = useRef<(() => void) | null>(null);

  const selectedPackage = useMemo(
    () =>
      analysis && selectedPackageId
        ? analysis.packages.find((pkg) => pkg.id === selectedPackageId) ?? null
        : null,
    [analysis, selectedPackageId],
  );

  const projectScopedPackages = useMemo(() => {
    if (!analysis) {
      return [];
    }
    if (!projectFilter) {
      return analysis.packages;
    }
    return analysis.packages.filter((pkg) => pkg.manifestId === projectFilter);
  }, [analysis, projectFilter]);

  const activeSummary = useMemo(() => {
    if (!analysis) {
      return null;
    }
    if (!projectFilter) {
      return analysis.summary;
    }
    const matchingProject = analysis.projects?.find((p) => p.manifestId === projectFilter);
    return matchingProject ? matchingProject.summary : computeSummaryForPackages(projectScopedPackages);
  }, [analysis, projectFilter, projectScopedPackages]);

  const headerEcosystems = useMemo(() => {
    if (!analysis) {
      return [];
    }
    if (analysis.projects && analysis.projects.length > 1) {
      return Array.from(new Set(analysis.projects.map((p) => p.ecosystem)));
    }
    return [analysis.ecosystem];
  }, [analysis]);

  const usageScanAvailable = useMemo(
    () =>
      Boolean(analysis?.repoPath) &&
      !analysis?.warnings.some((w) => w.code === 'USAGE_SCAN_SKIPPED'),
    [analysis],
  );

  const resetFilters = () => {
    setSearchQuery('');
    setRiskTierFilter(null);
    setCveSeverityFilter(null);
    setProjectFilter(null);
    setQuickWinsOnly(false);
    setUpgradeableOnly(false);
    setDirectOnly(false);
    setHasCvesOnly(false);
    setKevOnly(false);
    setUsedInCodeOnly(false);
    setDeprecatedOnly(false);
    setStaleOnly(false);
    setArchivedOnly(false);
    setSelectedPackageId(null);
    setUpdateFeedback(null);
    setUpdateModalPackages(null);
    setRevertingFeedback(false);
    setBranchModalPackages(null);
    setQuickWinsPrCopyStatus('idle');
    setTablePrCopyStatus('idle');
  };

  useEffect(() => {
    return () => {
      cleanupRef.current?.();
      cleanupRef.current = null;
    };
  }, []);

  const handleReset = () => {
    cleanupRef.current?.();
    cleanupRef.current = null;
    setView('upload');
    setShowGuide(false);
    setAnalysisId(null);
    setProgress(null);
    setLastActiveStage('queued');
    setAnalysis(null);
    resetFilters();
  };

  const handleAnalysisStarted = (accepted: AnalysisJobAccepted) => {
    cleanupRef.current?.();
    resetFilters();
    setAnalysis(null);
    setAnalysisId(accepted.analysisId);
    setLastActiveStage('queued');
    setProgress(createInitialProgress(accepted));
    setView('progress');

    cleanupRef.current = subscribeAnalysisEvents(accepted.analysisId, {
      onProgress: (event) => {
        setProgress(event);

        if (event.stage !== 'failed') {
          setLastActiveStage(event.stage);
        }

        if (event.stage === 'completed') {
          void getAnalysis(accepted.analysisId)
            .then((result) => {
              setAnalysis(result);
              setView('dashboard');
            })
            .catch((error) => {
              setProgress((prev) => ({
                ...(prev ?? event),
                stage: 'failed',
                message: 'Analysis completed, but loading the results failed.',
                errorMessage:
                  error instanceof Error ? error.message : 'Unable to fetch analysis results.',
              }));
            });
        }
      },
      onError: () => {
        setProgress((prev) => {
          if (!prev || prev.stage === 'completed' || prev.stage === 'failed') {
            return prev;
          }
          return {
            ...prev,
            stage: 'failed',
            message: 'Lost connection to the analysis progress stream.',
            errorMessage:
              'The server event stream disconnected before analysis finished. Please retry the scan.',
          };
        });
      },
    });
  };

  const handleToggleRiskTier = (level: RiskLevel) => {
    setRiskTierFilter((prev) => (prev === level ? null : level));
  };

  const handleSelectMatrixCell = (riskLevel: RiskLevel, cveSeverity: CveSeverityBucket) => {
    if (riskTierFilter === riskLevel && cveSeverityFilter === cveSeverity) {
      setRiskTierFilter(null);
      setCveSeverityFilter(null);
      return;
    }
    setRiskTierFilter(riskLevel);
    setCveSeverityFilter(cveSeverity);
  };

  const handleClearMatrixFilter = () => {
    setRiskTierFilter(null);
    setCveSeverityFilter(null);
  };

  const handleClearAllFilters = () => {
    setSearchQuery('');
    setRiskTierFilter(null);
    setCveSeverityFilter(null);
    setProjectFilter(null);
    setQuickWinsOnly(false);
    setUpgradeableOnly(false);
    setDirectOnly(false);
    setHasCvesOnly(false);
    setKevOnly(false);
    setUsedInCodeOnly(false);
    setDeprecatedOnly(false);
    setStaleOnly(false);
    setArchivedOnly(false);
  };

  const handleSelectPackage = (pkg: PackageAnalysisResult) => {
    setSelectedPackageId((prev) => (prev === pkg.id ? null : pkg.id));
  };

  const handleCopyPrMarkdown = async (
    targetPackages: PackageAnalysisResult[],
    isQuickWinsFlag: boolean,
    setStatus: (status: 'idle' | 'copied' | 'error') => void,
  ) => {
    if (!analysis || targetPackages.length === 0) {
      return;
    }

    try {
      const pr = generatePrDescription(analysis, targetPackages, { isQuickWins: isQuickWinsFlag });
      await navigator.clipboard.writeText(`# ${pr.title}\n\n${pr.body}`);
      setStatus('copied');
      window.setTimeout(() => setStatus('idle'), 2000);
    } catch {
      setStatus('error');
      window.setTimeout(() => setStatus('idle'), 2000);
    }
  };

  const handleOpenQuickWinsBranch = () => {
    if (!analysis) {
      return;
    }
    const quickWins = projectScopedPackages.filter(isQuickWin);
    if (quickWins.length === 0) {
      return;
    }
    setBranchModalIsQuickWins(true);
    setBranchModalPackages(quickWins);
  };

  const handleBranchCreated = (response: CreateQuickWinsBranchResponse) => {
    setAnalysis(response.analysis);
    setUpdateFeedback({
      kind: 'success',
      title: `Created branch ${response.branchName}${response.commitSha ? ` (${response.commitSha})` : ''}.`,
      details: response.modifiedFiles.map((file) => `Modified: ${file}`),
    });
  };

  const handleUpdatePackages = (targets: PackageAnalysisResult[]) => {
    if (!analysisId || targets.length === 0) {
      return;
    }
    setUpdateModalPackages(targets);
  };

  const handleUpdateModalAnalysisUpdated = (
    updatedAnalysis: AnalysisResponse,
    summary: UpdateFeedback,
  ) => {
    setAnalysis(updatedAnalysis);
    setUpdateFeedback(summary);
  };

  const handleRollbackComplete = (response: PackageUpdateRollbackResponse) => {
    setAnalysis(response.analysis);
    const details = [
      ...response.restoredFiles.map((file) => `Restored: ${file}`),
      ...response.removedFiles.map((file) => `Removed: ${file}`),
    ];
    setUpdateFeedback({
      kind: 'success',
      title: response.message,
      details,
      rollbackId: null,
    });
  };

  const handleBannerRollback = async () => {
    if (!analysisId || !updateFeedback?.rollbackId || revertingFeedback) {
      return;
    }
    setRevertingFeedback(true);
    try {
      const response = await rollbackPackageUpdates(analysisId, {
        rollbackId: updateFeedback.rollbackId,
      });
      handleRollbackComplete(response);
    } catch (error) {
      setUpdateFeedback({
        kind: 'error',
        title: 'Rollback failed.',
        details: [
          error instanceof Error ? error.message : 'Unable to revert manifest changes.',
        ],
      });
    } finally {
      setRevertingFeedback(false);
    }
  };

  return (
    <div className="min-h-screen bg-slate-50 text-slate-900">
      <header className="sticky top-0 z-10 border-b border-slate-200 bg-white/95 backdrop-blur">
        <div
          className={`mx-auto flex h-16 items-center justify-between px-4 sm:px-6 lg:px-8 ${
            view === 'dashboard' ? 'max-w-7xl' : 'max-w-6xl'
          }`}
        >
          <div className="flex items-center gap-3">
            <div className="flex h-9 w-9 items-center justify-center rounded-lg bg-blue-600 text-white shadow-sm">
              <ShieldCheck className="h-5 w-5" aria-hidden="true" />
            </div>
            <div className="flex items-center gap-2.5">
              <h1 className="text-base font-semibold tracking-tight text-slate-900 sm:text-lg">
                DepCheck
              </h1>
              {analysis &&
                headerEcosystems.map((eco) => (
                  <span
                    key={eco}
                    className={`inline-flex items-center rounded-md px-2 py-0.5 text-xs font-medium ring-1 ring-inset ${
                      eco === 'npm'
                        ? 'bg-amber-50 text-amber-800 ring-amber-600/20'
                        : eco === 'nuget'
                          ? 'bg-indigo-50 text-indigo-700 ring-indigo-600/20'
                          : 'bg-sky-50 text-sky-700 ring-sky-600/20'
                    }`}
                  >
                    {eco === 'npm' ? 'npm' : eco === 'nuget' ? 'NuGet' : 'Docker'}
                  </span>
                ))}
            </div>
          </div>

          <div className="flex items-center gap-2">
            <button
              type="button"
              onClick={() => setShowGuide((prev) => !prev)}
              aria-pressed={showGuide}
              className={`inline-flex items-center gap-1.5 rounded-lg border px-3 py-1.5 text-sm font-medium shadow-sm transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2 ${
                showGuide
                  ? 'border-blue-600 bg-blue-50 text-blue-700 hover:bg-blue-100'
                  : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
              }`}
            >
              <BookOpen className="h-4 w-4" aria-hidden="true" />
              <span className="hidden sm:inline">How it works</span>
            </button>
            {view !== 'upload' && !showGuide && (
              <>
                {analysis && analysisId && (
                  <ExportMenu
                    analysisId={analysisId}
                    projects={analysis.projects}
                    activeProjectFilter={projectFilter}
                  />
                )}
                <button
                  type="button"
                  onClick={handleReset}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm font-medium text-slate-700 shadow-sm transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2"
                >
                  <RotateCcw className="h-4 w-4" aria-hidden="true" />
                  New Scan
                </button>
              </>
            )}
          </div>
        </div>
      </header>

      <main
        className={`mx-auto px-4 py-8 sm:px-6 lg:px-8 ${
          !showGuide && view === 'dashboard' ? 'max-w-7xl' : 'max-w-6xl'
        }`}
      >
        {showGuide ? (
          <HowItWorksPage
            onBack={() => setShowGuide(false)}
            backLabel={view === 'dashboard' ? 'Back to Results' : 'Back to Scanner'}
          />
        ) : (
          <>
        {view === 'upload' && (
          <div className="mx-auto max-w-3xl">
            <UploadPanel onAnalysisStarted={handleAnalysisStarted} />
          </div>
        )}

        {view === 'progress' && progress && (
          <div className="mx-auto max-w-4xl">
            <ProgressStepper
              progress={progress}
              lastActiveStage={lastActiveStage}
              onRetry={handleReset}
            />
          </div>
        )}

        {view === 'dashboard' && analysis && (
          <div className="space-y-6">
            <div className="flex flex-wrap items-center justify-between gap-4">
              <div>
                <div className="flex items-center gap-2 text-emerald-700">
                  <CheckCircle2 className="h-4 w-4" aria-hidden="true" />
                  <span className="text-xs font-semibold uppercase tracking-wide">
                    Analysis complete
                  </span>
                </div>
                <h2 className="mt-0.5 text-2xl font-bold tracking-tight text-slate-900">
                  {analysis.projectName}
                </h2>
                <p className="mt-0.5 text-xs text-slate-500">
                  Scan ID: <span className="font-mono">{analysisId}</span>
                  {analysis.projects && analysis.projects.length > 1 ? (
                    <>
                      {' · '}
                      <span className="font-medium text-slate-700">
                        {analysis.projects.length}
                      </span>{' '}
                      projects
                    </>
                  ) : null}
                  {' · '}
                  <span className="font-medium text-slate-700">
                    {analysis.summary.totalPackages}
                  </span>{' '}
                  total {analysis.summary.totalPackages === 1 ? 'package' : 'packages'}
                  {analysis.targetRuntime ? ` · Target runtime: ${analysis.targetRuntime}` : ''}
                </p>
              </div>
            </div>

            <WarningsBanner warnings={analysis.warnings} />

            {updateFeedback && (
              <div
                role={updateFeedback.kind === 'error' ? 'alert' : 'status'}
                className={`flex items-start justify-between gap-3 rounded-xl border px-4 py-3 text-sm ${
                  updateFeedback.kind === 'success'
                    ? 'border-emerald-200 bg-emerald-50 text-emerald-900'
                    : updateFeedback.kind === 'warning'
                      ? 'border-amber-200 bg-amber-50 text-amber-900'
                      : 'border-rose-200 bg-rose-50 text-rose-900'
                }`}
              >
                <div className="flex items-start gap-2.5">
                  {updateFeedback.kind === 'success' ? (
                    <CheckCircle2 className="mt-0.5 h-4 w-4 shrink-0 text-emerald-600" aria-hidden="true" />
                  ) : (
                    <AlertCircle className="mt-0.5 h-4 w-4 shrink-0" aria-hidden="true" />
                  )}
                  <div className="space-y-1">
                    <p className="font-semibold">{updateFeedback.title}</p>
                    {updateFeedback.details.length > 0 && (
                      <ul className="list-disc space-y-0.5 pl-4 text-xs">
                        {updateFeedback.details.map((detail, idx) => (
                          <li key={`${detail}-${idx}`} className="font-mono">
                            {detail}
                          </li>
                        ))}
                      </ul>
                    )}
                  </div>
                </div>
                <div className="flex shrink-0 items-center gap-2">
                  {updateFeedback.rollbackId && (
                    <button
                      type="button"
                      disabled={revertingFeedback}
                      onClick={() => void handleBannerRollback()}
                      className="inline-flex items-center gap-1 rounded-md border border-current/25 bg-white/80 px-2.5 py-1 text-xs font-semibold transition-colors hover:bg-white focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 disabled:opacity-50"
                    >
                      <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                      {revertingFeedback ? 'Reverting...' : 'Revert'}
                    </button>
                  )}
                  <button
                    type="button"
                    onClick={() => setUpdateFeedback(null)}
                    aria-label="Dismiss update status"
                    className="rounded p-1 opacity-70 transition-opacity hover:opacity-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                  >
                    <X className="h-4 w-4" aria-hidden="true" />
                  </button>
                </div>
              </div>
            )}

            <SummaryCards
              summary={activeSummary ?? analysis.summary}
              packages={projectScopedPackages}
              projects={analysis.projects}
              projectFilter={projectFilter}
              onSelectProject={setProjectFilter}
              riskTierFilter={riskTierFilter}
              quickWinsOnly={quickWinsOnly}
              kevOnly={kevOnly}
              onToggleRiskTier={handleToggleRiskTier}
              onToggleQuickWins={() => setQuickWinsOnly((prev) => !prev)}
              onToggleKev={() => setKevOnly((prev) => !prev)}
              canCreateGitBranch={Boolean(analysis.repoPath)}
              quickWinsPrCopyStatus={quickWinsPrCopyStatus}
              onCopyQuickWinsPr={() =>
                void handleCopyPrMarkdown(
                  projectScopedPackages.filter(isQuickWin),
                  true,
                  setQuickWinsPrCopyStatus,
                )
              }
              onOpenQuickWinsBranch={handleOpenQuickWinsBranch}
            />

            <RiskMatrix
              packages={projectScopedPackages}
              riskTierFilter={riskTierFilter}
              cveSeverityFilter={cveSeverityFilter}
              onSelectCell={handleSelectMatrixCell}
              onClearMatrixFilter={handleClearMatrixFilter}
            />

            <DependencyTable
              packages={analysis.packages}
              projects={analysis.projects}
              projectFilter={projectFilter}
              onProjectFilterChange={setProjectFilter}
              searchQuery={searchQuery}
              riskTierFilter={riskTierFilter}
              cveSeverityFilter={cveSeverityFilter}
              quickWinsOnly={quickWinsOnly}
              upgradeableOnly={upgradeableOnly}
              directOnly={directOnly}
              hasCvesOnly={hasCvesOnly}
              kevOnly={kevOnly}
              usedInCodeOnly={usedInCodeOnly}
              deprecatedOnly={deprecatedOnly}
              staleOnly={staleOnly}
              archivedOnly={archivedOnly}
              usageScanAvailable={usageScanAvailable}
              selectedPackageId={selectedPackageId}
              onSearchChange={setSearchQuery}
              onToggleUpgradeable={() => setUpgradeableOnly((prev) => !prev)}
              onToggleDirect={() => setDirectOnly((prev) => !prev)}
              onToggleHasCves={() => setHasCvesOnly((prev) => !prev)}
              onToggleKev={() => setKevOnly((prev) => !prev)}
              onToggleUsedInCode={() => setUsedInCodeOnly((prev) => !prev)}
              onToggleDeprecated={() => setDeprecatedOnly((prev) => !prev)}
              onToggleStale={() => setStaleOnly((prev) => !prev)}
              onToggleArchived={() => setArchivedOnly((prev) => !prev)}
              onSelectAllChip={handleClearAllFilters}
              onClearRiskFilter={() => setRiskTierFilter(null)}
              onClearCveFilter={() => setCveSeverityFilter(null)}
              onClearQuickWins={() => setQuickWinsOnly(false)}
              onClearKev={() => setKevOnly(false)}
              onClearUsedInCode={() => setUsedInCodeOnly(false)}
              onClearAllFilters={handleClearAllFilters}
              onSelectPackage={handleSelectPackage}
              canUpdatePackages={Boolean(analysis.repoPath)}
              updatingPackageIds={updatingPackageIds}
              onUpdatePackages={handleUpdatePackages}
              onCopyPrDescription={(pkgs) =>
                void handleCopyPrMarkdown(pkgs, false, setTablePrCopyStatus)
              }
              prCopyStatus={tablePrCopyStatus}
              onCreateBranchForSelection={(pkgs) => {
                setBranchModalIsQuickWins(false);
                setBranchModalPackages(pkgs);
              }}
            />

            {analysisId && (
              <PackageUpdateModal
                isOpen={updateModalPackages !== null}
                analysisId={analysisId}
                packages={updateModalPackages ?? []}
                onClose={() => setUpdateModalPackages(null)}
                onAnalysisUpdated={handleUpdateModalAnalysisUpdated}
                onRollbackComplete={handleRollbackComplete}
              />
            )}

            {analysisId && (
              <QuickWinsBranchModal
                isOpen={branchModalPackages !== null}
                analysisId={analysisId}
                analysis={analysis}
                packages={branchModalPackages ?? []}
                isQuickWins={branchModalIsQuickWins}
                onClose={() => setBranchModalPackages(null)}
                onBranchCreated={handleBranchCreated}
              />
            )}

            <PackageDetailDrawer
              pkg={selectedPackage}
              onClose={() => setSelectedPackageId(null)}
              canUpdate={Boolean(analysis.repoPath)}
              isUpdating={Boolean(selectedPackage && updatingPackageIds.has(selectedPackage.id))}
              onUpdatePackage={(pkg) => handleUpdatePackages([pkg])}
              primaryManifestFile={selectedPackage?.manifestFile ?? analysis.primaryManifestFile}
              usageScanAvailable={usageScanAvailable}
              allPackages={analysis.packages}
              onSelectPackage={(target) => setSelectedPackageId(target.id)}
            />
          </div>
        )}
          </>
        )}
      </main>
    </div>
  );
}

export default App;
