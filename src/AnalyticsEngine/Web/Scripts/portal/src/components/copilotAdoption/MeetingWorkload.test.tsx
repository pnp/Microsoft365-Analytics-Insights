import { screen } from '@testing-library/react';
import { beforeAll, describe, expect, it } from 'vitest';
import { loadCatalog } from '../../i18n';
import { renderWithProvider } from '../../test/renderWithProvider';
import type { MeetingWorkloadEvidence } from '../../types/copilotAdoption';
import MeetingWorkload from './MeetingWorkload';

const evidence: MeetingWorkloadEvidence = {
  status: 'available',
  fromUtc: '2026-01-01T00:00:00Z',
  throughUtc: '2026-01-07T00:00:00Z',
  organisedMinimum: 2,
  attendedMinimum: 5,
  cohorts: [
    { kind: 'organisers', people: 12, observedPeople: 5, observationWithheld: false, profile: { recurringOrganised: 12345 } },
    { kind: 'attendees', people: 8, observedPeople: null, observationWithheld: false, profile: {} },
  ],
};

describe('Meeting workflow evidence', () => {
  beforeAll(async () => { await loadCatalog('es'); });

  it('shows a lower bound beside unknown use, without analyst detail or a person drill-through by default', () => {
    renderWithProvider(<MeetingWorkload evidence={evidence} />);
    expect(screen.getByText('At least 5 with meeting-context evidence (41.7% of the group)')).toBeVisible();
    expect(screen.getByText(/actual use is unknown/)).toBeVisible();
    expect(screen.queryByText('Show workload details')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /coaching list/ })).not.toBeInTheDocument();
  });

  it('withdraws the comparison if the Teams window is unverified', () => {
    renderWithProvider(<MeetingWorkload evidence={{ ...evidence, status: 'teamsUnverified' }} showProfile />);
    expect(screen.getByText(/not verified for every day/)).toBeVisible();
    expect(screen.queryByText(/41.7%/)).not.toBeInTheDocument();
    expect(screen.queryByText('Show workload details')).not.toBeInTheDocument();
  });

  it('localises analyst profiles and percentages, and keeps missing metrics distinct from zero', () => {
    renderWithProvider(<MeetingWorkload evidence={evidence} showProfile />, { language: 'es' });
    expect(screen.getByRole('heading', { name: 'Flujo de trabajo de reuniones' })).toBeVisible();
    expect(screen.getByText(/41,7\s*%/)).toBeVisible();

    screen.getAllByText('Mostrar detalles de la actividad')[0].closest('details')?.setAttribute('open', '');
    expect(screen.getByText('12.345')).toBeVisible();
    expect(screen.getAllByText('—').length).toBeGreaterThan(0);
  });
});
