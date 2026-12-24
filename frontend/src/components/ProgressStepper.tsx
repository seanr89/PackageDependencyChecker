import { AlertCircle, CheckCircle2, Circle, Loader2, RotateCcw } from 'lucide-react';
import type { AnalysisProgressEvent, AnalysisStage } from '../types/analysis';

const PIPELINE_STAGES: { id: Exclude<AnalysisStage, 'failed'>; label: string }[] = [
  { id: 'queued', label: 'Queued' },
  { id: 'parsing', label: 'Parsing' },
  { id: 'registries', label: 'Registries' },
  { id: 'advisories', label: 'Advisories' },
  { id: 'changelogs', label: 'Changelogs' },
  { id: 'usage', label: 'Usage Scan' },
  { id: 'scoring', label: 'Risk Scoring' },
  { id: 'completed', label: 'Completed' },
];

interface ProgressStepperProps {
  progress: AnalysisProgressEvent;
  lastActiveStage?: Exclude<AnalysisStage, 'failed'>;
  onRetry?: () => void;
}

export function ProgressStepper({
  progress,
  lastActiveStage,
  onRetry,
}: ProgressStepperProps) {
  const isFailed = progress.stage === 'failed';
  const isCompleted = progress.stage === 'completed';
  const clampedPercent = Math.max(0, Math.min(100, Math.round(progress.percent)));

  const currentStageIndex = isFailed
    ? PIPELINE_STAGES.findIndex((s) => s.id === (lastActiveStage ?? 'queued'))
    : PIPELINE_STAGES.findIndex((s) => s.id === progress.stage);

  return (
    <section
      aria-label="Analysis progress"
      className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm"
    >
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div>
          <h2 className="text-lg font-semibold text-slate-900">
            {isFailed
              ? 'Analysis Failed'
              : isCompleted
                ? 'Analysis Complete'
                : 'Analyzing Dependencies...'}
          </h2>
          <p className="mt-1 text-sm text-slate-600">{progress.message}</p>
        </div>
        <div className="text-right">
          <span className="text-2xl font-bold tabular-nums text-slate-900">
            {clampedPercent}%
          </span>
          {progress.totalItems > 0 && (
            <p className="text-xs font-medium tabular-nums text-slate-500">
              {progress.completedItems} / {progress.totalItems} items
            </p>
          )}
        </div>
      </div>

      {/* Progress Bar */}
      <div
        role="progressbar"
        aria-label="Analysis completion"
        aria-valuenow={clampedPercent}
        aria-valuemin={0}
        aria-valuemax={100}
        className="mt-4 h-2.5 w-full overflow-hidden rounded-full bg-slate-100"
      >
        <div
          className={`h-full rounded-full transition-all duration-300 ${
            isFailed
              ? 'bg-rose-500'
              : isCompleted
                ? 'bg-emerald-500'
                : 'bg-blue-600'
          }`}
          style={{ width: `${clampedPercent}%` }}
        />
      </div>

      {/* Stage Stepper */}
      <ol className="mt-6 grid grid-cols-2 gap-2.5 sm:grid-cols-4 lg:grid-cols-8">
        {PIPELINE_STAGES.map((stage, index) => {
          const stageStatus: 'completed' | 'active' | 'failed' | 'pending' = isCompleted
            ? 'completed'
            : isFailed
              ? index < currentStageIndex
                ? 'completed'
                : index === currentStageIndex
                  ? 'failed'
                  : 'pending'
              : index < currentStageIndex
                ? 'completed'
                : index === currentStageIndex
                  ? 'active'
                  : 'pending';

          return (
            <li
              key={stage.id}
              data-stage={stage.id}
              data-status={stageStatus}
              aria-current={stageStatus === 'active' ? 'step' : undefined}
              className={`flex flex-col items-center gap-1.5 rounded-lg border px-2 py-3 text-center transition-colors ${
                stageStatus === 'completed'
                  ? 'border-emerald-200 bg-emerald-50/60 text-emerald-800'
                  : stageStatus === 'active'
                    ? 'border-blue-300 bg-blue-50 text-blue-800'
                    : stageStatus === 'failed'
                      ? 'border-rose-300 bg-rose-50 text-rose-800'
                      : 'border-slate-200 bg-slate-50/60 text-slate-400'
              }`}
            >
              {stageStatus === 'completed' && (
                <CheckCircle2 className="h-5 w-5 text-emerald-600" aria-hidden="true" />
              )}
              {stageStatus === 'active' && (
                <Loader2 className="h-5 w-5 animate-spin text-blue-600" aria-hidden="true" />
              )}
              {stageStatus === 'failed' && (
                <AlertCircle className="h-5 w-5 text-rose-600" aria-hidden="true" />
              )}
              {stageStatus === 'pending' && (
                <Circle className="h-5 w-5 text-slate-300" aria-hidden="true" />
              )}
              <span className="text-xs font-medium leading-tight">{stage.label}</span>
            </li>
          );
        })}
      </ol>

      {/* Error State */}
      {isFailed && (
        <div
          role="alert"
          className="mt-6 flex flex-col gap-3 rounded-lg border border-rose-200 bg-rose-50 p-4 sm:flex-row sm:items-center sm:justify-between"
        >
          <div className="flex items-start gap-2.5">
            <AlertCircle className="mt-0.5 h-5 w-5 shrink-0 text-rose-600" aria-hidden="true" />
            <div>
              <p className="text-sm font-semibold text-rose-900">Unable to complete analysis</p>
              <p className="mt-0.5 text-sm text-rose-800">
                {progress.errorMessage || progress.message}
              </p>
            </div>
          </div>
          {onRetry && (
            <button
              type="button"
              onClick={onRetry}
              className="inline-flex shrink-0 items-center justify-center gap-1.5 rounded-lg border border-rose-300 bg-white px-3.5 py-2 text-sm font-medium text-rose-700 shadow-sm transition-colors hover:bg-rose-100 focus:outline-none focus-visible:ring-2 focus-visible:ring-rose-500 focus-visible:ring-offset-2"
            >
              <RotateCcw className="h-4 w-4" aria-hidden="true" />
              Try Again
            </button>
          )}
        </div>
      )}
    </section>
  );
}
