import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { HowItWorksPage } from './HowItWorksPage';

describe('HowItWorksPage', () => {
  it('explains registry scanning steps, risk levels, and invokes onBack', async () => {
    const user = userEvent.setup();
    const onBack = vi.fn();

    render(<HowItWorksPage onBack={onBack} backLabel="Back to Scanner" />);

    expect(
      screen.getByRole('heading', { name: /how registries are scanned/i }),
    ).toBeInTheDocument();
    expect(screen.getByText(/registry\.npmjs\.org/i)).toBeInTheDocument();
    expect(screen.getByText(/api\.nuget\.org/i)).toBeInTheDocument();
    expect(screen.getByText(/api\.osv\.dev/i)).toBeInTheDocument();
    expect(screen.getByText(/api\.github\.com/i)).toBeInTheDocument();

    expect(screen.getByText('Low Risk')).toBeInTheDocument();
    expect(screen.getByText('Medium Risk')).toBeInTheDocument();
    expect(screen.getByText('High Risk')).toBeInTheDocument();
    expect(screen.getByText('Critical Risk')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /back to scanner/i }));
    expect(onBack).toHaveBeenCalledTimes(1);
  });
});
