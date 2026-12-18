import { screen } from '@testing-library/react';
import { expect, it, vi } from 'vitest';
import { loadCatalog } from '../../i18n';
import { renderWithProvider } from '../../test/renderWithProvider';
import type { HealthSummary } from '../../types/health';
import OverviewPanel from './OverviewPanel';

function overview(percent: number | null, reasons: string[] = []) {
  const data: HealthSummary = {
    buildLabel: null,
    loadedAtUtc: '2026-01-01T00:00:00Z',
    appInsightsConfigured: true,
    overallStatus: reasons.length ? 'Degraded' : 'Healthy',
    overallReasons: reasons,
    copilotInteractionIdUsedPercent: percent,
    sections: [],
  };
  return <OverviewPanel state={{ data, loading: false, error: null, refreshing: false, reload: vi.fn() }} onOpenSection={vi.fn()} />;
}

it('shows an unknown measurement rather than zero', () => {
  renderWithProvider(overview(null));
  expect(screen.getByText('Could not measure Copilot interaction ID usage.')).toBeVisible();
  expect(screen.queryByText(/0%/)).not.toBeInTheDocument();
});

it('localises the warning and percentage for Spanish readers', async () => {
  await loadCatalog('es');
  renderWithProvider(overview(75.1, ['copilotInteractionId.capacityWarning']), { language: 'es' });
  expect(screen.getByText(/75,1\s?%/)).toBeVisible();
  expect(screen.getByText(/Eliminar interacciones antiguas no libera identificadores/)).toBeVisible();
});
