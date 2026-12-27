import { useEffect, useId, useMemo, useRef, useState } from 'react';
import {
  AlertTriangle,
  Check,
  CheckCircle2,
  Copy,
  GitBranch,
  Loader2,
  ShieldCheck,
  Terminal,
  X,
} from 'lucide-react';
import {
  createQuickWinsBranch,
  getGitRepoStatus,
} from '../api/analyzerClient';
import type {
  AnalysisResponse,
  CreateQuickWinsBranchResponse,
  GitRepoStatusResponse,
  PackageAnalysisResult,
} from '../types/analysis';
import { generatePrDescription } from '../utils/prDescription';

export interface QuickWinsBranchModalProps {
  isOpen: boolean;
  analysisId: string;
  analysis: AnalysisResponse;
  packages: PackageAnalysisResult[];
  isQuickWins: boolean;
  onClose: () => void;
  onBranchCreated: (response: CreateQuickWinsBranchResponse) => void;
}

type CopyTarget = 'pr' | 'push' | 'gh' | null;

export function QuickWinsBranchModal({
  isOpen,
  analysisId,
  analysis,
  packages,
  isQuickWins,
  onClose,
  onBranchCreated,
}: QuickWinsBranchModalProps) {
  const titleId = useId();
  const branchInputId = useId();
  const commitMsgId = useId();
  const dirtyConfirmId = useId();
  const panelRef = useRef<HTMLDivElement>(null);
  const onCloseRef = useRef(onClose);

  const [gitStatus, setGitStatus] = useState<GitRepoStatusResponse | null>(null);
  const [statusLoading, setStatusLoading] = useState(false);
  const [statusError, setStatusError] = useState<string | null>(null);

  const [branchName, setBranchName] = useState('');
  const [commitChanges, setCommitChanges] = useState(true);
  const [commitMessage, setCommitMessage] = useState('');
  const [allowDirty, setAllowDirty] = useState(false);

  const [submitting, setSubmitting] = useState(false);
  const [submitError, setSubmitError] = useState<string | null>(null);
  const [result, setResult] = useState<CreateQuickWinsBranchResponse | null>(null);
  const [copiedTarget, setCopiedTarget] = useState<CopyTarget>(null);

  const previewPr = useMemo(
    () => generatePrDescription(analysis, packages, { isQuickWins }),
    [analysis, packages, isQuickWins],
  );

  useEffect(() => {
    onCloseRef.current = onClose;
  }, [onClose]);

  useEffect(() => {
    if (!isOpen) {
      return;
    }

    const prevFocused =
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
      prevFocused?.focus?.();
    };
  }, [isOpen]);

  useEffect(() => {
    if (!isOpen) {
      return;
    }

    let cancelled = false;
    setGitStatus(null);
    setStatusError(null);
    setStatusLoading(true);
    setSubmitError(null);
    setResult(null);
    setAllowDirty(false);
    setCommitChanges(true);
    setCommitMessage(previewPr.title);
    setCopiedTarget(null);

    getGitRepoStatus(analysisId)
      .then((status) => {
        if (cancelled) {
          return;
        }
        setGitStatus(status);
        setBranchName(status.suggestedBranchName);
      })
      .catch((error) => {
        if (cancelled) {
          return;
        }
        setStatusError(
          error instanceof Error ? error.message : 'Unable to check Git repository status.',
        );
      })
      .finally(() => {
        if (!cancelled) {
          setStatusLoading(false);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [isOpen, analysisId, previewPr.title]);

  if (!isOpen) {
    return null;
  }

  const handleCopy = async (text: string, target: Exclude<CopyTarget, null>) => {
    try {
      await navigator.clipboard.writeText(text);
      setCopiedTarget(target);
      window.setTimeout(() => {
        setCopiedTarget((curr) => (curr === target ? null : curr));
      }, 2000);
    } catch {
      setCopiedTarget(null);
    }
  };

  const canSubmit =
    !statusLoading &&
    !submitting &&
    Boolean(gitStatus?.isGitRepository) &&
    branchName.trim().length > 0 &&
    packages.length > 0 &&
    (!gitStatus?.isDirty || allowDirty);

  const handleSubmit = async (event: React.FormEvent) => {
    event.preventDefault();
    if (!canSubmit) {
      return;
    }

    setSubmitting(true);
    setSubmitError(null);

    try {
      const response = await createQuickWinsBranch(analysisId, {
        packages: packages.map((pkg) => ({
          packageId: pkg.id,
          targetVersion: pkg.latestCompatibleVersion ?? pkg.latestVersion,
        })),
        branchName: branchName.trim(),
        allowDirtyWorkingTree: allowDirty,
        commitChanges,
        commitMessage: commitChanges ? commitMessage.trim() || previewPr.title : null,
      });

      setResult(response);
      onBranchCreated(response);
    } catch (error) {
      setSubmitError(
        error instanceof Error ? error.message : 'Failed to create Git branch.',
      );
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center p-4"
      role="dialog"
      aria-modal="true"
      aria-labelledby={titleId}
    >
      <div
        data-testid="quick-wins-modal-backdrop"
        className="fixed inset-0 bg-slate-900/45 backdrop-blur-[1px]"
        onClick={onClose}
        aria-hidden="true"
      />

      <div
        ref={panelRef}
        tabIndex={-1}
        className="relative z-10 flex max-h-[90vh] w-full max-w-2xl flex-col overflow-hidden rounded-2xl border border-slate-200 bg-white shadow-2xl outline-none"
      >
        {/* Header */}
        <header className="flex items-start justify-between gap-4 border-b border-slate-200 bg-slate-50/90 px-6 py-4">
          <div className="space-y-1">
            <div className="flex items-center gap-2 text-blue-700">
              <GitBranch className="h-4 w-4" aria-hidden="true" />
              <span className="text-xs font-semibold uppercase tracking-wide">
                Local Git Workflow
              </span>
            </div>
            <h2 id={titleId} className="text-lg font-bold tracking-tight text-slate-900">
              {result
                ? `Branch Created: ${result.branchName}`
                : isQuickWins
                  ? 'Create Quick Wins Branch'
                  : `Create Branch for ${packages.length} ${packages.length === 1 ? 'Package' : 'Packages'}`}
            </h2>
          </div>

          <button
            type="button"
            onClick={onClose}
            aria-label="Close branch dialog"
            className="rounded-lg p-1.5 text-slate-500 transition-colors hover:bg-slate-200/70 hover:text-slate-900 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
          >
            <X className="h-5 w-5" aria-hidden="true" />
          </button>
        </header>

        {/* Body */}
        <div className="flex-1 space-y-4 overflow-y-auto px-6 py-5 text-sm">
          {/* Safety notice */}
          <div className="flex items-start gap-2.5 rounded-xl border border-blue-200 bg-blue-50/70 px-3.5 py-2.5 text-xs text-blue-900">
            <ShieldCheck className="mt-0.5 h-4 w-4 shrink-0 text-blue-600" aria-hidden="true" />
            <span>
              Local Git operation only — DepCheck never pushes to a remote repository
              automatically. Review and push manually when ready.
            </span>
          </div>

          {result ? (
            <div className="space-y-4">
              <div className="rounded-xl border border-emerald-200 bg-emerald-50/80 p-4 text-emerald-950">
                <div className="flex items-start gap-2.5">
                  <CheckCircle2 className="mt-0.5 h-5 w-5 shrink-0 text-emerald-600" aria-hidden="true" />
                  <div className="space-y-1.5">
                    <p className="font-semibold">
                      Updated {result.modifiedFiles.length}{' '}
                      {result.modifiedFiles.length === 1 ? 'file' : 'files'} on{' '}
                      <span className="font-mono">{result.branchName}</span>
                    </p>
                    <p className="text-xs text-emerald-900/80">
                      Previous branch: <span className="font-mono">{result.previousBranch}</span>
                      {result.committed && result.commitSha ? (
                        <>
                          {' · '}Commit: <span className="font-mono font-semibold">{result.commitSha}</span>
                        </>
                      ) : (
                        ' · Changes left uncommitted on branch'
                      )}
                    </p>
                    <ul className="list-disc pl-4 font-mono text-xs">
                      {result.modifiedFiles.map((file) => (
                        <li key={file}>{file}</li>
                      ))}
                    </ul>
                  </div>
                </div>
              </div>

              <div className="space-y-2">
                <div className="flex items-center justify-between gap-2">
                  <h3 className="text-xs font-semibold uppercase tracking-wide text-slate-600">
                    Generated PR Description
                  </h3>
                  <button
                    type="button"
                    onClick={() =>
                      void handleCopy(
                        `# ${result.prTitle}\n\n${result.prBodyMarkdown}`,
                        'pr',
                      )
                    }
                    className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-2.5 py-1 text-xs font-medium text-slate-700 hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                  >
                    {copiedTarget === 'pr' ? (
                      <>
                        <Check className="h-3.5 w-3.5 text-emerald-600" aria-hidden="true" />
                        Copied
                      </>
                    ) : (
                      <>
                        <Copy className="h-3.5 w-3.5" aria-hidden="true" />
                        Copy PR Description
                      </>
                    )}
                  </button>
                </div>
                <pre className="max-h-48 overflow-auto rounded-lg border border-slate-200 bg-slate-950 p-3 font-mono text-xs text-slate-100">
                  <code>{result.prBodyMarkdown}</code>
                </pre>
              </div>

              <div className="space-y-2">
                <h3 className="text-xs font-semibold uppercase tracking-wide text-slate-600">
                  Optional Next Steps (Run Manually)
                </h3>
                <div className="flex items-center gap-2 rounded-lg border border-slate-200 bg-slate-50 px-3 py-2">
                  <Terminal className="h-3.5 w-3.5 shrink-0 text-slate-400" aria-hidden="true" />
                  <code className="min-w-0 flex-1 overflow-x-auto whitespace-nowrap font-mono text-xs text-slate-800">
                    {result.suggestedPushCommand}
                  </code>
                  <button
                    type="button"
                    onClick={() => void handleCopy(result.suggestedPushCommand, 'push')}
                    aria-label="Copy push command"
                    className="shrink-0 rounded border border-slate-200 bg-white px-2 py-1 text-xs font-medium text-slate-700 hover:bg-slate-100"
                  >
                    {copiedTarget === 'push' ? 'Copied' : 'Copy'}
                  </button>
                </div>
                <div className="flex items-center gap-2 rounded-lg border border-slate-200 bg-slate-50 px-3 py-2">
                  <Terminal className="h-3.5 w-3.5 shrink-0 text-slate-400" aria-hidden="true" />
                  <code className="min-w-0 flex-1 overflow-x-auto whitespace-nowrap font-mono text-xs text-slate-800">
                    {result.suggestedGhPrCommand}
                  </code>
                  <button
                    type="button"
                    onClick={() => void handleCopy(result.suggestedGhPrCommand, 'gh')}
                    aria-label="Copy gh pr create command"
                    className="shrink-0 rounded border border-slate-200 bg-white px-2 py-1 text-xs font-medium text-slate-700 hover:bg-slate-100"
                  >
                    {copiedTarget === 'gh' ? 'Copied' : 'Copy'}
                  </button>
                </div>
              </div>
            </div>
          ) : (
            <form id="quick-wins-branch-form" onSubmit={handleSubmit} className="space-y-4">
              {statusLoading && (
                <div className="flex items-center gap-2 rounded-lg border border-slate-200 bg-slate-50 px-4 py-3 text-slate-600">
                  <Loader2 className="h-4 w-4 animate-spin text-blue-600" aria-hidden="true" />
                  Checking local Git repository status...
                </div>
              )}

              {statusError && (
                <div
                  role="alert"
                  className="flex items-start gap-2 rounded-lg border border-rose-200 bg-rose-50 px-3.5 py-2.5 text-xs text-rose-900"
                >
                  <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-rose-600" aria-hidden="true" />
                  <span>{statusError}</span>
                </div>
              )}

              {gitStatus && !gitStatus.isGitRepository && (
                <div
                  role="alert"
                  className="space-y-2 rounded-xl border border-amber-200 bg-amber-50 p-3.5 text-xs text-amber-950"
                >
                  <div className="flex items-start gap-2">
                    <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-amber-600" aria-hidden="true" />
                    <p>{gitStatus.warningMessage ?? 'This directory is not a Git repository.'}</p>
                  </div>
                  <button
                    type="button"
                    onClick={() => void handleCopy(previewPr.body, 'pr')}
                    className="inline-flex items-center gap-1.5 rounded-lg border border-amber-300 bg-white px-2.5 py-1 text-xs font-medium text-amber-900 hover:bg-amber-100"
                  >
                    {copiedTarget === 'pr' ? (
                      <>
                        <Check className="h-3.5 w-3.5 text-emerald-600" aria-hidden="true" />
                        Copied PR Description
                      </>
                    ) : (
                      <>
                        <Copy className="h-3.5 w-3.5" aria-hidden="true" />
                        Copy PR Description
                      </>
                    )}
                  </button>
                </div>
              )}

              {gitStatus?.isGitRepository && (
                <>
                  <div className="rounded-lg border border-slate-200 bg-slate-50 px-3.5 py-2.5 text-xs text-slate-700">
                    Current branch:{' '}
                    <span className="font-mono font-semibold text-slate-900">
                      {gitStatus.isDetachedHead
                        ? 'Detached HEAD'
                        : gitStatus.currentBranch ?? 'unknown'}
                    </span>
                    {' · '}Packages included:{' '}
                    <span className="font-semibold text-slate-900">{packages.length}</span>
                  </div>

                  {gitStatus.isDirty && (
                    <div
                      role="alert"
                      className="space-y-2.5 rounded-xl border border-amber-300 bg-amber-50 p-3.5 text-xs text-amber-950"
                    >
                      <div className="flex items-start gap-2">
                        <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-amber-600" aria-hidden="true" />
                        <div className="space-y-1">
                          <p className="font-semibold">Working tree has uncommitted changes</p>
                          <p>
                            DepCheck will only stage and commit the manifest files it updates.
                          </p>
                          <ul className="max-h-24 list-disc overflow-y-auto pl-4 font-mono text-[11px]">
                            {gitStatus.dirtyFiles.map((file) => (
                              <li key={file}>{file}</li>
                            ))}
                          </ul>
                        </div>
                      </div>
                      <label
                        htmlFor={dirtyConfirmId}
                        className="flex cursor-pointer items-start gap-2 font-medium"
                      >
                        <input
                          id={dirtyConfirmId}
                          type="checkbox"
                          checked={allowDirty}
                          onChange={(e) => setAllowDirty(e.target.checked)}
                          className="mt-0.5 h-4 w-4 rounded border-amber-400 text-amber-600 accent-amber-600 focus:ring-2 focus:ring-amber-500"
                        />
                        <span>
                          I understand there are uncommitted changes; proceed and commit only
                          DepCheck-modified manifest files
                        </span>
                      </label>
                    </div>
                  )}

                  <div className="space-y-1.5">
                    <label
                      htmlFor={branchInputId}
                      className="block text-xs font-semibold text-slate-700"
                    >
                      New branch name
                    </label>
                    <input
                      id={branchInputId}
                      type="text"
                      value={branchName}
                      onChange={(e) => setBranchName(e.target.value)}
                      required
                      className="w-full rounded-lg border border-slate-300 px-3 py-2 font-mono text-sm text-slate-900 focus:border-blue-500 focus:outline-none focus:ring-2 focus:ring-blue-500/20"
                    />
                  </div>

                  <div className="space-y-2">
                    <label className="flex cursor-pointer items-center gap-2 text-xs font-semibold text-slate-700">
                      <input
                        type="checkbox"
                        checked={commitChanges}
                        onChange={(e) => setCommitChanges(e.target.checked)}
                        className="h-4 w-4 rounded border-slate-300 text-blue-600 accent-blue-600 focus:ring-2 focus:ring-blue-500"
                      />
                      Commit modified manifest files locally
                    </label>

                    {commitChanges && (
                      <div className="space-y-1">
                        <label
                          htmlFor={commitMsgId}
                          className="block text-xs font-medium text-slate-600"
                        >
                          Commit message
                        </label>
                        <input
                          id={commitMsgId}
                          type="text"
                          value={commitMessage}
                          onChange={(e) => setCommitMessage(e.target.value)}
                          className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-blue-500 focus:outline-none focus:ring-2 focus:ring-blue-500/20"
                        />
                      </div>
                    )}
                  </div>
                </>
              )}

              {submitError && (
                <div
                  role="alert"
                  className="flex items-start gap-2 rounded-lg border border-rose-200 bg-rose-50 px-3.5 py-2.5 text-xs text-rose-900"
                >
                  <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-rose-600" aria-hidden="true" />
                  <span>{submitError}</span>
                </div>
              )}
            </form>
          )}
        </div>

        {/* Footer */}
        <footer className="flex items-center justify-end gap-2 border-t border-slate-200 bg-slate-50/90 px-6 py-3.5">
          {result ? (
            <button
              type="button"
              onClick={onClose}
              className="rounded-lg bg-slate-900 px-4 py-2 text-sm font-semibold text-white hover:bg-slate-800 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
            >
              Done
            </button>
          ) : (
            <>
              <button
                type="button"
                onClick={onClose}
                disabled={submitting}
                className="rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 disabled:opacity-50"
              >
                Cancel
              </button>
              <button
                type="submit"
                form="quick-wins-branch-form"
                disabled={!canSubmit}
                className="inline-flex items-center gap-1.5 rounded-lg bg-blue-600 px-4 py-2 text-sm font-semibold text-white shadow-sm hover:bg-blue-700 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-1 disabled:cursor-not-allowed disabled:opacity-50"
              >
                {submitting ? (
                  <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />
                ) : (
                  <GitBranch className="h-4 w-4" aria-hidden="true" />
                )}
                {submitting ? 'Creating Branch...' : 'Create Branch'}
              </button>
            </>
          )}
        </footer>
      </div>
    </div>
  );
}
