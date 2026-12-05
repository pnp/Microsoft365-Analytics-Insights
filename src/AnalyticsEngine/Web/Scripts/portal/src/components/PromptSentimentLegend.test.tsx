import { expect, it } from 'vitest';
import { screen } from '@testing-library/react';
import { renderWithProvider } from '../test/renderWithProvider';
import { loadCatalog, setActiveLanguage } from '../i18n';
import PromptSentimentLegend, { coveragePercent } from './PromptSentimentLegend';

it('says how many of the period’s prompts the line stands for, and that the rest are left out', () => {
  renderWithProvider(<PromptSentimentLegend coverage={{ scored: 1234, total: 5678 }} />);

  expect(
    screen.getByText('Scored prompts: 1,234 of 5,678 imported prompts in this period (22%). Prompts without a score are left out of the average.'),
  ).toBeInTheDocument();
  // The scale is explained with examples, and the reasons a prompt goes unscored are listed.
  expect(screen.getByText(/^“Summarise the Contoso Q3 plan” scores close to 0/)).toBeInTheDocument();
  expect(screen.getByText(/fewer than 3 words, by default/)).toBeInTheDocument();
  // A spent scoring budget leaves people's prompts unimported, in neither count, so it is not listed as a reason for no score.
  expect(screen.getByText(/Their prompts are in neither count until that run imports them/).closest('li')).toBeNull();
});

it('writes the coverage and the explanation in Spanish', async () => {
  await loadCatalog('es');
  renderWithProvider(<PromptSentimentLegend coverage={{ scored: 12345, total: 56789 }} />, { language: 'es' });

  expect(await screen.findByText(/^Solicitudes puntuadas: 12\.345 de 56\.789 solicitudes importadas en este periodo \(22\s%\)\./)).toBeInTheDocument();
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

it('says less than 0.1% or more than 99.9% where one decimal would still round to 0.0% or 100.0%, in English and Spanish', async () => {
  setActiveLanguage('en');
  expect(coveragePercent(1, 10_000)).toBe('less than 0.1%');
  expect(coveragePercent(9_999, 10_000)).toBe('more than 99.9%');
  expect(coveragePercent(10, 10_000)).toBe('0.1%');
  expect(coveragePercent(9_990, 10_000)).toBe('99.9%');
  expect(coveragePercent(0, 10_000)).toBe('0%');
  expect(coveragePercent(10_000, 10_000)).toBe('100%');

  await loadCatalog('es');
  setActiveLanguage('es');
  try {
    expect(coveragePercent(1, 10_000)).toMatch(/^menos del 0,1\s%$/);
    expect(coveragePercent(9_999, 10_000)).toMatch(/^más del 99,9\s%$/);
    expect(coveragePercent(0, 10_000)).toMatch(/^0\s%$/);
    expect(coveragePercent(10_000, 10_000)).toMatch(/^100\s%$/);
  } finally {
    setActiveLanguage('en');
  }
});

it('writes the bound into the coverage sentence in both languages', async () => {
  const english = renderWithProvider(<PromptSentimentLegend coverage={{ scored: 1, total: 10_000 }} />);
  expect(
    screen.getByText('Scored prompts: 1 of 10,000 imported prompts in this period (less than 0.1%). Prompts without a score are left out of the average.'),
  ).toBeInTheDocument();
  english.unmount();

  await loadCatalog('es');
  renderWithProvider(<PromptSentimentLegend coverage={{ scored: 9_999, total: 10_000 }} />, { language: 'es' });
  expect(
    await screen.findByText(/^Solicitudes puntuadas: 9999 de 10\.000 solicitudes importadas en este periodo \(más del 99,9\s%\)\./),
  ).toBeInTheDocument();
});
