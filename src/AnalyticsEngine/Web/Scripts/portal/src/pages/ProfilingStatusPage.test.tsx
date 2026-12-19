import { screen, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fetchProfilingStatus, fetchTraceLogs } from '../api/profilingStatusApi';
import { loadCatalog } from '../i18n';
import { renderWithProvider } from '../test/renderWithProvider';
import ProfilingStatusPage from './ProfilingStatusPage';

vi.mock('../api/profilingStatusApi', () => ({
  fetchProfilingStatus: vi.fn(),
  fetchTraceLogs: vi.fn(),
}));

describe('ProfilingStatusPage trace timestamps', () => {
  beforeEach(() => {
    vi.mocked(fetchProfilingStatus).mockResolvedValue({ compiledProfiling: [], activityTables: [] });
    vi.mocked(fetchTraceLogs).mockResolvedValue({
      rows: [{ id: 1, datetime: '2026-03-29T02:30:00', message: 'Contoso trace entry' }],
      totalCount: 1,
      page: 0,
      pageSize: 50,
      error: null,
    });
  });

  it.each([
    ['en', 'Profiling trace logs', 'Database time', /Azure SQL Database uses UTC.*configured time zone/],
    ['es', 'Registros de seguimiento de generación de perfiles', 'Hora de la base de datos', /Azure SQL Database usa UTC.*zona horaria configurada/],
  ] as const)('identifies the recorded clock without changing the stored time (%s)', async (language, name, header, description) => {
    await loadCatalog(language);
    renderWithProvider(<ProfilingStatusPage />, { language });

    const table = await screen.findByRole('table', { name });
    expect(within(table).getByRole('columnheader', { name: header })).toBeVisible();
    expect(table).toHaveAccessibleDescription(description);
    expect(within(table).getByRole('cell', { name: /\b0?2:30:00$/ })).toBeVisible();
  });
});
