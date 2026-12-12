import { beforeEach, describe, expect, it, vi } from 'vitest';
import { screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { renderWithProvider } from '../test/renderWithProvider';
import { ALL_GRANTED_PORTAL_ACCESS, type PortalAccessValue } from '../access';
import { LanguageSwitcher, loadCatalog } from '../i18n';
import CopilotConversationsPage from './CopilotConversationsPage';
import {
  fetchConversationStatus,
  readConversations,
  type ConversationCoverage,
  type ConversationReadResult,
  type ConversationStatus,
} from '../api/conversationContentApi';

vi.mock('../api/conversationContentApi', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/conversationContentApi')>()),
  fetchConversationStatus: vi.fn(),
  readConversations: vi.fn(),
}));

vi.setConfig({ testTimeout: 30000 });

/** A reader who holds the conversation-content app role, which a blanket grant never includes. */
const CONTENT_READER: PortalAccessValue = { ...ALL_GRANTED_PORTAL_ACCESS, conversationContent: true };

const READY: ConversationStatus = {
  entitled: true,
  namesVisible: false,
  installed: true,
  ready: true,
  policy: {
    fullCapture: true,
    fullCaptureSinceUtc: '2026-11-02T08:00:00',
    summaries: true,
    summariesSinceUtc: '2026-11-03T08:00:00',
    retentionDays: 30,
    retainedFromUtc: '2026-11-05T00:00:00',
    lastImportUtc: '2026-12-04T06:00:00',
  },
};

function page(overrides: Partial<ConversationReadResult> = {}): ConversationReadResult {
  return {
    auditId: 41,
    namesVisible: false,
    resultState: 'content',
    coverage: { text: 'partial', summaries: 'partial', reasons: ['beforeFullCapture'] },
    moreAvailable: false,
    nextCursor: null,
    messages: [
      {
        interactionId: 7,
        createdUtc: '2026-12-01T09:30:00',
        conversationId: 3,
        personKey: 'k9',
        kind: 'prompt',
        originalFormat: 'text',
        charCount: 38,
        text: 'Summarise the <b>Contoso</b> launch plan',
        summary: null,
      },
      {
        interactionId: 8,
        createdUtc: '2026-12-01T09:30:05',
        conversationId: 3,
        personKey: 'k9',
        kind: 'response',
        originalFormat: 'envelope',
        charCount: 120,
        text: 'The Contoso launch is planned for spring.',
        summary: { outcome: 'summary', text: 'Launch timing for Contoso.' },
      },
      {
        interactionId: 9,
        createdUtc: '2026-12-01T09:31:00',
        conversationId: 3,
        personKey: 'k9',
        kind: 'response',
        originalFormat: null,
        charCount: null,
        text: null,
        summary: { outcome: 'refused', text: null },
      },
    ],
    ...overrides,
  };
}

describe('Copilot conversations page', () => {
  beforeEach(() => {
    vi.mocked(fetchConversationStatus).mockReset();
    vi.mocked(readConversations).mockReset();
  });

  it('tells a reader without the role which app role they need, and offers no search', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue({ entitled: false });
    renderWithProvider(<CopilotConversationsPage />);

    expect(await screen.findByText(/Portal\.ConversationContent app role/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Show conversations' })).toBeNull();
    expect(readConversations).not.toHaveBeenCalled();
  });

  it('reads with a reason, shows text as text, and never names people without See PII', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(readConversations).mockResolvedValue(page());
    const user = userEvent.setup();
    const { container } = renderWithProvider(<CopilotConversationsPage />, { access: CONTENT_READER });

    const submit = await screen.findByRole('button', { name: 'Show conversations' });
    expect(screen.queryByLabelText('Person (user principal name)')).toBeNull();
    expect(screen.getByText(/needs the See PII permission/)).toBeTruthy();
    expect(submit.hasAttribute('disabled')).toBe(true);

    await user.selectOptions(screen.getByRole('combobox'), 'investigation');
    await user.type(screen.getByLabelText(/Case reference/), 'CASE-0001');
    await user.click(submit);

    await waitFor(() => expect(readConversations).toHaveBeenCalledTimes(1));
    const request = vi.mocked(readConversations).mock.calls[0][0];
    expect(request).toMatchObject({ reason: 'investigation', caseReference: 'CASE-0001' });
    expect(request.from).toMatch(/^\d{4}-\d{2}-\d{2}$/);
    expect(request.to).toMatch(/^\d{4}-\d{2}-\d{2}$/);
    expect(request).not.toHaveProperty('userPrincipalName');

    expect(await screen.findByText('Summarise the <b>Contoso</b> launch plan')).toBeTruthy();
    expect(container.querySelector('b')).toBeNull();
    expect(screen.getAllByText('Person k9')).toHaveLength(3);
    expect(screen.getByText('Launch timing for Contoso.')).toBeTruthy();
    expect(screen.getByText('Shown as plain text: the original was formatted.')).toBeTruthy();
    expect(screen.getByText('The full text of this message is not kept.')).toBeTruthy();
    expect(screen.getByText(/summarising model refused this response/)).toBeTruthy();
    expect(screen.getByText(/before full prompts and responses were last switched on, so text from then may be missing/)).toBeTruthy();
    expect(screen.getByText('Access audit reference: 41')).toBeTruthy();
  });

  it('says content is unavailable rather than that nobody used Copilot', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(readConversations).mockResolvedValue(
      page({ resultState: 'unavailable', messages: [], coverage: { text: 'notCovered', summaries: 'notCovered', reasons: ['expired'] } }),
    );
    const user = userEvent.setup();
    renderWithProvider(<CopilotConversationsPage />, { access: CONTENT_READER });

    await user.selectOptions(await screen.findByRole('combobox'), 'compliance');
    await user.click(screen.getByRole('button', { name: 'Show conversations' }));

    expect(await screen.findByText(/That does not mean nobody used Copilot/)).toBeTruthy();
    expect(screen.queryByText(/No Copilot conversations were found/)).toBeNull();
    expect(
      screen.getByText('Content from part of this period is no longer available, because of the retention period or an earlier deletion.'),
    ).toBeTruthy();
  });

  // The reason has more than one cause (the retention period, or an earlier deletion), so neither language names one.
  it('words an expired period without naming a single cause, in Spanish too', async () => {
    await loadCatalog('es');
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(readConversations).mockResolvedValue(
      page({ resultState: 'unavailable', messages: [], coverage: { text: 'notCovered', summaries: 'notCovered', reasons: ['expired'] } }),
    );
    const user = userEvent.setup();
    renderWithProvider(<CopilotConversationsPage />, { language: 'es', access: CONTENT_READER });

    await user.selectOptions(await screen.findByRole('combobox'), 'compliance');
    await user.click(screen.getByRole('button', { name: 'Mostrar conversaciones' }));

    expect(
      await screen.findByText(
        'El contenido de parte de este período ya no está disponible, por el período de retención o por una eliminación anterior.',
      ),
    ).toBeTruthy();
  });

  it('with no import that read everyone, says so, and a covered person search shows its own result without contradicting it', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue({
      ...READY,
      namesVisible: true,
      policy: { ...READY.policy!, lastImportUtc: null },
    });
    vi.mocked(readConversations).mockResolvedValue(
      page({ resultState: 'noActivity', messages: [], coverage: { text: 'covered', summaries: 'covered', reasons: [] } }),
    );
    const user = userEvent.setup();
    renderWithProvider(<CopilotConversationsPage />, { access: CONTENT_READER });

    expect(
      await screen.findByText(
        'No import has read everyone in scope yet, so a search across everyone never shows a period as having no activity. A search for one person can, for the dates that person was read.',
      ),
    ).toBeTruthy();
    expect(screen.queryByText(/The latest import that read everyone in scope/)).toBeNull();

    await user.type(screen.getByLabelText('Person (user principal name)'), 'megan@contoso.com');
    await user.selectOptions(screen.getByRole('combobox'), 'userRequest');
    await user.click(screen.getByRole('button', { name: 'Show conversations' }));

    expect(
      await screen.findByText(
        'No Copilot conversations were found for this person in this period, and the stored content covers the whole period for them.',
      ),
    ).toBeTruthy();
    expect(screen.queryByText(/for everyone the importer reads/)).toBeNull();
    expect(screen.queryByText('How complete these results are')).toBeNull();
    expect(vi.mocked(readConversations).mock.calls[0][0].userPrincipalName).toBe('megan@contoso.com');
  });

  it('fetches the next page with the original search and its cursor', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue({ ...READY, namesVisible: true });
    vi.mocked(readConversations)
      .mockResolvedValueOnce(page({ moreAvailable: true, nextCursor: 'cursor-1', messages: page().messages.slice(0, 1) }))
      .mockResolvedValueOnce(page({ auditId: 42, messages: page().messages.slice(1, 2) }));
    const user = userEvent.setup();
    renderWithProvider(<CopilotConversationsPage />, { access: CONTENT_READER });

    await user.type(await screen.findByLabelText('Person (user principal name)'), 'megan@contoso.com');
    await user.selectOptions(screen.getByRole('combobox'), 'userRequest');
    await user.click(screen.getByRole('button', { name: 'Show conversations' }));
    await user.click(await screen.findByRole('button', { name: 'Load more' }));

    await waitFor(() => expect(readConversations).toHaveBeenCalledTimes(2));
    const [first, second] = vi.mocked(readConversations).mock.calls.map((call) => call[0]);
    expect(first.userPrincipalName).toBe('megan@contoso.com');
    expect(second).toEqual({ ...first, cursor: 'cursor-1' });
    expect(await screen.findByText('Access audit reference: 41 and 42')).toBeTruthy();
    expect(screen.getByText('2 messages shown.')).toBeTruthy();
  });

  // Expiry or a purge can empty a page that still had keys, so an empty result says nothing until the read ends.
  it('shows no result banner beside Load more while nothing has loaded, and the period result once the read ends', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    const covered: ConversationCoverage = { text: 'covered', summaries: 'covered', reasons: [] };
    vi.mocked(readConversations)
      .mockResolvedValueOnce(page({ resultState: 'unavailable', coverage: covered, moreAvailable: true, nextCursor: 'cursor-1', messages: [] }))
      .mockResolvedValueOnce(page({ auditId: 42, resultState: 'unavailable', coverage: covered, messages: [] }));
    const user = userEvent.setup();
    renderWithProvider(<CopilotConversationsPage />, { access: CONTENT_READER });

    await user.selectOptions(await screen.findByRole('combobox'), 'compliance');
    await user.click(screen.getByRole('button', { name: 'Show conversations' }));

    const loadMore = await screen.findByRole('button', { name: 'Load more' });
    expect(screen.queryByText(/No Copilot conversations were found/)).toBeNull();
    expect(screen.queryByText(/That does not mean nobody used Copilot/)).toBeNull();

    await user.click(loadMore);
    expect(await screen.findByText(/That does not mean nobody used Copilot/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();
    expect(screen.queryByText(/No Copilot conversations were found/)).toBeNull();
  });

  // Last in this file: it switches the portal to Spanish.
  it('drops a failed status check once a later one succeeds, as after a language change', async () => {
    await loadCatalog('es');
    vi.mocked(fetchConversationStatus).mockRejectedValueOnce(new Error('offline')).mockResolvedValue(READY);
    const user = userEvent.setup();
    renderWithProvider(
      <>
        <LanguageSwitcher />
        <CopilotConversationsPage />
      </>,
      { access: CONTENT_READER },
    );

    expect(await screen.findByText("Couldn't reach the portal's server. Check your connection and try again.")).toBeTruthy();

    await user.click(screen.getByRole('button', { name: /Language: English/ }));
    await user.click(await screen.findByRole('menuitemradio', { name: 'Espa\u00f1ol' }, { timeout: 5000 }));

    expect(await screen.findByRole('button', { name: 'Mostrar conversaciones' }, { timeout: 5000 })).toBeTruthy();
    expect(screen.queryByText(/Couldn't reach the portal's server/)).toBeNull();
    expect(screen.queryByText(/No se pudo contactar con el servidor del portal/)).toBeNull();
    expect(vi.mocked(fetchConversationStatus).mock.calls.length).toBeGreaterThanOrEqual(2);
  });
});
