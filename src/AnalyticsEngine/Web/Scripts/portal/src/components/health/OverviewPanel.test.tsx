import { screen, within } from '@testing-library/react';
import { expect, it, vi } from 'vitest';
import { loadCatalog } from '../../i18n';
import { renderWithProvider } from '../../test/renderWithProvider';
import type { HealthSummary } from '../../types/health';
import OverviewPanel from './OverviewPanel';

function overview(percent: number | null, reasons: string[] = [], sections: HealthSummary['sections'] = []) {
  const data: HealthSummary = {
    buildLabel: null,
    loadedAtUtc: '2026-01-01T00:00:00Z',
    appInsightsConfigured: true,
    overallStatus: reasons.length ? 'Degraded' : 'Healthy',
    overallReasons: reasons,
    copilotInteractionIdUsedPercent: percent,
    sections,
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

it.each([
  ['en', /New Copilot interactions cannot be saved/],
  ['es', /No se pueden guardar nuevas interacciones de Copilot/],
] as const)('explains confirmed identity exhaustion in %s', async (language, message) => {
  await loadCatalog(language);
  renderWithProvider(overview(100, ['copilotInteractionId.capacityExhausted']), { language });
  expect(screen.getByText(message)).toBeVisible();
});

it.each([
  ['en', /App-only Team metadata can still import with a certificate/, /ingestion and the webhook subscription check need a runtime client secret/, /^Channel messages need/, /^Call records need/],
  ['es', /Los metadatos de los equipos se pueden seguir importando con un certificado/, /la comprobación de la suscripción del webhook requieren un secreto de cliente/, /^Los mensajes de canal requieren/, /^Los registros de llamadas requieren/],
] as const)('explains the Teams workload restrictions in %s and keeps the table notes compact', async (language, metadata, calls, channelNote, callsNote) => {
  await loadCatalog(language);
  const reasons = [
    'health.reason.teamsChannelContentNeedsRuntimeSecret',
    'health.reason.teamsCallRecordsNeedRuntimeSecret',
  ];
  renderWithProvider(overview(null, reasons, [{ key: 'config', label: 'Configuration', status: 'Degraded', reasons }]), { language });
  expect(screen.getByText(metadata)).toBeVisible();
  expect(screen.getByText(calls)).toBeVisible();
  const table = within(screen.getByRole('table'));
  expect(table.getByText(channelNote)).toBeVisible();
  expect(table.getByText(callsNote)).toBeVisible();
});
