import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import type { AnalysisWarning } from '../types/analysis';
import { WarningsBanner } from './WarningsBanner';

const SAMPLE_WARNINGS: AnalysisWarning[] = [
  {
    code: 'LOCKFILE_MISSING',
    stage: 'parsing',
    message: 'No package-lock.json supplied; analyzing direct dependencies only.',
  },
  {
    code: 'GITHUB_RATE_LIMITED',
    stage: 'changelogs',
    packageName: 'axios',
    message: 'GitHub API rate limit reached; remaining changelog lookups skipped.',
  },
];

describe('WarningsBanner', () => {
  it('renders nothing when warnings array is empty', () => {
    const { container } = render(<WarningsBanner warnings={[]} />);
    expect(container).toBeEmptyDOMElement();
  });

  it('renders collapsed summary header with count and expands/collapses warning details', async () => {
    const user = userEvent.setup();
    render(<WarningsBanner warnings={SAMPLE_WARNINGS} />);

    const toggle = screen.getByRole('button', { name: /2 analysis warnings/i });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByText('LOCKFILE_MISSING')).not.toBeInTheDocument();
    expect(screen.queryByText('GITHUB_RATE_LIMITED')).not.toBeInTheDocument();

    // Expand
    await user.click(toggle);
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByText('LOCKFILE_MISSING')).toBeInTheDocument();
    expect(screen.getByText('parsing')).toBeInTheDocument();
    expect(
      screen.getByText(
        'No package-lock.json supplied; analyzing direct dependencies only.',
      ),
    ).toBeInTheDocument();
    expect(screen.getByText('GITHUB_RATE_LIMITED')).toBeInTheDocument();
    expect(screen.getByText('changelogs')).toBeInTheDocument();
    expect(screen.getByText('axios')).toBeInTheDocument();
    expect(
      screen.getByText(
        'GitHub API rate limit reached; remaining changelog lookups skipped.',
      ),
    ).toBeInTheDocument();

    // Collapse again
    await user.click(toggle);
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByText('LOCKFILE_MISSING')).not.toBeInTheDocument();
  });

  it('uses singular wording for a single warning', () => {
    render(<WarningsBanner warnings={[SAMPLE_WARNINGS[0]]} />);
    expect(
      screen.getByRole('button', { name: /1 analysis warning/i }),
    ).toBeInTheDocument();
  });
});
