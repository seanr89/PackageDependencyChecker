import { useEffect, useId, useMemo, useRef, useState } from 'react';
import {
  AlertCircle,
  AlertTriangle,
  ArrowUpCircle,
  CheckCircle2,
  ChevronRight,
  Clock,
  FileDiff,
  Loader2,
  RotateCcw,
  ShieldCheck,
  Terminal,
  X,
} from 'lucide-react';
import {
  previewPackageUpdates,
  rollbackPackageUpdates,
  updateAnalysisPackages,
  verifyPackageUpdates,
} from '../api/analyzerClient';
import type {
  AnalysisResponse,
  NpmSyncMode,
  PackageAnalysisResult,
  PackageUpdateItemResult,
  PackageUpdatePreviewResponse,
  PackageUpdateRollbackResponse,
  PostUpdateVerificationResult,
  VerificationCommandResult,
} from '../types/analysis';

export interface PackageUpdateModalProps {
  isOpen: boolean;
  analysisId: string;
  packages: PackageAnalysisResult[];
  onClose: () => void;
  onAnalysisUpdated: (
    analysis: AnalysisResponse,
    summary: {
      kind: 'success' | 'warning' | 'error';
      title: string;
      details: string[];
      rollbackId?: string | null;
    },
  ) => void;
  onRollbackComplete: (response: PackageUpdateRollbackResponse) => void;
}

type ModalPhase = 'preview' | 'applying' | 'verifying' | 'result';

function formatDuration(ms: number): string {
  if (ms < 1000) {
    return `${ms}ms`;
  }
  return `${(ms / 1000).toFixed(1)}s`;
}

function getStepStatusLabel(status: VerificationCommandResult['status']): string {
  switch (status) {
    case 'succeeded':
      return 'Succeeded';
    case 'failed':
      return 'Failed';
    case 'timed-out':
      return 'Timed out';
    case 'skipped':
      return 'Skipped';
  }
}

function getStepStatusStyle(status: VerificationCommandResult['status']): string {
  switch (status) {
    case 'succeeded':
      return 'bg-emerald-50 text-emerald-700 ring-emerald-600/20';
    case 'failed':
      return 'bg-rose-50 text-rose-700 ring-rose-600/20';
    case 'timed-out':
      return 'bg-amber-50 text-amber-800 ring-amber-600/20';
    case 'skipped':
      return 'bg-slate-100 text-slate-600 ring-slate-500/20';
  }
}

function getStepKindLabel(kind: VerificationCommandResult['kind']): string {
  switch (kind) {
    case 'lockfile-sync':
      return 'Lockfile sync';
    case 'build':
      return 'Build';
    case 'test':
      return 'Tests';
  }
}

export function PackageUpdateModal({
  isOpen,
  analysisId,
  packages,
  onClose,
  onAnalysisUpdated,
  onRollbackComplete,
}: PackageUpdateModalProps) {
  const titleId = useId();
  const dialogRef = useRef<HTMLDialogElement>(null);
  const onCloseRef = useRef(onClose);
  const isBusyRef = useRef(false);

  const [phase, setPhase] = useState<ModalPhase>('preview');
  const [previewLoading, setPreviewLoading] = useState(false);
  const [previewError, setPreviewError] = useState<string | null>(null);
  const [preview, setPreview] = useState<PackageUpdatePreviewResponse | null>(null);

  const [syncLockfile, setSyncLockfile] = useState(false);
  const [npmSyncMode, setNpmSyncMode] = useState<NpmSyncMode>('package-lock-only');
  const [runBuild, setRunBuild] = useState(false);
  const [runTests, setRunTests] = useState(false);

  const [applyResults, setApplyResults] = useState<PackageUpdateItemResult[]>([]);
  const [rollbackId, setRollbackId] = useState<string | null>(null);
  const [verification, setVerification] = useState<PostUpdateVerificationResult | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [rollingBack, setRollingBack] = useState(false);
  const [rollbackDone, setRollbackDone] = useState<PackageUpdateRollbackResponse | null>(null);

  const isBusy = phase === 'applying' || phase === 'verifying' || rollingBack;

  useEffect(() => {
    onCloseRef.current = onClose;
  }, [onClose]);

  useEffect(() => {
    isBusyRef.current = isBusy;
  }, [isBusy]);

  const targetPayload = useMemo(
    () =>
      packages.map((pkg) => ({
        packageId: pkg.id,
        targetVersion: pkg.latestCompatibleVersion ?? pkg.latestVersion,
      })),
    [packages],
  );

  const hasNpmDiff = useMemo(
    () => Boolean(preview?.fileDiffs.some((diff) => diff.ecosystem === 'npm')),
    [preview],
  );

  const hasNuGetDiff = useMemo(
    () => Boolean(preview?.fileDiffs.some((diff) => diff.ecosystem === 'nuget')),
    [preview],
  );

  const supportsVerification = hasNpmDiff || hasNuGetDiff;
  const anyVerificationEnabled = syncLockfile || runBuild || runTests;

  useEffect(() => {
    const dialog = dialogRef.current;
    if (!dialog) {
      return;
    }

    if (isOpen) {
      if (!dialog.open) {
        dialog.showModal();
      }
    } else if (dialog.open) {
      dialog.returnValue = '';
      dialog.close();
    }
  }, [isOpen]);

  useEffect(() => {
    const dialog = dialogRef.current;
    if (!dialog) {
      return;
    }

    const handleCancel = (event: Event) => {
      if (isBusyRef.current) {
        event.preventDefault();
      }
    };

    const handleClose = () => {
      dialog.returnValue = '';
      if (!isBusyRef.current) {
        onCloseRef.current();
      }
    };

    dialog.addEventListener('cancel', handleCancel);
    dialog.addEventListener('close', handleClose);

    let cleanupBackdrop: (() => void) | undefined;
    if (!('closedBy' in HTMLDialogElement.prototype)) {
      const outside = (e: PointerEvent) => {
        const rect = dialog.getBoundingClientRect();
        return (
          e.clientX < rect.left ||
          e.clientX > rect.right ||
          e.clientY < rect.top ||
          e.clientY > rect.bottom
        );
      };

      let pressedOutside = false;
      const onPointerDown = (e: PointerEvent) => {
        pressedOutside = outside(e);
      };
      const onPointerUp = (e: PointerEvent) => {
        if (pressedOutside && outside(e) && !isBusyRef.current) {
          dialog.close();
        }
        pressedOutside = false;
      };

      dialog.addEventListener('pointerdown', onPointerDown);
      dialog.addEventListener('pointerup', onPointerUp);
      cleanupBackdrop = () => {
        dialog.removeEventListener('pointerdown', onPointerDown);
        dialog.removeEventListener('pointerup', onPointerUp);
      };
    }

    return () => {
      dialog.removeEventListener('cancel', handleCancel);
      dialog.removeEventListener('close', handleClose);
      cleanupBackdrop?.();
    };
  }, []);

  useEffect(() => {
    if (!isOpen || targetPayload.length === 0) {
      return;
    }

    let cancelled = false;
    setPhase('preview');
    setPreviewLoading(true);
    setPreviewError(null);
    setPreview(null);
    setSyncLockfile(false);
    setNpmSyncMode('package-lock-only');
    setRunBuild(false);
    setRunTests(false);
    setApplyResults([]);
    setRollbackId(null);
    setVerification(null);
    setActionError(null);
    setRollingBack(false);
    setRollbackDone(null);

    previewPackageUpdates(analysisId, { packages: targetPayload })
      .then((resp) => {
        if (!cancelled) {
          setPreview(resp);
        }
      })
      .catch((error) => {
        if (!cancelled) {
          setPreviewError(
            error instanceof Error ? error.message : 'Unable to generate manifest diff preview.',
          );
        }
      })
      .finally(() => {
        if (!cancelled) {
          setPreviewLoading(false);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [isOpen, analysisId, targetPayload]);

  const handleClose = () => {
    if (isBusy) {
      return;
    }
    const dialog = dialogRef.current;
    if (dialog?.open) {
      dialog.returnValue = '';
      dialog.close();
    } else {
      onClose();
    }
  };

  const handleApply = async () => {
    if (!preview?.hasChanges || isBusy) {
      return;
    }

    setActionError(null);
    setPhase('applying');

    try {
      const updateResponse = await updateAnalysisPackages(analysisId, {
        packages: targetPayload,
      });

      setApplyResults(updateResponse.results);
      const nextRollbackId = updateResponse.rollbackId ?? null;
      setRollbackId(nextRollbackId);

      const updated = updateResponse.results.filter((r) => r.status === 'updated');
      const failed = updateResponse.results.filter((r) => r.status === 'failed');
      const modifiedFiles = Array.from(new Set(updated.flatMap((r) => r.modifiedFiles)));

      const shouldVerify =
        supportsVerification && anyVerificationEnabled && updated.length > 0 && modifiedFiles.length > 0;

      if (!shouldVerify) {
        const kind: 'success' | 'warning' | 'error' =
          failed.length === 0 && updated.length > 0
            ? 'success'
            : updated.length > 0
              ? 'warning'
              : 'error';
        const title =
          failed.length === 0 && updated.length > 0
            ? `Updated ${updated.length} ${updated.length === 1 ? 'package' : 'packages'}${modifiedFiles.length > 0 ? ` in ${modifiedFiles.join(', ')}` : ''}.`
            : updated.length > 0
              ? `Updated ${updated.length} ${updated.length === 1 ? 'package' : 'packages'}, ${failed.length} failed.`
              : `Could not update ${failed.length} ${failed.length === 1 ? 'package' : 'packages'}.`;

        onAnalysisUpdated(updateResponse.analysis, {
          kind,
          title,
          details: [
            ...updated.map((r) => `${r.packageName}: ${r.previousVersion} → ${r.updatedVersion ?? ''}`),
            ...failed.map((r) => `Failed ${r.packageName}: ${r.message}`),
          ],
          rollbackId: nextRollbackId,
        });
        setPhase('result');
        return;
      }

      setPhase('verifying');

      const verifyResponse = await verifyPackageUpdates(analysisId, {
        rollbackId: nextRollbackId,
        modifiedFiles,
        verification: {
          syncLockfile,
          npmSyncMode,
          runBuild,
          runTests,
        },
      });

      setVerification(verifyResponse.verification);

      const verifyPassed = verifyResponse.verification.succeeded;
      const refreshedSuffix = verifyResponse.verification.lockfileRefreshed
        ? ` Lockfile refreshed (${verifyResponse.verification.refreshedLockfiles.join(', ')}).`
        : '';

      onAnalysisUpdated(verifyResponse.analysis, {
        kind: verifyPassed ? (failed.length > 0 ? 'warning' : 'success') : 'error',
        title: verifyPassed
          ? `Updated ${updated.length} ${updated.length === 1 ? 'package' : 'packages'} and verified.${refreshedSuffix}`
          : `Updated ${updated.length} ${updated.length === 1 ? 'package' : 'packages'}, but verification failed.`,
        details: [
          ...updated.map((r) => `${r.packageName}: ${r.previousVersion} → ${r.updatedVersion ?? ''}`),
          ...verifyResponse.verification.steps
            .filter((step) => step.status === 'failed' || step.status === 'timed-out')
            .map((step) => `${step.command}: ${step.message ?? getStepStatusLabel(step.status)}`),
        ],
        rollbackId: nextRollbackId,
      });

      setPhase('result');
    } catch (error) {
      setActionError(
        error instanceof Error ? error.message : 'Unable to apply or verify package updates.',
      );
      setPhase('result');
    }
  };

  const handleRollback = async () => {
    if (!rollbackId || rollingBack) {
      return;
    }

    setRollingBack(true);
    setActionError(null);

    try {
      const response = await rollbackPackageUpdates(analysisId, { rollbackId });
      setRollbackDone(response);
      setRollbackId(null);
      onRollbackComplete(response);
    } catch (error) {
      setActionError(
        error instanceof Error ? error.message : 'Unable to revert manifest changes.',
      );
    } finally {
      setRollingBack(false);
    }
  };

  const updatedCount = applyResults.filter((r) => r.status === 'updated').length;
  const verificationFailed = Boolean(verification && !verification.succeeded);

  return (
    <dialog
      ref={dialogRef}
      aria-labelledby={titleId}
      {...({ closedby: isBusy ? 'none' : 'any' } as Record<string, string>)}
      className="m-auto w-[min(96vw,56rem)] max-h-[90vh] overflow-hidden rounded-2xl border border-slate-200 bg-white p-0 text-slate-900 shadow-2xl open:flex open:flex-col"
    >
      {/* Header */}
      <header className="flex items-start justify-between gap-4 border-b border-slate-200 bg-slate-50/90 px-6 py-4">
        <div className="space-y-1">
          <div className="flex items-center gap-2 text-blue-700">
            <FileDiff className="h-4 w-4" aria-hidden="true" />
            <span className="text-xs font-semibold uppercase tracking-wide">
              Manifest Diff Preview
            </span>
          </div>
          <h1 id={titleId} className="text-lg font-bold tracking-tight text-slate-900">
            {rollbackDone
              ? 'Changes Reverted'
              : phase === 'result'
                ? verificationFailed
                  ? 'Update Applied — Verification Failed'
                  : 'Update Complete'
                : packages.length === 1
                  ? `Preview Update: ${packages[0].name}`
                  : `Preview Updates (${packages.length} packages)`}
          </h1>
        </div>

        <button
          type="button"
          onClick={handleClose}
          disabled={isBusy}
          aria-label="Close update preview dialog"
          className="rounded-lg p-1.5 text-slate-500 transition-colors hover:bg-slate-200/70 hover:text-slate-900 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 disabled:opacity-40"
        >
          <X className="h-5 w-5" aria-hidden="true" />
        </button>
      </header>

      {/* Body */}
      <div className="flex-1 space-y-5 overflow-y-auto px-6 py-5 text-sm">
        {phase === 'preview' && (
          <>
            {previewLoading && (
              <div className="flex items-center gap-2.5 rounded-xl border border-slate-200 bg-slate-50 px-4 py-4 text-slate-700">
                <Loader2 className="h-4 w-4 animate-spin text-blue-600" aria-hidden="true" />
                <span>Generating exact manifest diff preview...</span>
              </div>
            )}

            {previewError && (
              <div
                role="alert"
                className="flex items-start gap-2.5 rounded-xl border border-rose-200 bg-rose-50 px-4 py-3 text-rose-900"
              >
                <AlertCircle className="mt-0.5 h-4 w-4 shrink-0 text-rose-600" aria-hidden="true" />
                <span>{previewError}</span>
              </div>
            )}

            {preview && (
              <>
                {/* Item summary */}
                <div className="space-y-2">
                  <h2 className="text-xs font-semibold uppercase tracking-wide text-slate-500">
                    Target Packages
                  </h2>
                  <ul className="divide-y divide-slate-100 rounded-xl border border-slate-200 bg-white">
                    {preview.results.map((item) => (
                      <li
                        key={`${item.packageId}-${item.status}`}
                        className="flex flex-wrap items-center justify-between gap-2 px-3.5 py-2 text-xs"
                      >
                        <div className="flex items-center gap-2">
                          <span className="font-mono font-semibold text-slate-900">
                            {item.packageName}
                          </span>
                          {item.status === 'updated' && item.updatedVersion ? (
                            <span className="font-mono text-slate-600">
                              {item.previousVersion} →{' '}
                              <span className="font-semibold text-emerald-700">
                                {item.updatedVersion}
                              </span>
                            </span>
                          ) : (
                            <span className="text-slate-500">{item.message}</span>
                          )}
                        </div>
                        <span
                          className={`rounded-full px-2 py-0.5 text-[10px] font-semibold uppercase tracking-wide ring-1 ring-inset ${
                            item.status === 'updated'
                              ? 'bg-emerald-50 text-emerald-700 ring-emerald-600/20'
                              : item.status === 'skipped'
                                ? 'bg-slate-100 text-slate-600 ring-slate-500/20'
                                : 'bg-rose-50 text-rose-700 ring-rose-600/20'
                          }`}
                        >
                          {item.status === 'updated' ? 'Ready' : item.status}
                        </span>
                      </li>
                    ))}
                  </ul>
                </div>

                {/* File diffs */}
                {preview.fileDiffs.length > 0 ? (
                  <div className="space-y-3">
                    <h2 className="text-xs font-semibold uppercase tracking-wide text-slate-500">
                      Manifest Changes ({preview.fileDiffs.length}{' '}
                      {preview.fileDiffs.length === 1 ? 'file' : 'files'})
                    </h2>
                    {preview.fileDiffs.map((diff) => (
                      <div
                        key={diff.filePath}
                        className="overflow-hidden rounded-xl border border-slate-200"
                      >
                        <div className="flex flex-wrap items-center justify-between gap-2 border-b border-slate-200 bg-slate-50 px-3.5 py-2 text-xs">
                          <div className="flex items-center gap-2">
                            <span className="font-mono font-semibold text-slate-900">
                              {diff.filePath}
                            </span>
                            <span className="rounded bg-white px-1.5 py-0.5 text-[10px] font-medium uppercase text-slate-600 ring-1 ring-inset ring-slate-200">
                              {diff.ecosystem}
                            </span>
                          </div>
                          <div className="flex items-center gap-2 font-mono text-[11px] font-semibold tabular-nums">
                            <span className="text-emerald-700">+{diff.additions}</span>
                            <span className="text-rose-700">-{diff.deletions}</span>
                          </div>
                        </div>

                        <div className="overflow-x-auto bg-white">
                          <table className="w-full border-collapse font-mono text-xs leading-5">
                            <tbody>
                              {diff.lines.map((line, index) => {
                                const rowClass =
                                  line.kind === 'added'
                                    ? 'bg-emerald-50/90 text-emerald-950'
                                    : line.kind === 'removed'
                                      ? 'bg-rose-50/90 text-rose-950'
                                      : 'bg-white text-slate-700';
                                const marker =
                                  line.kind === 'added'
                                    ? '+'
                                    : line.kind === 'removed'
                                      ? '-'
                                      : ' ';
                                return (
                                  <tr key={`${diff.filePath}-${index}`} className={rowClass}>
                                    <td className="w-10 select-none border-r border-slate-200/70 px-2 text-right tabular-nums text-slate-400">
                                      {line.oldLineNumber ?? ''}
                                    </td>
                                    <td className="w-10 select-none border-r border-slate-200/70 px-2 text-right tabular-nums text-slate-400">
                                      {line.newLineNumber ?? ''}
                                    </td>
                                    <td className="w-5 select-none pl-2 font-bold opacity-80">
                                      {marker}
                                    </td>
                                    <td className="whitespace-pre pr-4">{line.content}</td>
                                  </tr>
                                );
                              })}
                            </tbody>
                          </table>
                        </div>
                      </div>
                    ))}
                  </div>
                ) : (
                  <div className="rounded-xl border border-dashed border-slate-300 bg-slate-50 px-4 py-4 text-xs text-slate-600">
                    No manifest file changes would be made for the selected packages.
                  </div>
                )}

                {/* Opt-in post-update verification */}
                {supportsVerification && (
                  <fieldset className="space-y-3 rounded-xl border border-slate-200 bg-slate-50/70 p-4">
                    <legend className="flex items-center gap-1.5 px-1 text-xs font-semibold uppercase tracking-wide text-slate-700">
                      <ShieldCheck className="h-3.5 w-3.5 text-blue-600" aria-hidden="true" />
                      Post-Update Sync &amp; Verification (Optional)
                    </legend>
                    <p className="text-xs text-slate-600">
                      Runs allowlisted package-manager commands directly in your local project
                      directory with timeouts and captured logs. You can revert modified files
                      if any step fails.
                    </p>

                    <div className="space-y-2.5 text-xs">
                      <label className="flex cursor-pointer items-start gap-2.5 font-medium text-slate-800">
                        <input
                          type="checkbox"
                          checked={syncLockfile}
                          onChange={(e) => setSyncLockfile(e.target.checked)}
                          className="mt-0.5 h-4 w-4 rounded border-slate-300 text-blue-600 accent-blue-600 focus:ring-2 focus:ring-blue-500"
                        />
                        <span>
                          Sync lockfile &amp; re-score
                          <span className="block font-normal text-slate-500">
                            {hasNpmDiff && hasNuGetDiff
                              ? 'Runs npm install / dotnet restore and re-parses regenerated lockfiles.'
                              : hasNpmDiff
                                ? 'Regenerates package-lock.json and refreshes transitive risk scores.'
                                : 'Runs dotnet restore (updating packages.lock.json when enabled) and re-scores.'}
                          </span>
                        </span>
                      </label>

                      {syncLockfile && hasNpmDiff && (
                        <div className="ml-6 space-y-1.5 rounded-lg border border-slate-200 bg-white px-3 py-2.5">
                          <p className="text-[11px] font-semibold text-slate-600">
                            npm lockfile sync mode
                          </p>
                          <label className="flex cursor-pointer items-center gap-2 text-slate-700">
                            <input
                              type="radio"
                              name="npmSyncMode"
                              value="package-lock-only"
                              checked={npmSyncMode === 'package-lock-only'}
                              onChange={() => setNpmSyncMode('package-lock-only')}
                              className="h-3.5 w-3.5 text-blue-600 accent-blue-600"
                            />
                            <code className="font-mono text-[11px]">
                              npm install --package-lock-only
                            </code>
                            <span className="text-[11px] text-slate-500">(recommended)</span>
                          </label>
                          <label className="flex cursor-pointer items-center gap-2 text-slate-700">
                            <input
                              type="radio"
                              name="npmSyncMode"
                              value="full-install"
                              checked={npmSyncMode === 'full-install'}
                              onChange={() => setNpmSyncMode('full-install')}
                              className="h-3.5 w-3.5 text-blue-600 accent-blue-600"
                            />
                            <code className="font-mono text-[11px]">npm install</code>
                            <span className="text-[11px] text-slate-500">
                              (updates node_modules too)
                            </span>
                          </label>
                        </div>
                      )}

                      <label className="flex cursor-pointer items-start gap-2.5 font-medium text-slate-800">
                        <input
                          type="checkbox"
                          checked={runBuild}
                          onChange={(e) => setRunBuild(e.target.checked)}
                          className="mt-0.5 h-4 w-4 rounded border-slate-300 text-blue-600 accent-blue-600 focus:ring-2 focus:ring-blue-500"
                        />
                        <span>
                          Run build
                          <span className="block font-normal text-slate-500">
                            {hasNpmDiff && hasNuGetDiff
                              ? 'npm run build / dotnet build'
                              : hasNpmDiff
                                ? 'npm run build (skipped if script is not defined)'
                                : 'dotnet build'}
                          </span>
                        </span>
                      </label>

                      <label className="flex cursor-pointer items-start gap-2.5 font-medium text-slate-800">
                        <input
                          type="checkbox"
                          checked={runTests}
                          onChange={(e) => setRunTests(e.target.checked)}
                          className="mt-0.5 h-4 w-4 rounded border-slate-300 text-blue-600 accent-blue-600 focus:ring-2 focus:ring-blue-500"
                        />
                        <span>
                          Run tests
                          <span className="block font-normal text-slate-500">
                            {hasNpmDiff && hasNuGetDiff
                              ? 'npm test / dotnet test'
                              : hasNpmDiff
                                ? 'npm test (skipped if script is not defined)'
                                : 'dotnet test'}
                          </span>
                        </span>
                      </label>
                    </div>
                  </fieldset>
                )}
              </>
            )}
          </>
        )}

        {(phase === 'applying' || phase === 'verifying') && (
          <div
            role="status"
            aria-live="polite"
            className="flex flex-col items-center justify-center gap-3 rounded-xl border border-blue-200 bg-blue-50/70 px-6 py-10 text-center"
          >
            <Loader2 className="h-7 w-7 animate-spin text-blue-600" aria-hidden="true" />
            <p className="text-sm font-semibold text-blue-950">
              {phase === 'applying'
                ? 'Applying manifest updates...'
                : 'Manifests updated — running lockfile sync & verification...'}
            </p>
            <p className="max-w-md text-xs text-blue-900/80">
              {phase === 'applying'
                ? 'Saving rollback snapshot and writing updated manifest files.'
                : 'Executing allowlisted commands with captured output and timeout protection. Please keep this dialog open.'}
            </p>
          </div>
        )}

        {phase === 'result' && (
          <div className="space-y-4">
            {rollbackDone && (
              <div
                role="status"
                className="flex items-start gap-2.5 rounded-xl border border-emerald-200 bg-emerald-50 px-4 py-3 text-emerald-950"
              >
                <RotateCcw className="mt-0.5 h-4 w-4 shrink-0 text-emerald-600" aria-hidden="true" />
                <div className="space-y-1">
                  <p className="font-semibold">{rollbackDone.message}</p>
                  {rollbackDone.restoredFiles.length > 0 && (
                    <p className="font-mono text-xs">
                      Restored: {rollbackDone.restoredFiles.join(', ')}
                    </p>
                  )}
                  {rollbackDone.removedFiles.length > 0 && (
                    <p className="font-mono text-xs">
                      Removed: {rollbackDone.removedFiles.join(', ')}
                    </p>
                  )}
                </div>
              </div>
            )}

            {actionError && (
              <div
                role="alert"
                className="flex items-start gap-2.5 rounded-xl border border-rose-200 bg-rose-50 px-4 py-3 text-rose-900"
              >
                <AlertCircle className="mt-0.5 h-4 w-4 shrink-0 text-rose-600" aria-hidden="true" />
                <span>{actionError}</span>
              </div>
            )}

            {!rollbackDone && !actionError && (
              <div
                role={verificationFailed ? 'alert' : 'status'}
                className={`flex items-start gap-2.5 rounded-xl border px-4 py-3 ${
                  verificationFailed
                    ? 'border-rose-200 bg-rose-50 text-rose-950'
                    : 'border-emerald-200 bg-emerald-50 text-emerald-950'
                }`}
              >
                {verificationFailed ? (
                  <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-rose-600" aria-hidden="true" />
                ) : (
                  <CheckCircle2 className="mt-0.5 h-4 w-4 shrink-0 text-emerald-600" aria-hidden="true" />
                )}
                <div className="space-y-1">
                  <p className="font-semibold">
                    {verificationFailed
                      ? `Verification failed after updating ${updatedCount} ${updatedCount === 1 ? 'package' : 'packages'}.`
                      : `Successfully updated ${updatedCount} ${updatedCount === 1 ? 'package' : 'packages'}.`}
                  </p>
                  {verification?.lockfileRefreshed && (
                    <p className="text-xs">
                      Refreshed and re-scored lockfile(s):{' '}
                      <span className="font-mono font-semibold">
                        {verification.refreshedLockfiles.join(', ')}
                      </span>
                    </p>
                  )}
                  {verificationFailed && rollbackId && (
                    <p className="text-xs">
                      You can revert the modified manifest and lockfile state below.
                    </p>
                  )}
                </div>
              </div>
            )}

            {verification && verification.steps.length > 0 && (
              <div className="space-y-2.5">
                <h2 className="text-xs font-semibold uppercase tracking-wide text-slate-500">
                  Verification Logs
                </h2>
                {verification.steps.map((step, index) => {
                  const isFailure = step.status === 'failed' || step.status === 'timed-out';
                  const hasLogs = Boolean(step.stdout || step.stderr);
                  return (
                    <details
                      key={`${step.kind}-${step.workingDirectory}-${index}`}
                      open={isFailure}
                      className="group rounded-xl border border-slate-200 bg-white"
                    >
                      <summary className="flex cursor-pointer list-none flex-wrap items-center justify-between gap-2 px-4 py-3 text-xs focus:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-blue-500">
                        <div className="flex min-w-0 items-center gap-2">
                          <ChevronRight
                            className="h-4 w-4 shrink-0 text-slate-400 transition-transform group-open:rotate-90"
                            aria-hidden="true"
                          />
                          <Terminal className="h-3.5 w-3.5 shrink-0 text-slate-500" aria-hidden="true" />
                          <span className="font-semibold text-slate-800">
                            {getStepKindLabel(step.kind)}
                          </span>
                          <code className="truncate font-mono text-slate-700">{step.command}</code>
                          {step.workingDirectory !== '.' && (
                            <span className="rounded bg-slate-100 px-1.5 py-0.5 font-mono text-[10px] text-slate-500">
                              {step.workingDirectory}
                            </span>
                          )}
                        </div>
                        <div className="flex items-center gap-2">
                          {step.durationMs > 0 && (
                            <span className="inline-flex items-center gap-1 tabular-nums text-slate-500">
                              <Clock className="h-3 w-3" aria-hidden="true" />
                              {formatDuration(step.durationMs)}
                            </span>
                          )}
                          <span
                            className={`inline-flex items-center rounded-full px-2 py-0.5 text-[10px] font-semibold ring-1 ring-inset ${getStepStatusStyle(step.status)}`}
                          >
                            {getStepStatusLabel(step.status)}
                          </span>
                        </div>
                      </summary>

                      <div className="space-y-2.5 border-t border-slate-200 bg-slate-50/60 px-4 py-3 text-xs">
                        {step.message && <p className="text-slate-700">{step.message}</p>}
                        {step.outputTruncated && (
                          <p className="text-amber-800">
                            Command output was truncated to stay within the capture limit.
                          </p>
                        )}
                        {step.stderr && (
                          <div className="space-y-1">
                            <p className="font-semibold text-rose-700">stderr</p>
                            <pre className="max-h-48 overflow-auto rounded-lg border border-rose-200 bg-slate-950 p-3 font-mono text-[11px] text-rose-100">
                              <code>{step.stderr}</code>
                            </pre>
                          </div>
                        )}
                        {step.stdout && (
                          <div className="space-y-1">
                            <p className="font-semibold text-slate-600">stdout</p>
                            <pre className="max-h-48 overflow-auto rounded-lg border border-slate-200 bg-slate-950 p-3 font-mono text-[11px] text-slate-100">
                              <code>{step.stdout}</code>
                            </pre>
                          </div>
                        )}
                        {!hasLogs && !step.message && (
                          <p className="text-slate-500">No output captured.</p>
                        )}
                      </div>
                    </details>
                  );
                })}
              </div>
            )}
          </div>
        )}
      </div>

      {/* Footer */}
      <footer className="flex flex-wrap items-center justify-between gap-2 border-t border-slate-200 bg-slate-50/90 px-6 py-3.5">
        <div>
          {phase === 'result' && rollbackId && !rollbackDone && (
            <button
              type="button"
              onClick={() => void handleRollback()}
              disabled={rollingBack}
              className={`inline-flex items-center gap-1.5 rounded-lg border px-3.5 py-2 text-xs font-semibold transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-offset-1 disabled:opacity-50 ${
                verificationFailed
                  ? 'border-rose-300 bg-rose-600 text-white hover:bg-rose-700 focus-visible:ring-rose-500'
                  : 'border-slate-300 bg-white text-slate-700 hover:bg-slate-100 focus-visible:ring-blue-500'
              }`}
            >
              {rollingBack ? (
                <Loader2 className="h-3.5 w-3.5 animate-spin" aria-hidden="true" />
              ) : (
                <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
              )}
              {rollingBack ? 'Reverting...' : 'Revert Manifest Changes'}
            </button>
          )}
        </div>

        <div className="flex items-center gap-2">
          {phase === 'preview' ? (
            <>
              <button
                type="button"
                onClick={handleClose}
                autoFocus
                className="rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
              >
                Cancel
              </button>
              <button
                type="button"
                disabled={previewLoading || !preview?.hasChanges}
                onClick={() => void handleApply()}
                className="inline-flex items-center gap-1.5 rounded-lg bg-blue-600 px-4 py-2 text-sm font-semibold text-white shadow-sm hover:bg-blue-700 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-1 disabled:cursor-not-allowed disabled:opacity-50"
              >
                <ArrowUpCircle className="h-4 w-4" aria-hidden="true" />
                {supportsVerification && anyVerificationEnabled
                  ? 'Apply & Verify'
                  : 'Apply Updates'}
              </button>
            </>
          ) : (
            <button
              type="button"
              onClick={handleClose}
              disabled={isBusy}
              className="rounded-lg bg-slate-900 px-4 py-2 text-sm font-semibold text-white hover:bg-slate-800 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 disabled:opacity-50"
            >
              Done
            </button>
          )}
        </div>
      </footer>
    </dialog>
  );
}
