import { expect, it } from 'vitest';
import { screen } from '@testing-library/react';
import { renderWithProvider } from '../test/renderWithProvider';
import { loadCatalog, setActiveLanguage } from '../i18n';
import PromptSentimentLegend, { coveragePercent } from './PromptSentimentLegend';

it('says how many of the period’s prompts the line stands for, and that the rest are left out', () => {
  renderWithProvider(<PromptSentimentLegend coverage={{ scored: 1234, total: 5678 }} />);

  expect(
    screen.getByText('Scored prompts: 1,234 of 5,678 in this period (22%). Prompts without a score are left out of the average.'),
  ).toBeInTheDocument();
  // The scale is explained with examples, and the reasons a prompt goes unscored are listed.
  expect(screen.getByText(/^“Summarise the Contoso Q3 plan” scores close to 0/)).toBeInTheDocument();
  expect(screen.getByText(/fewer than 3 words, by default/)).toBeInTheDocument();
  // A spent scoring budget leaves people's prompts unimported, in neither count, so it is not listed as a reason for no score.
  expect(screen.getByText(/those prompts are in neither count/).closest('li')).toBeNull();
});

it('writes the coverage and the explanation in Spanish', async () => {
  await loadCatalog('es');
  renderWithProvider(<PromptSentimentLegend coverage={{ scored: 12345, total: 56789 }} />, { language: 'es' });

  expect(await screen.findByText(/^Solicitudes puntuadas: 12\.345 de 56\.789 en este periodo \(22\s%\)\./)).toBeInTheDocument();
  expect(screen.getByText('Cómo interpretar este gráfico')).toBeInTheDocument();
});

it('opens the reasons when nothing in the period was scored, and states no coverage it was not sent', () => {
  const { container, unmount } = renderWithProvider(<PromptSentimentLegend coverage={{ scored: 0, total: 40 }} />);
  expect(container.querySelector('details')).toHaveAttribute('open');
  unmount();

  const older = renderWithProvider(<PromptSentimentLegend coverage={undefined} />);
  expect(screen.queryByText(/^Scored prompts:/)).not.toBeInTheDocument();
  expect(older.container.querySelector('details')).not.toHaveAttribute('open');
});

it('never rounds a few scored prompts down to 0%, or all but a few up to 100%', () => {
  setActiveLanguage('en');
  expect(coveragePercent(3, 1000)).toBe('0.3%');
  expect(coveragePercent(997, 1000)).toBe('99.7%');
  expect(coveragePercent(0, 40)).toBe('0%');
  expect(coveragePercent(40, 40)).toBe('100%');
  expect(coveragePercent(1, 3)).toBe('33%');
});
