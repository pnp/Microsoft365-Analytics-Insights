import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen } from '@testing-library/react';
import { fetchMaintenance, saveMaintenance, type MaintenanceStatus } from '../api/databaseMaintenanceApi';
import { loadCatalog } from '../i18n';
import { renderWithProvider } from '../test/renderWithProvider';
import DatabaseMaintenanceCard from './DatabaseMaintenanceCard';

vi.mock('../api/databaseMaintenanceApi', () => ({ fetchMaintenance: vi.fn(), saveMaintenance: vi.fn() }));

const policy: MaintenanceStatus = {
  cleanupEnabled: false, retentionDays: 365, revision: 4,
  lastStartedUtc: null, lastCompletedUtc: null, lastResult: null, prunedBefore: null,
};

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(fetchMaintenance).mockResolvedValue(policy);
});

describe('Database maintenance', () => {
  it('requires confirmation of the exact deletion window and sends the version being edited', async () => {
    vi.mocked(saveMaintenance).mockResolvedValue({ ...policy, cleanupEnabled: true, retentionDays: 90, revision: 5 });
    renderWithProvider(<DatabaseMaintenanceCard />);
    const toggle = await screen.findByRole('switch');
    expect(toggle).not.toBeChecked();
    const save = screen.getByRole('button', { name: 'Save retention settings' });
    fireEvent.click(toggle);
    expect(save).toBeDisabled();
    fireEvent.click(screen.getByRole('checkbox'));
    expect(save).toBeEnabled();
    const days = screen.getByRole('spinbutton');
    fireEvent.change(days, { target: { value: '29' } });
    expect(save).toBeDisabled();
    expect(screen.getByText(/Enter a whole number/)).toBeInTheDocument();
    fireEvent.change(days, { target: { value: '90' } });
    expect(save).toBeDisabled();
    fireEvent.click(screen.getByRole('checkbox', { name: /90 days/ }));
    fireEvent.click(save);
    expect(await screen.findByText(/Retention settings saved/)).toBeInTheDocument();
    expect(saveMaintenance).toHaveBeenCalledWith({ cleanupEnabled: true, retentionDays: 90, revision: 4 });
    expect(save).toBeDisabled();
  });

  it('can disable cleanup without confirmation and refuses a stale edit', async () => {
    vi.mocked(fetchMaintenance).mockResolvedValue({ ...policy, cleanupEnabled: true });
    vi.mocked(saveMaintenance).mockResolvedValue(null);
    renderWithProvider(<DatabaseMaintenanceCard />);
    fireEvent.click(await screen.findByRole('switch'));
    fireEvent.click(screen.getByRole('button', { name: 'Save retention settings' }));
    expect(await screen.findByText(/Another administrator/)).toBeInTheDocument();
    expect(screen.getByRole('switch')).toBeDisabled();
    fireEvent.click(screen.getByRole('button', { name: 'Reload saved settings' }));
    expect(await screen.findByRole('switch')).toBeChecked();
  });

  it('reports partial cleanup in Spanish and never substitutes defaults on a failed read', async () => {
    await loadCatalog('es');
    vi.mocked(fetchMaintenance).mockRejectedValueOnce(new Error()).mockResolvedValue({
      ...policy, lastStartedUtc: '2026-01-04T23:00:00Z', lastResult: 'partial',
    });
    renderWithProvider(<DatabaseMaintenanceCard />, { language: 'es' });
    fireEvent.click(await screen.findByRole('button', { name: 'Reintentar' }));
    expect(screen.queryByRole('switch')).not.toBeInTheDocument();
    expect(await screen.findByText(/La limpieza se ha interrumpido/)).toBeInTheDocument();
  });
});
