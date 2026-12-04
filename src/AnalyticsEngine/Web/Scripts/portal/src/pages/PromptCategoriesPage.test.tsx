import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { renderWithProvider } from '../test/renderWithProvider';
import { loadCatalog } from '../i18n';
import { fetchPromptCategoryAdmin, fetchPromptCategoryRuns, fetchPromptCategorySchedule, resetPromptCategories, savePromptCategories } from '../api/promptCategoriesApi';
import PromptCategoriesPage from './PromptCategoriesPage';

vi.mock('../api/promptCategoriesApi', () => ({
  fetchPromptCategoryAdmin: vi.fn(), fetchPromptCategoryRuns: vi.fn(), fetchPromptCategorySchedule: vi.fn(),
  resetPromptCategories: vi.fn(), savePromptCategories: vi.fn(),
  testPromptCategory: vi.fn(),
}));

const configuration = () => ({
  enabled: false, maxPromptsPerCycle: 1000, version: 'synthetic-version', revision: 'synthetic-revision-1',
  categories: [
    { id: 'analysis', name: 'Analysis', description: 'Analyse information, reason or compare options.', humanMode: null,
      nameKey: 'promptCategories.defaults.analysis.name', descriptionKey: 'promptCategories.defaults.analysis.description' },
    { id: 'other', name: 'Other', description: 'A goal that does not match another category.', humanMode: null },
  ],
});
beforeEach(() => {
  vi.clearAllMocks();
  vi.mocked(fetchPromptCategoryAdmin).mockResolvedValue({ configuration: configuration(), storageAvailable: true, backendConfigured: true });
  vi.mocked(fetchPromptCategoryRuns).mockResolvedValue([]);
  vi.mocked(fetchPromptCategorySchedule).mockResolvedValue({
    importEnabled: true, intervalHours: 24, cadenceBypassed: false, lastCompletedUtc: null, nextEligibleUtc: null,
  });
  vi.mocked(savePromptCategories).mockImplementation(async config => config);
  vi.mocked(resetPromptCategories).mockResolvedValue(configuration());
});

describe('prompt categorisation editor', () => {
  it('shows the test-drive only for a configured backend and blocks unsaved taxonomy changes', async () => {
    const user = userEvent.setup();
    renderWithProvider(<PromptCategoriesPage />);
    expect(await screen.findByLabelText('Test prompt')).toBeEnabled();
    const name = screen.getByLabelText('Category name, category 1');
    await user.type(name, ' updated');
    expect(screen.getByLabelText('Test prompt')).toBeDisabled();
    expect(screen.getByText(/Save or discard taxonomy changes before testing/)).toBeInTheDocument();
  });
  it('explains both modes and supervising examples on hover without assigning a default mode', async () => {
    const user = userEvent.setup();
    renderWithProvider(<PromptCategoriesPage />);
    const info = await screen.findByRole('img', { name: 'About directing and supervising, category 1' });
    await user.hover(info);
    const tooltip = await screen.findByRole('tooltip');
    expect(within(tooltip).getByText(/Directing: you specify the task/)).toBeInTheDocument();
    expect(within(tooltip).getByText(/Investigate these failures, implement a fix/)).toBeInTheDocument();
    expect(within(tooltip).getByText(/Research the options, compare them/)).toBeInTheDocument();
    expect(within(tooltip).getByText(/the AI does not detect this behaviour/)).toBeInTheDocument();
    expect(screen.getByLabelText('Optional human mode metadata, category 1')).toHaveValue('');
    expect(screen.getByRole('button', { name: 'Save taxonomy and opt-in' })).toBeDisabled();
    expect(savePromptCategories).not.toHaveBeenCalled();
  });

  it('makes the translated mode explanation available on keyboard focus', async () => {
    await loadCatalog('es');
    renderWithProvider(<PromptCategoriesPage />, { language: 'es' });
    const info = await screen.findByRole('img', { name: 'Acerca de la dirección y la supervisión, categoría 1' });
    expect(info).toHaveAttribute('tabindex', '0');
    act(() => info.focus());
    const tooltip = await screen.findByRole('tooltip');
    expect(info).toHaveFocus();
    expect(within(tooltip).getByText(/Dirección: usted define la tarea/)).toBeInTheDocument();
    expect(within(tooltip).getByText(/Investiga estos fallos/)).toBeInTheDocument();
    expect(within(tooltip).getByText(/la IA no detecta este comportamiento/)).toBeInTheDocument();
  }, 30000);

  it('renders directing and supervising preset categories in Spanish with their saved modes', async () => {
    await loadCatalog('es');
    const config = configuration();
    vi.mocked(fetchPromptCategoryAdmin).mockResolvedValue({
      configuration: {
        ...config,
        categories: [
          { ...config.categories[0], humanMode: 'directing' },
          { id: 'delegated-research', name: 'Delegated research',
            description: 'Delegate a multi-step investigation with autonomy to gather evidence, compare options and recommend a plan for human review.',
            humanMode: 'supervising', nameKey: 'promptCategories.defaults.delegated-research.name',
            descriptionKey: 'promptCategories.defaults.delegated-research.description' },
          { id: 'delegated-problem-solving', name: 'Delegated problem solving',
            description: 'Delegate diagnosing a problem, implementing and checking a solution, and returning results for human approval.',
            humanMode: 'supervising', nameKey: 'promptCategories.defaults.delegated-problem-solving.name',
            descriptionKey: 'promptCategories.defaults.delegated-problem-solving.description' },
          config.categories[1],
        ],
      }, storageAvailable: true, backendConfigured: true,
    });
    renderWithProvider(<PromptCategoriesPage />, { language: 'es' });
    expect(await screen.findByDisplayValue('Investigación delegada')).toBeInTheDocument();
    expect(screen.getByDisplayValue('Resolución de problemas delegada')).toBeInTheDocument();
    expect(screen.getByDisplayValue(/Delegar una investigación de varios pasos/)).toBeInTheDocument();
    expect(screen.getByLabelText('Metadatos opcionales del modo humano, categoría 1')).toHaveValue('directing');
    expect(screen.getByLabelText('Metadatos opcionales del modo humano, categoría 2')).toHaveValue('supervising');
    expect(screen.getByLabelText('Metadatos opcionales del modo humano, categoría 3')).toHaveValue('supervising');
    expect(screen.getByLabelText('Metadatos opcionales del modo humano, categoría 4')).toHaveValue('');
  }, 30000);

  it('starts disabled, explains the new data flow, and saves an explicit opt-in', async () => {
    const user = userEvent.setup();
    renderWithProvider(<PromptCategoriesPage />);
    const enabled = await screen.findByLabelText('Enable Foundry prompt categorisation');
    expect(enabled).not.toBeChecked();
    expect(screen.getByText(/Responses are never sent/)).toBeInTheDocument();
    await user.click(enabled);
    expect(screen.getByText(/Changes are not active until you save/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Save taxonomy and opt-in' }));
    await waitFor(() => expect(savePromptCategories).toHaveBeenCalledWith(expect.objectContaining({ enabled: true, revision: 'synthetic-revision-1' })));
    expect(await screen.findByText('Configuration saved.')).toBeInTheDocument();
    expect(fetchPromptCategorySchedule).toHaveBeenCalledTimes(2);
  });

  it('refuses to overwrite settings changed by someone else, keeps the edit on screen and reloads on request', async () => {
    const user = userEvent.setup();
    vi.mocked(savePromptCategories).mockRejectedValueOnce(
      Object.assign(new Error('x'), { name: 'PromptCategoryApiError', code: 'configurationChanged' }));
    renderWithProvider(<PromptCategoriesPage />);
    await user.click(await screen.findByLabelText('Enable Foundry prompt categorisation'));
    await user.click(screen.getByRole('button', { name: 'Save taxonomy and opt-in' }));
    expect(await screen.findByText(/were changed after this page loaded them, so nothing was saved/)).toBeInTheDocument();
    expect(screen.queryByText('Configuration saved.')).not.toBeInTheDocument();
    expect(screen.getByLabelText('Enable Foundry prompt categorisation')).toBeChecked();

    const current = { ...configuration(), maxPromptsPerCycle: 250, revision: 'synthetic-revision-2' };
    vi.mocked(fetchPromptCategoryAdmin).mockResolvedValue({ configuration: current, storageAvailable: true, backendConfigured: true });
    await user.click(screen.getByRole('button', { name: 'Reload' }));
    await waitFor(() => expect(screen.getByLabelText('Enable Foundry prompt categorisation')).not.toBeChecked());
    expect(screen.getByDisplayValue('250')).toBeInTheDocument();
    expect(screen.queryByText(/were changed after this page loaded them/)).not.toBeInTheDocument();
  });

  it('replaces a saved configuration it cannot read with a reset that names no revision', async () => {
    const user = userEvent.setup();
    vi.mocked(fetchPromptCategoryAdmin).mockRejectedValueOnce(
      Object.assign(new Error('x'), { name: 'PromptCategoryApiError', code: 'storedConfigurationInvalid' }));
    renderWithProvider(<PromptCategoriesPage />);
    await user.click(await screen.findByRole('button', { name: 'Reset and disable' }));
    await waitFor(() => expect(resetPromptCategories).toHaveBeenCalledWith(null));
    expect(await screen.findByLabelText('Enable Foundry prompt categorisation')).toBeInTheDocument();
  });

  it('does not let a memory fallback enable or save and resets to disabled defaults', async () => {
    vi.mocked(fetchPromptCategoryAdmin).mockResolvedValue({ configuration: configuration(), storageAvailable: false, backendConfigured: false });
    renderWithProvider(<PromptCategoriesPage />);
    expect(await screen.findByLabelText('Enable Foundry prompt categorisation')).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Save taxonomy and opt-in' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Reset defaults and disable' })).toBeDisabled();
    expect(screen.queryByLabelText('Test prompt')).not.toBeInTheDocument();
  });

  it('allows an existing opt-in to be disabled when backend settings are removed', async () => {
    const config = configuration();
    config.enabled = true;
    vi.mocked(fetchPromptCategoryAdmin).mockResolvedValue({ configuration: config, storageAvailable: true, backendConfigured: false });
    renderWithProvider(<PromptCategoriesPage />);
    const enabled = await screen.findByLabelText('Enable Foundry prompt categorisation');
    expect(enabled).toBeEnabled();
    expect(screen.getByDisplayValue('other')).toBeDisabled();
    expect(screen.getByDisplayValue('Other')).toBeDisabled();
    await userEvent.setup().click(enabled);
    expect(enabled).not.toBeChecked();
    expect(enabled).toBeDisabled();
    await userEvent.setup().click(screen.getByRole('button', { name: 'Save taxonomy and opt-in' }));
    await waitFor(() => expect(savePromptCategories).toHaveBeenCalledWith(expect.objectContaining({ enabled: false })));
  });

  it('blocks saving while a field is invalid, explains why, and a confirmed reset calls the server', async () => {
    const user = userEvent.setup();
    renderWithProvider(<PromptCategoriesPage />);
    const id = await screen.findByLabelText('Stable category id, category 1');
    await user.clear(id);
    await user.type(id, 'Bad Id');
    expect(screen.getByText(/lowercase letters, digits or hyphens/)).toBeInTheDocument();
    expect(screen.getByText('Fix the highlighted fields before saving.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Save taxonomy and opt-in' })).toBeDisabled();
    await user.clear(id);
    await user.type(id, 'other');
    expect(screen.getAllByText('Another category already uses this id.').length).toBeGreaterThan(0);
    await user.click(screen.getByRole('button', { name: 'Discard changes' }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save taxonomy and opt-in' })).toBeDisabled());
    await user.click(screen.getByRole('button', { name: 'Reset defaults and disable' }));
    expect(resetPromptCategories).not.toHaveBeenCalled();
    await user.click(await screen.findByText('Reset and disable', { selector: 'button, button *' }));
    await waitFor(() => expect(resetPromptCategories).toHaveBeenCalledTimes(1));
    expect(resetPromptCategories).toHaveBeenCalledWith('synthetic-revision-1');
  });

  it('shows a distinct storage error with retry instead of a generic message', async () => {
    const user = userEvent.setup();
    vi.mocked(fetchPromptCategoryAdmin).mockRejectedValueOnce(Object.assign(new Error('x'), { name: 'PromptCategoryApiError', code: 'storageTimeout' }));
    renderWithProvider(<PromptCategoriesPage />);
    expect(await screen.findByText(/did not answer in time/)).toBeInTheDocument();
    expect(screen.queryByText(/Check the category ids, names/)).not.toBeInTheDocument();
    await user.click(screen.getAllByRole('button', { name: 'Retry' })[0]);
    expect(await screen.findByLabelText('Enable Foundry prompt categorisation')).toBeInTheDocument();
  });

  it('translates preset names in Spanish and preserves custom customer category names', async () => {
    await loadCatalog('es');
    const config = configuration();
    config.categories.push({ id: 'contoso', name: 'Contoso Καλημέρα', description: 'Synthetic customer wording', humanMode: null });
    vi.mocked(fetchPromptCategoryAdmin).mockResolvedValue({ configuration: config, storageAvailable: true, backendConfigured: true });
    renderWithProvider(<PromptCategoriesPage />, { language: 'es' });
    expect(await screen.findByDisplayValue('Análisis')).toBeInTheDocument();
    expect(screen.getByDisplayValue('Contoso Καλημέρα')).toBeInTheDocument();
    expect(screen.getByText(/Nunca se envían respuestas/)).toBeInTheDocument();
  }, 30000);
});
