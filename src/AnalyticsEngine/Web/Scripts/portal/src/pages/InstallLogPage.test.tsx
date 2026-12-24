import { fireEvent, screen, within } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { fetchInstallLog } from '../api/installLogApi';
import { loadCatalog } from '../i18n';
import { renderWithProvider } from '../test/renderWithProvider';
import InstallLogPage from './InstallLogPage';

vi.mock('../api/installLogApi', () => ({ fetchInstallLog: vi.fn() }));

describe('Install log timestamps', () => {
  it.each([
    ['en', 'Install log', 'View log', /installer time; zone not recorded/],
    ['es', 'Registro de instalación', 'Ver registro', /hora del instalador; zona no registrada/],
  ] as const)('shows both the known instant and the unconverted legacy time (%s)', async (language, name, viewLog, legacyLabel) => {
    const entries = [
      {
        id: 2, dateApplied: '2026-03-29T01:40:00', dateAppliedWithOffset: '2026-03-29T01:40:00-04:00',
        installedByUser: 'Contoso installer', messages: 'Synthetic log', configJson: null, isCurrent: true,
      },
      {
        id: 1, dateApplied: '2026-03-29T02:30:00', installedByUser: null,
        messages: 'Synthetic legacy log', configJson: null, isCurrent: false,
      },
    ];
    vi.mocked(fetchInstallLog).mockResolvedValue(entries);
    await loadCatalog(language);
    renderWithProvider(<InstallLogPage />, { language });

    const table = await screen.findByRole('table', { name });
    const current = within(table).getByRole('row', { name: /Contoso installer/ });
    expect(within(current).getByRole('cell', { name: /\b0?5:40:00.*UTC/ })).toBeVisible();
    const historical = within(table).getByRole('row', { name: legacyLabel });
    expect(within(historical).getByRole('cell', { name: /\b0?2:30:00/ })).toBeVisible();
    fireEvent.click(within(historical).getByRole('button', { name: viewLog }));
    expect(await screen.findByRole('dialog', { name: legacyLabel })).toHaveAccessibleName(/\b0?2:30:00/);
  });
});
