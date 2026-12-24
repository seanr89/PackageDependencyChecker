import { useEffect, useRef, useState } from 'react';
import { CheckCircle2, RotateCcw, ShieldCheck } from 'lucide-react';
import { getAnalysis, subscribeAnalysisEvents } from './api/analyzerClient';
import { ProgressStepper } from './components/ProgressStepper';
import { UploadPanel } from './components/UploadPanel';
import type {
  AnalysisJobAccepted,
  AnalysisProgressEvent,
  AnalysisResponse,
  AnalysisStage,
} from './types/analysis';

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
  const cleanupRef = useRef<(() => void) | null>(null);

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
  };

  const handleAnalysisStarted = (accepted: AnalysisJobAccepted) => {
    cleanupRef.current?.();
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

  return (
    <div className="min-h-screen bg-slate-50 text-slate-900">
      <header className="sticky top-0 z-10 border-b border-slate-200 bg-white/95 backdrop-blur">
        <div className="mx-auto flex h-16 max-w-6xl items-center justify-between px-4 sm:px-6 lg:px-8">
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

      <main className="mx-auto max-w-6xl px-4 py-8 sm:px-6 lg:px-8">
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
          <section className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm">
            <div className="flex flex-wrap items-center justify-between gap-4">
              <div>
                <div className="flex items-center gap-2 text-emerald-700">
                  <CheckCircle2 className="h-5 w-5" aria-hidden="true" />
                  <span className="text-sm font-semibold">Analysis ready</span>
                </div>
                <h2 className="mt-1 text-xl font-semibold text-slate-900">
                  {analysis.projectName}
                </h2>
                <p className="mt-0.5 text-xs text-slate-500">
                  Scan ID: <span className="font-mono">{analysisId}</span>
                  {analysis.targetRuntime ? ` · Target runtime: ${analysis.targetRuntime}` : ''}
                </p>
              </div>
              <div className="flex flex-wrap gap-3 text-sm">
                <div className="rounded-lg border border-slate-200 bg-slate-50 px-4 py-2 text-center">
                  <p className="text-xs font-medium text-slate-500">Packages</p>
                  <p className="text-lg font-bold tabular-nums text-slate-900">
                    {analysis.summary.totalPackages}
                  </p>
                </div>
                <div className="rounded-lg border border-slate-200 bg-slate-50 px-4 py-2 text-center">
                  <p className="text-xs font-medium text-slate-500">Upgradeable</p>
                  <p className="text-lg font-bold tabular-nums text-slate-900">
                    {analysis.summary.upgradeablePackages}
                  </p>
                </div>
                <div className="rounded-lg border border-slate-200 bg-slate-50 px-4 py-2 text-center">
                  <p className="text-xs font-medium text-slate-500">CVEs Fixed</p>
                  <p className="text-lg font-bold tabular-nums text-slate-900">
                    {analysis.summary.totalCvesFixedByUpgrades}
                  </p>
                </div>
              </div>
            </div>
            <p className="mt-5 rounded-lg border border-dashed border-slate-300 bg-slate-50 px-4 py-3 text-sm text-slate-600">
              Interactive dashboard cards, risk matrix, dependency table, detail drawer, and report export will render here.
            </p>
          </section>
        )}
      </main>
    </div>
  );
}

export default App;
