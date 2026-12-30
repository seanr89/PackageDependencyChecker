import { useEffect, useId, useRef, useState } from 'react';
import {
  AlertCircle,
  ChevronDown,
  Download,
  FileCode2,
  FileJson,
  FileText,
  Loader2,
} from 'lucide-react';
import { exportReport } from '../api/analyzerClient';
import type {
  ProjectAnalysisSummary,
  ReportExportRequest,
  RiskLevel,
} from '../types/analysis';

export interface ExportMenuProps {
  analysisId: string;
  projects?: ProjectAnalysisSummary[];
  activeProjectFilter?: string | null;
}

const FORMAT_OPTIONS: Array<{
  format: ReportExportRequest['format'];
  label: string;
  extension: string;
  icon: typeof FileText;
}> = [
  { format: 'markdown', label: 'Markdown', extension: '.md', icon: FileText },
  { format: 'html', label: 'Standalone HTML', extension: '.html', icon: FileCode2 },
  { format: 'json', label: 'JSON', extension: '.json', icon: FileJson },
];

const RISK_FILTER_OPTIONS: Array<{ value: '' | RiskLevel; label: string }> = [
  { value: '', label: 'All' },
  { value: 'Low', label: 'Low' },
  { value: 'Medium', label: 'Medium' },
  { value: 'High', label: 'High' },
  { value: 'Critical', label: 'Critical' },
];

function triggerBrowserDownload(blob: Blob, filename: string): void {
  const objectUrl = URL.createObjectURL(blob);
  try {
    const anchor = document.createElement('a');
    anchor.href = objectUrl;
    anchor.download = filename;
    anchor.rel = 'noopener';
    document.body.appendChild(anchor);
    anchor.click();
    document.body.removeChild(anchor);
  } finally {
    URL.revokeObjectURL(objectUrl);
  }
}

export function ExportMenu({
  analysisId,
  projects,
  activeProjectFilter = null,
}: ExportMenuProps) {
  const [isOpen, setIsOpen] = useState(false);
  const [minRiskLevel, setMinRiskLevel] = useState<'' | RiskLevel>('');
  const [selectedProjectId, setSelectedProjectId] = useState<string>(
    activeProjectFilter ?? '',
  );
  const [groupByProject, setGroupByProject] = useState(false);
  const [exportingFormat, setExportingFormat] =
    useState<ReportExportRequest['format'] | null>(null);
  const [errorMessage, setErrorMessage] = useState<string | null>(null);

  const containerRef = useRef<HTMLDivElement>(null);
  const panelId = useId();
  const selectId = useId();
  const projectSelectId = useId();
  const groupCheckboxId = useId();
  const hasMultipleProjects = Boolean(projects && projects.length > 1);

  useEffect(() => {
    setSelectedProjectId(activeProjectFilter ?? '');
  }, [activeProjectFilter]);

  useEffect(() => {
    if (!isOpen) {
      return;
    }

    const handleMouseDown = (event: MouseEvent) => {
      if (
        containerRef.current &&
        event.target instanceof Node &&
        !containerRef.current.contains(event.target)
      ) {
        setIsOpen(false);
      }
    };

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault();
        setIsOpen(false);
      }
    };

    document.addEventListener('mousedown', handleMouseDown);
    document.addEventListener('keydown', handleKeyDown);
    return () => {
      document.removeEventListener('mousedown', handleMouseDown);
      document.removeEventListener('keydown', handleKeyDown);
    };
  }, [isOpen]);

  const handleToggle = () => {
    setIsOpen((prev) => !prev);
  };

  const handleExport = async (format: ReportExportRequest['format']) => {
    if (exportingFormat !== null) {
      return;
    }

    setErrorMessage(null);
    setExportingFormat(format);

    try {
      const request: ReportExportRequest = {
        analysisId,
        format,
        ...(minRiskLevel ? { minRiskLevel } : {}),
        ...(hasMultipleProjects && selectedProjectId
          ? { projectManifestId: selectedProjectId }
          : {}),
        ...(hasMultipleProjects && groupByProject
          ? { groupByProject: true }
          : {}),
      };

      const { blob, filename } = await exportReport(request);
      triggerBrowserDownload(blob, filename);
      setIsOpen(false);
    } catch (error) {
      setErrorMessage(
        error instanceof Error && error.message.trim()
          ? error.message
          : 'Failed to export report. Please try again.',
      );
    } finally {
      setExportingFormat(null);
    }
  };

  const isExporting = exportingFormat !== null;

  return (
    <div ref={containerRef} className="relative inline-block text-left">
      <button
        type="button"
        onClick={handleToggle}
        aria-expanded={isOpen}
        aria-controls={panelId}
        className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm font-medium text-slate-700 shadow-sm transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2"
      >
        {isExporting ? (
          <Loader2 className="h-4 w-4 animate-spin text-blue-600" aria-hidden="true" />
        ) : (
          <Download className="h-4 w-4" aria-hidden="true" />
        )}
        <span>{isExporting ? 'Exporting...' : 'Export'}</span>
        <ChevronDown className="h-3.5 w-3.5 text-slate-400" aria-hidden="true" />
      </button>

      {isOpen && (
        <div
          id={panelId}
          aria-label="Export report options"
          className="absolute right-0 z-30 mt-2 w-72 origin-top-right rounded-xl border border-slate-200 bg-white p-3 shadow-lg ring-1 ring-black/5"
        >
          <div className="mb-3 space-y-1.5 border-b border-slate-100 pb-3">
            <label
              htmlFor={selectId}
              className="block text-xs font-semibold text-slate-700"
            >
              Minimum Risk Level
            </label>
            <select
              id={selectId}
              value={minRiskLevel}
              disabled={isExporting}
              onChange={(event) =>
                setMinRiskLevel(event.target.value as '' | RiskLevel)
              }
              className="block w-full rounded-lg border border-slate-300 bg-white px-2.5 py-1.5 text-sm text-slate-900 shadow-sm focus:border-blue-500 focus:outline-none focus:ring-2 focus:ring-blue-500/20 disabled:cursor-not-allowed disabled:bg-slate-50 disabled:text-slate-400"
            >
              {RISK_FILTER_OPTIONS.map((option) => (
                <option key={option.label} value={option.value}>
                  {option.label}
                </option>
              ))}
            </select>

            {hasMultipleProjects && projects && (
              <div className="space-y-2 pt-2">
                <label
                  htmlFor={projectSelectId}
                  className="block text-xs font-semibold text-slate-700"
                >
                  Project
                </label>
                <select
                  id={projectSelectId}
                  value={selectedProjectId}
                  disabled={isExporting}
                  onChange={(event) => setSelectedProjectId(event.target.value)}
                  className="block w-full rounded-lg border border-slate-300 bg-white px-2.5 py-1.5 text-sm text-slate-900 shadow-sm focus:border-blue-500 focus:outline-none focus:ring-2 focus:ring-blue-500/20 disabled:cursor-not-allowed disabled:bg-slate-50 disabled:text-slate-400"
                >
                  <option value="">All Projects ({projects.length})</option>
                  {projects.map((project) => (
                    <option key={project.manifestId} value={project.manifestId}>
                      {project.projectName}
                    </option>
                  ))}
                </select>

                <label
                  htmlFor={groupCheckboxId}
                  className="flex cursor-pointer items-center gap-2 text-xs font-medium text-slate-700"
                >
                  <input
                    id={groupCheckboxId}
                    type="checkbox"
                    checked={groupByProject}
                    disabled={isExporting}
                    onChange={(event) => setGroupByProject(event.target.checked)}
                    className="h-3.5 w-3.5 rounded border-slate-300 text-blue-600 accent-blue-600 focus:ring-blue-500"
                  />
                  <span>Group report by project</span>
                </label>
              </div>
            )}
          </div>

          <div className="space-y-1">
            {FORMAT_OPTIONS.map(({ format, label, extension, icon: Icon }) => {
              const isCurrent = exportingFormat === format;
              return (
                <button
                  key={format}
                  type="button"
                  disabled={isExporting}
                  onClick={() => {
                    void handleExport(format);
                  }}
                  className="flex w-full items-center justify-between gap-2 rounded-lg px-2.5 py-2 text-left text-sm font-medium text-slate-700 transition-colors hover:bg-slate-100 hover:text-slate-900 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 disabled:cursor-not-allowed disabled:opacity-60"
                >
                  <span className="inline-flex items-center gap-2">
                    {isCurrent ? (
                      <Loader2
                        className="h-4 w-4 animate-spin text-blue-600"
                        aria-hidden="true"
                      />
                    ) : (
                      <Icon className="h-4 w-4 text-slate-500" aria-hidden="true" />
                    )}
                    <span>
                      {label}{' '}
                      <span className="font-mono text-xs text-slate-500">
                        ({extension})
                      </span>
                    </span>
                  </span>
                </button>
              );
            })}
          </div>

          {errorMessage && (
            <div
              role="alert"
              className="mt-3 flex items-start gap-2 rounded-lg border border-red-200 bg-red-50 px-2.5 py-2 text-xs text-red-800"
            >
              <AlertCircle
                className="mt-0.5 h-3.5 w-3.5 shrink-0 text-red-600"
                aria-hidden="true"
              />
              <span className="break-words">{errorMessage}</span>
            </div>
          )}
        </div>
      )}
    </div>
  );
}
