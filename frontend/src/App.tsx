import { useEffect, useMemo, useRef, useState } from 'react';
import { CheckCircle2, RotateCcw, ShieldCheck, X } from 'lucide-react';
import { getAnalysis, subscribeAnalysisEvents } from './api/analyzerClient';
import { DependencyTable } from './components/DependencyTable';
import { ProgressStepper } from './components/ProgressStepper';
import { RiskMatrix } from './components/RiskMatrix';
import { SummaryCards } from './components/SummaryCards';
import { UploadPanel } from './components/UploadPanel';
import { WarningsBanner } from './components/WarningsBanner';
import type {
  AnalysisJobAccepted,
  AnalysisProgressEvent,
  AnalysisResponse,
  AnalysisStage,
  PackageAnalysisResult,
  RiskLevel,
} from './types/analysis';
import { type CveSeverityBucket, RISK_LEVEL_STYLES } from './utils/risk';

type ViewState = 'upload' | 'progress' | 'dashboard';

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
  const [quickWinsOnly, setQuickWinsOnly] = useState(false);
  const [upgradeableOnly, setUpgradeableOnly] = useState(false);
  const [directOnly, setDirectOnly] = useState(false);
  const [hasCvesOnly, setHasCvesOnly] = useState(false);
  const [selectedPackageId, setSelectedPackageId] = useState<string | null>(null);
  const cleanupRef = useRef<(() => void) | null>(null);

  const selectedPackage = useMemo(
    () =>
      analysis && selectedPackageId
        ? analysis.packages.find((pkg) => pkg.id === selectedPackageId) ?? null
        : null,
    [analysis, selectedPackageId],
  );

  const resetFilters = () => {
    setSearchQuery('');
    setRiskTierFilter(null);
    setCveSeverityFilter(null);
    setQuickWinsOnly(false);
    setUpgradeableOnly(false);
    setDirectOnly(false);
    setHasCvesOnly(false);
    setSelectedPackageId(null);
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
    setQuickWinsOnly(false);
    setUpgradeableOnly(false);
    setDirectOnly(false);
    setHasCvesOnly(false);
  };

  const handleSelectPackage = (pkg: PackageAnalysisResult) => {
    setSelectedPackageId((prev) => (prev === pkg.id ? null : pkg.id));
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
                PackageDependencyChecker
              </h1>
              {analysis && (
                <span
                  className={`inline-flex items-center rounded-md px-2 py-0.5 text-xs font-medium ring-1 ring-inset ${
                    analysis.ecosystem === 'npm'
                      ? 'bg-amber-50 text-amber-800 ring-amber-600/20'
                      : 'bg-indigo-50 text-indigo-700 ring-indigo-600/20'
                  }`}
                >
                  {analysis.ecosystem === 'npm' ? 'npm' : 'NuGet'}
                </span>
              )}
            </div>
          </div>

          {view !== 'upload' && (
            <button
              type="button"
              onClick={handleReset}
              className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm font-medium text-slate-700 shadow-sm transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2"
            >
              <RotateCcw className="h-4 w-4" aria-hidden="true" />
              New Scan
            </button>
          )}
        </div>
      </header>

      <main
        className={`mx-auto px-4 py-8 sm:px-6 lg:px-8 ${
          view === 'dashboard' ? 'max-w-7xl' : 'max-w-6xl'
        }`}
      >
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

            <SummaryCards
              summary={analysis.summary}
              packages={analysis.packages}
              riskTierFilter={riskTierFilter}
              quickWinsOnly={quickWinsOnly}
              onToggleRiskTier={handleToggleRiskTier}
              onToggleQuickWins={() => setQuickWinsOnly((prev) => !prev)}
            />

            <RiskMatrix
              packages={analysis.packages}
              riskTierFilter={riskTierFilter}
              cveSeverityFilter={cveSeverityFilter}
              onSelectCell={handleSelectMatrixCell}
              onClearMatrixFilter={handleClearMatrixFilter}
            />

            {/* Issue #13 hook: replace selected-package summary bar with PackageDetailDrawer */}
            {selectedPackage && (
              <div
                role="region"
                aria-label="Selected package summary"
                className="flex flex-wrap items-center justify-between gap-3 rounded-xl border border-blue-200 bg-blue-50/80 px-4 py-3 text-sm shadow-sm"
              >
                <div className="flex flex-wrap items-center gap-2.5">
                  <span className="font-mono font-semibold text-slate-900">
                    {selectedPackage.name}
                  </span>
                  <span className="font-mono text-xs text-slate-600">
                    {selectedPackage.currentVersion} → {selectedPackage.latestVersion}
                  </span>
                  <span
                    className={`inline-flex items-center rounded-full px-2 py-0.5 text-xs font-semibold ring-1 ring-inset ${
                      RISK_LEVEL_STYLES[selectedPackage.riskLevel].badge
                    }`}
                  >
                    {selectedPackage.riskLevel} ({selectedPackage.riskScore})
                  </span>
                  <span className="text-xs text-slate-600">
                    {selectedPackage.securityAdvisories.length}{' '}
                    {selectedPackage.securityAdvisories.length === 1 ? 'CVE' : 'CVEs'}
                    {' · '}
                    {selectedPackage.breakingChanges.length} breaking{' '}
                    {selectedPackage.breakingChanges.length === 1 ? 'change' : 'changes'}
                  </span>
                </div>
                <button
                  type="button"
                  onClick={() => setSelectedPackageId(null)}
                  aria-label="Dismiss selected package"
                  className="inline-flex items-center gap-1 rounded-md border border-blue-200 bg-white px-2.5 py-1 text-xs font-medium text-slate-700 hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                >
                  <X className="h-3.5 w-3.5" aria-hidden="true" />
                  Close
                </button>
              </div>
            )}

            <DependencyTable
              packages={analysis.packages}
              searchQuery={searchQuery}
              riskTierFilter={riskTierFilter}
              cveSeverityFilter={cveSeverityFilter}
              quickWinsOnly={quickWinsOnly}
              upgradeableOnly={upgradeableOnly}
              directOnly={directOnly}
              hasCvesOnly={hasCvesOnly}
              selectedPackageId={selectedPackageId}
              onSearchChange={setSearchQuery}
              onToggleUpgradeable={() => setUpgradeableOnly((prev) => !prev)}
              onToggleDirect={() => setDirectOnly((prev) => !prev)}
              onToggleHasCves={() => setHasCvesOnly((prev) => !prev)}
              onSelectAllChip={handleClearAllFilters}
              onClearRiskFilter={() => setRiskTierFilter(null)}
              onClearCveFilter={() => setCveSeverityFilter(null)}
              onClearQuickWins={() => setQuickWinsOnly(false)}
              onClearAllFilters={handleClearAllFilters}
              onSelectPackage={handleSelectPackage}
            />
          </div>
        )}
      </main>
    </div>
  );
}

export default App;
