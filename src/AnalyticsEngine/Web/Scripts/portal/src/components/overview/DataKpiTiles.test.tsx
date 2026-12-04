import { expect, it } from 'vitest';
import { screen } from '@testing-library/react';
import { renderWithProvider } from '../../test/renderWithProvider';
import { loadCatalog, translateStatic, type TFunction } from '../../i18n';
import type { NamedCount } from '../../types/systemStatus';
import DataKpiTiles, { figureKindText } from './DataKpiTiles';
import OverviewFigureHelp from './OverviewFigureHelp';

it('shows a figure the server could not count as a dash, not as zero, and keeps its tile', () => {
  const counts: NamedCount[] = [
    { key: 'auditEvents', name: 'Audit events', count: null, hint: null },
    { key: 'users', name: 'Users', count: 1234, hint: null },
  ];

  renderWithProvider(<DataKpiTiles counts={counts} />);

  expect(screen.getByText('-')).toBeInTheDocument();
  expect(screen.queryByText('0')).not.toBeInTheDocument();
  expect(screen.getByText('1,234')).toBeInTheDocument();
});

const threeHoursAgo = () => new Date(Date.now() - 3 * 60 * 60 * 1000).toISOString();

it('says what each figure counts and how old its data is, from the facts the server sends', () => {
  const counts: NamedCount[] = [
    { key: 'users', name: 'Users', count: 200, hint: null, kind: 'inventory', lastRefreshUtc: threeHoursAgo() },
    {
      key: 'auditEvents',
      name: 'Audit events',
      count: 5000,
      hint: null,
      kind: 'retainedActivity',
      earliestUtc: '2025-01-31T23:30:00Z',
      newestUtc: '2026-11-30T08:00:00Z',
    },
  ];

  renderWithProvider(<DataKpiTiles counts={counts} />);

  expect(screen.getByText('Current inventory')).toBeInTheDocument();
  expect(screen.getByText('Last refreshed 3 hours ago')).toBeInTheDocument();
  expect(screen.getByText('All retained activity')).toBeInTheDocument();
  // A calendar date in UTC, as the server stamped it - not shifted into the next day by the browser's zone.
  expect(screen.getByText('Earliest retained: 31 Jan 2025')).toBeInTheDocument();
  expect(screen.getByText('Newest record: 30 Nov 2026')).toBeInTheDocument();
});

it('writes the facts in Spanish on a Spanish page', async () => {
  await loadCatalog('es');
  const counts: NamedCount[] = [
    { key: 'users', name: 'Users', count: 200, hint: null, kind: 'inventory', lastRefreshUtc: threeHoursAgo() },
    { key: 'webHits', name: 'Page views', count: 10, hint: null, kind: 'retainedActivity', earliestUtc: '2025-01-31T00:00:00Z' },
  ];

  renderWithProvider(<DataKpiTiles counts={counts} />, { language: 'es' });

  expect(await screen.findByText('Inventario actual')).toBeInTheDocument();
  expect(screen.getByText('Actualizado por última vez hace 3 horas')).toBeInTheDocument();
  expect(screen.getByText('Toda la actividad conservada')).toBeInTheDocument();
  expect(screen.getByText(/^Primer registro conservado: 31 ene\.? 2025$/)).toBeInTheDocument();
});

const en: TFunction = (key, values) => translateStatic('en', key, values);

it('states the length of a windowed figure, and leaves out a line it cannot word correctly', () => {
  expect(figureKindText(en, 'window', 30)).toBe('Last 30 days only');
  expect(figureKindText(en, 'window', 1)).toBe('Last day only');
  // A window without its length, or a kind this build does not know, gets no line rather than a wrong one.
  expect(figureKindText(en, 'window', undefined)).toBeNull();
  expect(figureKindText(en, 'somethingNew', undefined)).toBeNull();
});

it('shows no facts at all for an API too old to send them', () => {
  const counts: NamedCount[] = [{ key: 'users', name: 'Users', count: 200, hint: null }];

  renderWithProvider(<DataKpiTiles counts={counts} />);

  expect(screen.queryByText('Current inventory')).not.toBeInTheDocument();
  expect(screen.queryByText(/Last refreshed/)).not.toBeInTheDocument();
});

it('explains only the kinds and dates the figures on screen carry', () => {
  const counts: NamedCount[] = [
    { key: 'users', name: 'Users', count: 200, hint: null, kind: 'inventory' },
    { key: 'webHits', name: 'Page views', count: 10, hint: null, kind: 'retainedActivity', earliestUtc: '2025-01-31T00:00:00Z' },
  ];

  renderWithProvider(<OverviewFigureHelp counts={counts} />);

  expect(screen.getByText('How to read these figures')).toBeInTheDocument();
  expect(screen.getByText(/^Current inventory: /)).toBeInTheDocument();
  expect(screen.getByText(/^All retained activity: /)).toBeInTheDocument();
  expect(screen.getByText(/^Earliest retained and Newest record are dates/)).toBeInTheDocument();
  // No figure here is windowed or carries a refresh time, so neither is explained.
  expect(screen.queryByText(/^Last N days only: /)).not.toBeInTheDocument();
  expect(screen.queryByText(/^Last refreshed is when/)).not.toBeInTheDocument();
});

it('renders no explainer when no figure carries any facts', () => {
  const { container } = renderWithProvider(
    <OverviewFigureHelp counts={[{ key: 'users', name: 'Users', count: 200, hint: null }]} />,
  );

  // The provider's own wrapper is all there is.
  expect(container.firstElementChild).toBeEmptyDOMElement();
  expect(screen.queryByRole('note')).not.toBeInTheDocument();
});
