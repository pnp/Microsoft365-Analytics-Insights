import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { act, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { renderWithProvider } from '../test/renderWithProvider';
import { loadCatalog } from '../i18n';
import { fetchPromptCategoryRuns, fetchPromptCategorySchedule, type PromptCategorySchedule } from '../api/promptCategoriesApi';
import PromptCategoryRuns from './PromptCategoryRuns';

vi.mock('../api/promptCategoriesApi', () => ({ fetchPromptCategoryRuns: vi.fn(), fetchPromptCategorySchedule: vi.fn() }));
const schedule: PromptCategorySchedule = {
  importEnabled: true, intervalHours: 24, cadenceBypassed: false,
  lastCompletedUtc: '2000-01-02T12:00:00Z', nextEligibleUtc: '2000-01-03T12:00:00Z',
};
beforeEach(() => {
  vi.clearAllMocks();
  vi.mocked(fetchPromptCategoryRuns).mockResolvedValue([]);
  vi.mocked(fetchPromptCategorySchedule).mockResolvedValue(schedule);
});
afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); });

it('shows the next eligible time and completion in Spanish, with no promise of an exact start', async () => {
  await loadCatalog('es');
  vi.spyOn(Date, 'now').mockReturnValue(new Date('2000-01-03T10:00:00Z').getTime());
  renderWithProvider(<PromptCategoryRuns active />, { language: 'es' });
  const status = screen.getByRole('status', { name: 'Próxima importación del historial de interacciones' });
  expect(await within(status).findByText(/Podrá ejecutarse a partir del .*2000.*dentro de 2 horas/)).toBeInTheDocument();
  expect(within(status).getByText(/Última finalización correcta:/)).toBeInTheDocument();
  expect(within(status).getByText(/no un inicio garantizado/)).toBeInTheDocument();
  expect(within(status).getByText(/activarla no vuelve a procesar/)).toBeInTheDocument();
}, 30000);

it('becomes eligible when the boundary passes without making another storage request', async () => {
  vi.useFakeTimers();
  vi.setSystemTime(new Date('2000-01-03T11:59:30Z'));
  renderWithProvider(<PromptCategoryRuns active />);
  await act(async () => {});
  expect(screen.getByText(/Eligible from/)).toBeInTheDocument();
  await act(async () => { vi.advanceTimersByTime(60000); });
  expect(screen.getByText('Eligible now; the importer may already be running this stage.')).toBeInTheDocument();
  expect(fetchPromptCategorySchedule).toHaveBeenCalledTimes(1);
});

it.each([
  [{ ...schedule, importEnabled: false }, /Interaction-history import is disabled/],
  [{ ...schedule, cadenceBypassed: true, nextEligibleUtc: null }, /eligible on every importer pass/],
  [{ ...schedule, lastCompletedUtc: null, nextEligibleUtc: null }, /No completed import is recorded/],
] as const)('distinguishes disabled, bypassed and first-run schedules', async (value, message) => {
  vi.mocked(fetchPromptCategorySchedule).mockResolvedValue(value);
  renderWithProvider(<PromptCategoryRuns active />);
  expect(await screen.findByText(message)).toBeInTheDocument();
  if (!value.importEnabled) expect(screen.queryByText(/not a guaranteed start/)).not.toBeInTheDocument();
});

it('keeps counters available when the schedule cannot be read, and retries both independently', async () => {
  vi.mocked(fetchPromptCategorySchedule).mockRejectedValueOnce(new Error('untrusted checkpoint content'));
  renderWithProvider(<PromptCategoryRuns active />);
  expect(await screen.findByText(/The next import time could not be read/)).toBeInTheDocument();
  expect(screen.getByText('No import cycles have recorded counters yet.')).toBeInTheDocument();
  expect(screen.queryByText(/untrusted checkpoint content/)).not.toBeInTheDocument();
  await userEvent.setup().click(screen.getByRole('button', { name: 'Retry' }));
  expect(await screen.findByText(/Eligible now/)).toBeInTheDocument();
  expect(fetchPromptCategorySchedule).toHaveBeenCalledTimes(2);
  expect(fetchPromptCategoryRuns).toHaveBeenCalledTimes(2);
});

it('localises counters and unknown operational reasons without exposing the raw reason', async () => {
  await loadCatalog('es');
  vi.mocked(fetchPromptCategoryRuns).mockResolvedValue([{
    startedUtc: '2000-01-03T00:00:00Z',
    counters: { sent: 1234, httpAttempts: 125, classified: 1200, other: 100, notClassified: 34,
      capped: 0, failed: 34, inputTokens: 10000, outputTokens: 1000,
      reason: 'untrusted synthetic model output', taxonomyVersion: 'synthetic-version' },
  }]);
  renderWithProvider(<PromptCategoryRuns active />, { language: 'es' });
  const row = (await screen.findByText('Fallo del servicio del modelo')).closest('tr')!;
  const cells = within(row).getAllByRole('cell').map(c => c.textContent);
  expect(cells.slice(2)).toEqual(['1234', '1200', '100', '34', '0', '34', '10.000 / 1000', '125']);
  expect(screen.getByRole('columnheader', { name: 'Intentos HTTP' })).toBeInTheDocument();
  expect(screen.queryByText(/untrusted synthetic model output/)).not.toBeInTheDocument();
}, 30000);

it('shows a distinct, translated error with a retry that reloads', async () => {
  vi.mocked(fetchPromptCategoryRuns).mockRejectedValueOnce(Object.assign(new Error('raw server text'), { name: 'PromptCategoryApiError', code: 'storageTimeout' }));
  vi.mocked(fetchPromptCategoryRuns).mockResolvedValueOnce([]);
  renderWithProvider(<PromptCategoryRuns active />);
  expect(await screen.findByText(/did not answer in time/)).toBeInTheDocument();
  expect(screen.queryByText(/raw server text/)).not.toBeInTheDocument();
  await userEvent.setup().click(screen.getAllByRole('button', { name: 'Retry' })[0]);
  expect(await screen.findByText('No import cycles have recorded counters yet.')).toBeInTheDocument();
});

it('does not fetch counters when durable storage is unavailable', () => {
  renderWithProvider(<PromptCategoryRuns active storageAvailable={false} />);
  expect(fetchPromptCategoryRuns).not.toHaveBeenCalled();
  expect(fetchPromptCategorySchedule).not.toHaveBeenCalled();
  expect(screen.getByText('Import counters need durable Azure Table storage.')).toBeInTheDocument();
});

it('shows a loading state, then an empty message when no cycle has recorded counters', async () => {
  let resolve!: (value: never[]) => void;
  vi.mocked(fetchPromptCategoryRuns).mockReturnValue(new Promise(r => { resolve = r; }));
  renderWithProvider(<PromptCategoryRuns active />);
  expect(screen.getByText('Loading import counters…')).toBeInTheDocument();
  expect(screen.queryByText('No import cycles have recorded counters yet.')).not.toBeInTheDocument();
  resolve([]);
  expect(await screen.findByText('No import cycles have recorded counters yet.')).toBeInTheDocument();
  expect(screen.queryByText('Loading import counters…')).not.toBeInTheDocument();
});

it('does not request administrative diagnostics when inactive', () => {
  renderWithProvider(<PromptCategoryRuns active={false} />);
  expect(fetchPromptCategoryRuns).not.toHaveBeenCalled();
  expect(fetchPromptCategorySchedule).not.toHaveBeenCalled();
});
