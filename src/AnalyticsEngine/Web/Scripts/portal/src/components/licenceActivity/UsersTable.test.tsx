import { describe, it, expect } from 'vitest';
import { screen, fireEvent } from '@testing-library/react';
import { renderWithProvider } from '../../test/renderWithProvider';
import UsersTable from './UsersTable';
import { WORKLOADS } from '../../types/licenceActivity';
import type { LicenceActivityEvidence, LicenceActivityUser } from '../../types/licenceActivity';

function evidence(over: Partial<LicenceActivityEvidence> = {}): LicenceActivityEvidence {
  return {
    workload: 'teams',
    status: 'known',
    band: 'high',
    source: 'Usage reports',
    measure: 'activity counted by Microsoft',
    activeSamples: 15,
    observedSamples: 20,
    expectedSamples: 20,
    averageActions: 3.5,
    lastActivityUtc: '2026-05-19T00:00:00Z',
    ...over,
  };
}

function usr(over: Partial<LicenceActivityUser> = {}): LicenceActivityUser {
  return {
    userId: Math.floor(Math.random() * 1e9),
    userPrincipalName: 'ada@contoso.com',
    department: 'Engineering',
    country: 'Greece',
    accountEnabled: true,
    workloads: [evidence()],
    ...over,
  };
}

describe('UsersTable', () => {
  it('identifies the person by sign-in address only (no display names exist to show or invent)', () => {
    renderWithProvider(<UsersTable rows={[usr()]} workload="teams" workloadLabel="Teams" />);
    expect(screen.getByText('ada@contoso.com')).toBeInTheDocument();
  });

  it('renders non-Latin (Greek) department text without corruption', () => {
    // Department is a Unicode-safe field (unlike the ASCII-by-policy UPN).
    renderWithProvider(
      <UsersTable rows={[usr({ department: 'Καλημέρα κόσμε' })]} workload="teams" workloadLabel="Teams" />,
    );
    expect(screen.getByText('Καλημέρα κόσμε')).toBeInTheDocument();
  });

  it('shows how often the person was active and a coloured activity badge', () => {
    renderWithProvider(<UsersTable rows={[usr()]} workload="teams" workloadLabel="Teams" />);
    // Active in 15 of the 20 measurements taken = 75% (the parenthesised cell value, not the tooltip).
    expect(screen.getByText('(75%)')).toBeInTheDocument();
    expect(screen.getByText('High')).toBeInTheDocument();
  });

  it('renders an unknown band (incomplete coverage) as Unknown, not zero', () => {
    renderWithProvider(
      <UsersTable
        rows={[usr({ workloads: [evidence({
          status: 'missingCoverage', band: 'unknown', activeSamples: 0, observedSamples: 4, averageActions: null,
        })] })]}
        workload="teams"
        workloadLabel="Teams"
      />,
    );
    expect(screen.getByText('Missing coverage')).toBeInTheDocument();
    expect(screen.getAllByText('Unknown')).toHaveLength(2);
    expect(screen.queryByText('(0%)')).not.toBeInTheDocument();
    // A user with no evidence for the workload at all is also Unknown, never a zero.
    renderWithProvider(<UsersTable rows={[usr({ workloads: [] })]} workload="copilot" workloadLabel="Copilot" />);
    expect(screen.getAllByText('Unknown').length).toBeGreaterThan(0);
  });

  it('expands a row to show all five workloads (so the same person can be inspected without re-ranking)', () => {
    const user = usr({
      workloads: WORKLOADS.map((w) =>
        evidence({
          workload: w.key,
          status: w.key === 'copilot' ? 'notImported' : 'available',
          band: w.key === 'copilot' ? 'unknown' : 'high',
        }),
      ),
    });
    renderWithProvider(<UsersTable rows={[user]} workload="teams" workloadLabel="Teams" />);

    // Collapsed: only the selected workload is summarised, so the not-imported one isn't shown yet.
    expect(screen.queryByText('Not imported')).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: /Show all services/ }));

    // Expanded: every workload is listed with its coverage status.
    for (const w of WORKLOADS) {
      expect(screen.getAllByText(w.label).length).toBeGreaterThan(0);
    }
    expect(screen.getByText('Not imported')).toBeInTheDocument();
  });

  it('keeps the expected sample count visible when no per-user observations exist', () => {
    renderWithProvider(
      <UsersTable
        rows={[usr({ workloads: [evidence({
          status: 'missingCoverage', band: 'unknown', activeSamples: 0,
          observedSamples: 0, expectedSamples: 8, averageActions: null, lastActivityUtc: null,
        })] })]}
        workload="teams"
        workloadLabel="Teams"
      />,
    );
    fireEvent.click(screen.getByRole('button', { name: /Show all services/ }));
    expect(screen.getAllByText(/0 of 8 measured/).length).toBeGreaterThan(0);
    expect(screen.getAllByText('Unknown').length).toBeGreaterThan(0);
  });
});
