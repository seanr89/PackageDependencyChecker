import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import type { AnalysisProgressEvent } from '../types/analysis';
import { ProgressStepper } from './ProgressStepper';

function makeEvent(overrides: Partial<AnalysisProgressEvent>): AnalysisProgressEvent {
  return {
    analysisId: 'job-42',
    stage: 'queued',
    percent: 0,
    completedItems: 0,
    totalItems: 0,
    message: 'Queued for analysis',
    timestampUtc: '2026-12-24T15:00:00Z',
    ...overrides,
  };
}

describe('ProgressStepper', () => {
  it('renders stage progression, percent bar, and item counts while running', () => {
    const { container } = render(
      <ProgressStepper
        progress={makeEvent({
          stage: 'registries',
          percent: 42,
          completedItems: 21,
          totalItems: 50,
          message: 'Querying npm registry metadata...',
        })}
      />,
    );

    expect(screen.getByText('Analyzing Dependencies...')).toBeInTheDocument();
    expect(screen.getByText('Querying npm registry metadata...')).toBeInTheDocument();
    expect(screen.getByText('42%')).toBeInTheDocument();
    expect(screen.getByText('21 / 50 items')).toBeInTheDocument();

    const progressBar = screen.getByRole('progressbar');
    expect(progressBar).toHaveAttribute('aria-valuenow', '42');
    expect(progressBar).toHaveAttribute('aria-valuemin', '0');
    expect(progressBar).toHaveAttribute('aria-valuemax', '100');

    expect(container.querySelector('[data-stage="queued"]')).toHaveAttribute(
      'data-status',
      'completed',
    );
    expect(container.querySelector('[data-stage="parsing"]')).toHaveAttribute(
      'data-status',
      'completed',
    );
    expect(container.querySelector('[data-stage="registries"]')).toHaveAttribute(
      'data-status',
      'active',
    );
    expect(container.querySelector('[data-stage="registries"]')).toHaveAttribute(
      'aria-current',
      'step',
    );
    expect(container.querySelector('[data-stage="advisories"]')).toHaveAttribute(
      'data-status',
      'pending',
    );
    expect(container.querySelector('[data-stage="completed"]')).toHaveAttribute(
      'data-status',
      'pending',
    );
  });

  it('omits item counts when totalItems is zero', () => {
    render(
      <ProgressStepper
        progress={makeEvent({
          stage: 'parsing',
          percent: 10,
          completedItems: 0,
          totalItems: 0,
          message: 'Parsing manifest files...',
        })}
      />,
    );

    expect(screen.queryByText(/\/ \d+ items/i)).not.toBeInTheDocument();
  });

  it('marks all stages completed when analysis finishes', () => {
    const { container } = render(
      <ProgressStepper
        progress={makeEvent({
          stage: 'completed',
          percent: 100,
          completedItems: 50,
          totalItems: 50,
          message: 'Analysis complete.',
        })}
      />,
    );

    expect(screen.getByText('Analysis Complete')).toBeInTheDocument();
    expect(screen.getByText('100%')).toBeInTheDocument();

    const stages = container.querySelectorAll('[data-stage]');
    expect(stages).toHaveLength(8);
    stages.forEach((el) => {
      expect(el).toHaveAttribute('data-status', 'completed');
    });
  });

  it('renders failure state with error details, highlights the failed stage, and triggers retry', async () => {
    const user = userEvent.setup();
    const onRetry = vi.fn();

    const { container } = render(
      <ProgressStepper
        progress={makeEvent({
          stage: 'failed',
          percent: 55,
          completedItems: 10,
          totalItems: 50,
          message: 'Failed while querying OSV.',
          errorMessage: 'Upstream advisory service timed out.',
        })}
        lastActiveStage="advisories"
        onRetry={onRetry}
      />,
    );

    expect(screen.getByText('Analysis Failed')).toBeInTheDocument();
    expect(screen.getByRole('alert')).toHaveTextContent(
      'Upstream advisory service timed out.',
    );

    expect(container.querySelector('[data-stage="registries"]')).toHaveAttribute(
      'data-status',
      'completed',
    );
    expect(container.querySelector('[data-stage="advisories"]')).toHaveAttribute(
      'data-status',
      'failed',
    );
    expect(container.querySelector('[data-stage="changelogs"]')).toHaveAttribute(
      'data-status',
      'pending',
    );

    await user.click(screen.getByRole('button', { name: /try again/i }));
    expect(onRetry).toHaveBeenCalledTimes(1);
  });
});
