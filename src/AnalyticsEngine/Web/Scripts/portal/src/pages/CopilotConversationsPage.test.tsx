import { useEffect, type ReactElement } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { HashRouter, useLocation, type Location } from 'react-router-dom';
import { renderWithProvider, type PortalRenderOptions } from '../test/renderWithProvider';
import { ALL_GRANTED_PORTAL_ACCESS, type PortalAccessValue } from '../access';
import { LanguageSwitcher, loadCatalog } from '../i18n';
import CopilotConversationsPage from './CopilotConversationsPage';
import {
  ConversationContentError,
  fetchConversationStatus,
  listConversationThreads,
  readConversationThread,
  type ConversationCoverage,
  type ConversationMatch,
  type ConversationStatus,
  type ConversationThread,
  type ConversationThreadMessage,
  type ConversationThreadResult,
  type ConversationThreadsResult,
} from '../api/conversationContentApi';

vi.mock('../api/conversationContentApi', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/conversationContentApi')>()),
  fetchConversationStatus: vi.fn(),
  listConversationThreads: vi.fn(),
  readConversationThread: vi.fn(),
}));

vi.setConfig({ testTimeout: 30000 });

/** A reader with Conversation content, which `ALL_GRANTED_PORTAL_ACCESS` leaves out. */
const CONTENT_READER: PortalAccessValue = { ...ALL_GRANTED_PORTAL_ACCESS, conversationContent: true };

const READY: ConversationStatus = {
  entitled: true,
  namesVisible: false,
  installed: true,
  ready: true,
  apps: ['IPM.SkypeTeams.Message.Copilot.Word', 'IPM.SkypeTeams.Message.Copilot.Teams'],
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

const COVERED: ConversationCoverage = { text: 'covered', summaries: 'covered', reasons: [] };
const EXPIRED: ConversationCoverage = { text: 'notCovered', summaries: 'notCovered', reasons: ['expired'] };

function thread(conversationId: number, overrides: Partial<ConversationThread> = {}): ConversationThread {
  return {
    conversationId,
    personKey: 'k9',
    app: 'IPM.SkypeTeams.Message.Copilot.Word',
    startedUtc: '2026-12-01T09:30:00',
    firstKeptUtc: '2026-12-01T09:30:00',
    lastKeptUtc: '2026-12-01T09:40:00',
    messageCount: 5,
    promptCount: 2,
    earlierNotKept: false,
    opening: { interactionId: String(conversationId * 100), kind: 'prompt', text: `Opening prompt ${conversationId}`, clipped: false, summary: null },
    ...overrides,
  };
}

function threadsPage(overrides: Partial<ConversationThreadsResult> = {}): ConversationThreadsResult {
  return {
    auditId: 41,
    namesVisible: false,
    searched: false,
    resultState: 'content',
    coverage: COVERED,
    moreAvailable: false,
    nextCursor: null,
    scanned: 1000,
    threads: [thread(3)],
    ...overrides,
  };
}

function message(
  interactionId: number,
  turn: number | null,
  kind: 'prompt' | 'response',
  text: string | null,
  overrides: Partial<ConversationThreadMessage> = {},
): ConversationThreadMessage {
  return {
    interactionId: String(interactionId),
    createdUtc: `2026-12-01T09:${String(interactionId % 60).padStart(2, '0')}:00`,
    kind,
    turn,
    originalFormat: 'text',
    charCount: text?.length ?? null,
    text,
    summary: null,
    ...overrides,
  };
}

function threadPage(overrides: Partial<ConversationThreadResult> = {}): ConversationThreadResult {
  return {
    auditId: 51,
    namesVisible: false,
    conversationId: 3,
    personKey: 'k9',
    app: 'IPM.SkypeTeams.Message.Copilot.Word',
    startedUtc: '2026-12-01T09:00:00',
    earlierNotKept: false,
    moreAvailable: false,
    nextCursor: null,
    messages: [],
    ...overrides,
  };
}

/** Fills in the form - the keyword when given - and runs the search. */
async function runSearch(user: ReturnType<typeof userEvent.setup>, options: { keyword?: string; app?: string } = {}) {
  await screen.findByRole('button', { name: 'Show conversations' });
  if (options.keyword) await user.type(await screen.findByLabelText('Keyword or phrase (optional)'), options.keyword);
  if (options.app) await user.selectOptions(screen.getByLabelText('App'), options.app);
  await user.click(screen.getByRole('button', { name: 'Show conversations' }));
}

/** Every location the router has shown since the page was rendered, oldest first. */
let shown: Location[] = [];
const latest = () => shown[shown.length - 1];

function LocationLog() {
  const location = useLocation();
  useEffect(() => {
    shown.push(location);
  }, [location]);
  return null;
}

/**
 * Renders the page under HashRouter, the router main.tsx uses, over jsdom's real history, so a test can press the
 * browser's own Back and Forward buttons. The current entry is replaced rather than pushed, so Back in one test cannot
 * walk into another's; `onCurrentEntry` loads the page on whatever entry is current instead, as a refresh would.
 */
function renderPage(
  options: PortalRenderOptions & { onCurrentEntry?: boolean } = {},
  ui: ReactElement = <CopilotConversationsPage />,
) {
  const { onCurrentEntry, ...renderOptions } = options;
  if (!onCurrentEntry) window.history.replaceState(null, '', '#/insights/copilot-conversations');
  shown = [];
  return renderWithProvider(
    <HashRouter>
      <LocationLog />
      {ui}
    </HashRouter>,
    renderOptions,
  );
}

/** The browser's Back or Forward button. jsdom moves through history in a later task, so this waits for it to land. */
async function press(button: 'back' | 'forward') {
  await act(async () => {
    const moved = new Promise<void>((resolve) => window.addEventListener('popstate', () => resolve(), { once: true }));
    window.history[button]();
    await moved;
  });
}

describe('Copilot conversations page', () => {
  beforeEach(() => {
    vi.mocked(fetchConversationStatus).mockReset();
    vi.mocked(listConversationThreads).mockReset();
    vi.mocked(readConversationThread).mockReset();
    Element.prototype.scrollIntoView = vi.fn();
  });

  it('explains a mixed-app result, previews the Outlook match and keeps other apps and dates as unmarked context', async () => {
    const outlook = 'IPM.SkypeTeams.Message.Copilot.Outlook';
    vi.mocked(fetchConversationStatus).mockResolvedValue({ ...READY, apps: ['bizchat', outlook] });
    const match: ConversationMatch = {
      interactionId: '350', app: outlook, createdUtc: '2026-12-01T09:50:00Z', kind: 'response', turn: 2,
      foundIn: 'message', before: '', text: '', after: 'The Contoso Outlook reply is ready', clippedStart: false, clippedEnd: false,
    };
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage({
      threads: [thread(3, { app: 'bizchat', apps: ['bizchat', outlook], matchedApp: outlook, match })],
    }));
    vi.mocked(readConversationThread).mockResolvedValue(threadPage({
      messages: [
        message(300, 1, 'prompt', 'Earlier Outlook context', { app: outlook, createdUtc: '2026-11-30T09:00:00Z' }),
        message(301, 1, 'response', 'Copilot Chat context', { app: 'bizchat' }),
        message(349, 2, 'prompt', 'Draft the Outlook reply', { app: outlook }),
        message(350, 2, 'response', match.after, { app: outlook, createdUtc: match.createdUtc }),
      ],
    }));
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });
    await screen.findByRole('button', { name: 'Show conversations' });
    expect(screen.getByRole('option', { name: 'Microsoft 365 Copilot Chat' })).toBeTruthy();
    fireEvent.change(screen.getByLabelText('From'), { target: { value: '2026-12-01' } });
    fireEvent.change(screen.getByLabelText('To'), { target: { value: '2026-12-01' } });
    await runSearch(user, { app: outlook });

    expect(await screen.findByText('Conversations containing Outlook messages')).toBeTruthy();
    expect(screen.getByText('Outlook — matched')).toBeTruthy();
    expect(screen.getByText('Also contains Microsoft 365 Copilot Chat')).toBeTruthy();
    expect(screen.queryByText('Opening prompt 3')).toBeNull();
    expect(screen.queryByText(/could not be highlighted/)).toBeNull();
    await user.click(screen.getByRole('button', { name: match.after }));

    const matched = await screen.findByText(match.after);
    await waitFor(() => expect(document.activeElement).toBe(matched.closest('article')));
    expect(screen.getAllByText('Search match')).toHaveLength(2);
    expect(within(screen.getByText('Earlier Outlook context').closest('article')!).queryByText('Search match')).toBeNull();
    expect(within(screen.getByText('Copilot Chat context').closest('article')!).queryByText('Search match')).toBeNull();
    expect(within(matched.closest('article')!).getByText('Outlook')).toBeTruthy();
    expect(screen.getByText(/Showing the whole retained conversation/)).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Jump to matching message' }));
    expect(document.activeElement).toBe(matched.closest('article'));
    expect(readConversationThread).toHaveBeenCalledTimes(1);
    await user.click(screen.getByRole('button', { name: 'Back to results' }));
    expect(await screen.findByText('Outlook — matched')).toBeTruthy();
    expect(listConversationThreads).toHaveBeenCalledTimes(1);
  });

  it.each([false, true])('lets the reader open a conversation whose retained message is too long to preview (app filter: %s)', async (appFiltered) => {
    const outlook = 'IPM.SkypeTeams.Message.Copilot.Outlook';
    const omitted = { interactionId: '300', kind: 'prompt' as const, text: null, clipped: true, summary: null };
    const match: ConversationMatch = {
      interactionId: '400', app: outlook, createdUtc: '2026-12-01T09:50:00Z', kind: 'response', turn: 1,
      foundIn: 'message', before: '', text: '', after: '', clippedStart: false, clippedEnd: true,
    };
    vi.mocked(fetchConversationStatus).mockResolvedValue({ ...READY, apps: [outlook] });
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage({
      threads: [thread(3, appFiltered ? { matchedApp: outlook, match } : { opening: omitted })],
    }));
    vi.mocked(readConversationThread).mockResolvedValue(threadPage({
      messages: [message(appFiltered ? 400 : 300, 1, appFiltered ? 'response' : 'prompt', 'The retained Contoso message', { app: outlook })],
    }));

    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });
    await runSearch(user, { app: appFiltered ? outlook : undefined });

    const card = await screen.findByRole('button', { name: /too long to preview.*open the conversation/i });
    expect(screen.queryByText(/text.*not kept/i)).toBeNull();
    await user.click(card);
    expect(await screen.findByText('The retained Contoso message')).toBeTruthy();
    expect(readConversationThread).toHaveBeenCalledWith({ conversationId: 3 }, expect.any(AbortSignal));
  });

  it('requires both the selected app and keyword before marking additional loaded messages', async () => {
    const outlook = 'IPM.SkypeTeams.Message.Copilot.Outlook';
    vi.mocked(fetchConversationStatus).mockResolvedValue({ ...READY, apps: [outlook] });
    const match: ConversationMatch = {
      interactionId: '350', app: outlook, createdUtc: '2026-12-01T09:50:00Z', kind: 'response', turn: 2,
      foundIn: 'message', before: 'The ', text: 'budget', after: ' reply', clippedStart: false, clippedEnd: false,
    };
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage({
      searched: true, threads: [thread(3, { apps: ['bizchat', outlook], matchedApp: outlook, match })],
    }));
    vi.mocked(readConversationThread).mockResolvedValue(threadPage({
      messages: [
        message(301, 1, 'prompt', 'Budget in Copilot Chat', { app: 'bizchat' }),
        message(302, 1, 'response', 'An unrelated Outlook reply', { app: outlook }),
        message(350, 2, 'response', 'The budget reply', { app: outlook, createdUtc: match.createdUtc }),
      ],
    }));
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });
    await screen.findByRole('button', { name: 'Show conversations' });
    fireEvent.change(screen.getByLabelText('From'), { target: { value: '2026-12-01' } });
    fireEvent.change(screen.getByLabelText('To'), { target: { value: '2026-12-01' } });
    await runSearch(user, { app: outlook, keyword: 'budget' });
    await user.click(await screen.findByRole('button', { name: 'The budget reply' }));
    await screen.findByText('An unrelated Outlook reply');
    expect(screen.getAllByText('Search match')).toHaveLength(1);
    expect(vi.mocked(listConversationThreads).mock.calls[0][0]).toMatchObject({ app: outlook, search: 'budget' });
  });

  it('tells a reader without the role which app role they need, and offers no search', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue({ entitled: false });
    renderPage();

    expect(await screen.findByText(/Portal\.ConversationContent app role/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Show conversations' })).toBeNull();
    expect(listConversationThreads).not.toHaveBeenCalled();
  });

  it('lists conversations by their opening prompt and app, as text, and folds the form away until the search is changed', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(
      threadsPage({
        coverage: { text: 'partial', summaries: 'partial', reasons: ['beforeFullCapture'] },
        threads: [
          thread(3, { opening: { interactionId: '7', kind: 'prompt', text: 'Summarise the <b>Contoso</b> launch plan', clipped: true, summary: null } }),
          thread(4, { app: null, earlierNotKept: true, opening: { interactionId: '9', kind: 'response', text: null, clipped: false, summary: 'Launch timing for Contoso.' } }),
        ],
      }),
    );
    const user = userEvent.setup();
    const { container } = renderPage({ access: CONTENT_READER });

    await screen.findByRole('button', { name: 'Show conversations' });
    expect(screen.queryByLabelText(/Reason/)).toBeNull();
    expect(screen.queryByLabelText(/Case reference/)).toBeNull();
    fireEvent.change(screen.getByLabelText('From'), { target: { value: '2024-01-01' } });
    await runSearch(user, { app: 'IPM.SkypeTeams.Message.Copilot.Word' });

    await waitFor(() => expect(listConversationThreads).toHaveBeenCalledTimes(1));
    const request = vi.mocked(listConversationThreads).mock.calls[0][0];
    expect(request).toMatchObject({ from: '2024-01-01', app: 'IPM.SkypeTeams.Message.Copilot.Word' });
    expect(request).not.toHaveProperty('reason');
    expect(request).not.toHaveProperty('caseReference');
    expect(request).not.toHaveProperty('search');
    expect(request).not.toHaveProperty('userPrincipalName');

    const opened = await screen.findByRole('button', { name: /Summarise the <b>Contoso<\/b> launch plan/ });
    expect(opened.textContent).toBe('Started withSummarise the <b>Contoso</b> launch plan…');
    expect(container.querySelector('b')).toBeNull();
    expect(screen.getAllByText('Word').length).toBeGreaterThan(0);
    expect(screen.getAllByText('Person k9')).toHaveLength(2);
    expect(screen.getByText('App not recorded')).toBeTruthy();
    expect(screen.getByRole('button', { name: /Summary of the earliest response still kept, written by a model/ })).toBeTruthy();
    expect(screen.getByText('Earlier messages are no longer kept.')).toBeTruthy();
    expect(screen.getByText('2 conversations shown, newest activity first.')).toBeTruthy();
    expect(screen.getByText(/before full prompts and responses were last switched on/)).toBeTruthy();
    expect(screen.queryByText(/Access audit reference/)).toBeNull();

    // The search is summed up in one line; the form is gone until the reader asks for it.
    const summary = screen.getByRole('region', { name: 'Current search' });
    expect(within(summary).getByText('Conversations containing Word messages')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Show conversations' })).toBeNull();

    await user.click(within(summary).getByRole('button', { name: 'Change search' }));
    const keyword = await screen.findByLabelText('Keyword or phrase (optional)');
    await waitFor(() => expect(document.activeElement).toBe(keyword));
    expect((screen.getByLabelText('App') as HTMLSelectElement).value).toBe('IPM.SkypeTeams.Message.Copilot.Word');
    expect((screen.getByLabelText('From') as HTMLInputElement).value).toBe('2024-01-01');

    await user.click(screen.getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Change search' })));
    expect(screen.getByText('2 conversations shown, newest activity first.')).toBeTruthy();
    expect(listConversationThreads).toHaveBeenCalledTimes(1);
  });

  it('shows where a search found its words, even in a later turn, with the words marked', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(
      threadsPage({
        searched: true,
        threads: [
          thread(3, {
            match: {
              interactionId: '309',
              createdUtc: '2026-12-01T09:39:00',
              kind: 'response',
              turn: 3,
              foundIn: 'summary',
              before: 'the Contoso ',
              text: 'Launch Plan',
              after: ' is ready',
              clippedStart: true,
              clippedEnd: true,
            },
          }),
          thread(4, {
            match: {
              interactionId: '401',
              createdUtc: '2026-12-01T09:01:00',
              kind: 'prompt',
              turn: 1,
              foundIn: 'message',
              before: '',
              text: '',
              after: 'Start of a message the server could not place the words in',
              clippedStart: false,
              clippedEnd: false,
            },
          }),
        ],
      }),
    );
    const user = userEvent.setup();
    const { container } = renderPage({ access: CONTENT_READER });

    await runSearch(user, { keyword: '  launch   plan ' });

    await waitFor(() => expect(listConversationThreads).toHaveBeenCalledTimes(1));
    expect(vi.mocked(listConversationThreads).mock.calls[0][0].search).toBe('launch plan');
    expect(await screen.findByText('Found in turn 3')).toBeTruthy();
    expect(screen.getByText('Response summary')).toBeTruthy();
    const mark = container.querySelector('mark');
    expect(mark?.textContent).toBe('Launch Plan');
    expect(mark?.parentElement?.textContent).toBe('…the Contoso Launch Plan is ready…');
    expect(screen.getByText('Found in turn 1')).toBeTruthy();
    expect(screen.getByText('This message holds the words, but they could not be highlighted. It starts:')).toBeTruthy();
    expect(container.querySelectorAll('mark')).toHaveLength(1);
    expect(within(screen.getByRole('region', { name: 'Current search' })).getByText('\u201Claunch plan\u201D')).toBeTruthy();
  });

  it('keeps searching by itself through empty pages at most five times, then lets the reader carry on', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    const empty = (page: number, more = true) =>
      threadsPage({
        auditId: 40 + page,
        searched: true,
        resultState: 'unavailable',
        threads: [],
        moreAvailable: more,
        nextCursor: more ? `cursor-${page}` : null,
      });
    let release!: (page: ConversationThreadsResult) => void;
    vi.mocked(listConversationThreads)
      .mockResolvedValueOnce(empty(1))
      .mockImplementationOnce(() => new Promise((resolve) => (release = resolve)))
      .mockResolvedValueOnce(empty(3))
      .mockResolvedValueOnce(empty(4))
      .mockResolvedValueOnce(empty(5))
      .mockResolvedValueOnce(empty(6))
      .mockResolvedValueOnce(empty(7, false));
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    await runSearch(user, { keyword: 'budget' });

    expect(await screen.findByText('Looked through 1,000 messages so far...')).toBeTruthy();
    release(empty(2));

    const keepSearching = await screen.findByRole('button', { name: 'Keep searching' });
    expect(listConversationThreads).toHaveBeenCalledTimes(6);
    expect(
      screen.getByText('Looked through 6,000 messages and found no conversation yet. Part of this period is still to be searched.'),
    ).toBeTruthy();
    const cursors = vi.mocked(listConversationThreads).mock.calls.map((call) => call[0].cursor);
    expect(cursors).toEqual([undefined, 'cursor-1', 'cursor-2', 'cursor-3', 'cursor-4', 'cursor-5']);
    expect(screen.queryByText(/No matches were found/)).toBeNull();

    await user.click(keepSearching);
    expect(await screen.findByText('No matches were found for \u201Cbudget\u201D. Search can miss words in conversations that are kept.')).toBeTruthy();
    expect(listConversationThreads).toHaveBeenCalledTimes(7);
    expect(vi.mocked(listConversationThreads).mock.calls[6][0]).toMatchObject({ search: 'budget', cursor: 'cursor-6' });
    expect(screen.queryByRole('button', { name: 'Keep searching' })).toBeNull();
    expect(screen.queryByText(/Access audit reference/)).toBeNull();
  });

  it('does not claim absence even when an older server reports no matches and complete retention', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(
      threadsPage({ threads: [], searched: true, coverage: COVERED, resultState: 'noMatches' }),
    );
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    await runSearch(user, { keyword: 'quarterly forecast' });

    expect(await screen.findByText('No matches were found for \u201Cquarterly forecast\u201D. Search can miss words in conversations that are kept.')).toBeTruthy();
  });

  it('explains that a keyword search can miss retained text when an app filter is selected', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(
      threadsPage({ threads: [], searched: true, coverage: COVERED, resultState: 'unavailable' }),
    );
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    await runSearch(user, { keyword: 'budget', app: 'IPM.SkypeTeams.Message.Copilot.Word' });

    expect(await screen.findByText('No matches were found for \u201Cbudget\u201D in Word. Search can miss words in conversations that are kept.')).toBeTruthy();
  });

  it('loads more conversations on request and shows a thread that comes back on a later page only once', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue({ ...READY, namesVisible: true });
    vi.mocked(listConversationThreads)
      .mockResolvedValueOnce(threadsPage({ threads: [thread(1), thread(2)], moreAvailable: true, nextCursor: 'cursor-1' }))
      .mockResolvedValueOnce(
        threadsPage({
          auditId: 42,
          threads: [thread(2, { opening: { interactionId: '1', kind: 'prompt', text: 'Repeated thread', clipped: false, summary: null } }), thread(5)],
        }),
      );
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    await user.type(await screen.findByLabelText('Person (user principal name)'), 'megan@contoso.com');
    await runSearch(user, { app: 'IPM.SkypeTeams.Message.Copilot.Teams' });
    await user.click(await screen.findByRole('button', { name: 'Load more conversations' }));

    await waitFor(() => expect(listConversationThreads).toHaveBeenCalledTimes(2));
    const [first, second] = vi.mocked(listConversationThreads).mock.calls.map((call) => call[0]);
    expect(first.userPrincipalName).toBe('megan@contoso.com');
    expect(first.app).toBe('IPM.SkypeTeams.Message.Copilot.Teams');
    expect(second).toEqual({ ...first, cursor: 'cursor-1' });
    expect(await screen.findByText('3 conversations shown, newest activity first.')).toBeTruthy();
    expect(screen.getAllByRole('button', { name: /Opening prompt 2/ })).toHaveLength(1);
    expect(screen.queryByText('Repeated thread')).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: /Opening prompt 5/ })));
    expect(screen.queryByRole('button', { name: 'Load more conversations' })).toBeNull();
  });

  it('keeps the first page’s known gaps and check limit when later pages do not recheck', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads)
      .mockResolvedValueOnce(threadsPage({
        threads: [thread(1)],
        coverage: { text: 'partial', summaries: 'partial', reasons: ['captureFailures', 'captureGapsLowerBound'] },
        moreAvailable: true,
        nextCursor: 'cursor-1',
      }))
      .mockResolvedValueOnce(threadsPage({
        threads: [thread(2)],
        coverage: { text: 'partial', summaries: 'partial', reasons: ['captureGapsNotRechecked'] },
      }));
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    await runSearch(user);
    expect(await screen.findByText(/Some messages in this period could not be stored/)).toBeTruthy();
    expect(screen.getByText(/capture-gap check reached its limit/)).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Load more conversations' }));

    expect(await screen.findByText(/Capture gaps are checked on the first page/)).toBeTruthy();
    expect(screen.getByText(/Some messages in this period could not be stored/)).toBeTruthy();
    expect(screen.getByText(/capture-gap check reached its limit/)).toBeTruthy();
  });

  it('tells apart messages whose 64-bit IDs would be the same JavaScript number', async () => {
    const before = '9007199254740992';
    const matched = '9007199254740993';
    expect(Number(before)).toBe(Number(matched));
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    const match: ConversationMatch = {
      interactionId: matched, createdUtc: '2026-12-01T09:50:00Z', kind: 'response', turn: 1,
      foundIn: 'message', before: 'The ', text: 'budget', after: ' for Contoso', clippedStart: false, clippedEnd: false,
    };
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage({ searched: true, threads: [thread(3, { match })] }));
    vi.mocked(readConversationThread)
      .mockResolvedValueOnce(threadPage({
        moreAvailable: true, nextCursor: `639056970000000000.${before}`,
        messages: [message(1, 1, 'prompt', 'What will the offsite cost?', { interactionId: before })],
      }))
      .mockResolvedValueOnce(threadPage({
        messages: [message(2, 1, 'response', 'The budget for Contoso', { interactionId: matched, createdUtc: match.createdUtc })],
      }));
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });
    await runSearch(user, { keyword: 'budget' });
    await user.click(await screen.findByRole('button', { name: /budget for Contoso/ }));

    const prompt = await screen.findByText('What will the offsite cost?');
    await waitFor(() => expect(document.activeElement?.textContent).toContain('The budget for Contoso'));
    expect(readConversationThread).toHaveBeenLastCalledWith(
      expect.objectContaining({ cursor: `639056970000000000.${before}` }), expect.any(AbortSignal));
    expect(within(prompt.closest('article')!).queryByText('Search match')).toBeNull();
    expect(within(document.activeElement as HTMLElement).getByText('Search match')).toBeTruthy();
    expect(document.activeElement?.id).toContain(matched);
  });

  it('opens a thread found by a search, reads on to the message that matched and marks it, and goes back without reading the list again', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    const match: ConversationMatch = {
      interactionId: '350',
      createdUtc: '2026-12-01T09:50:00',
      kind: 'response',
      turn: 5,
      foundIn: 'message',
      before: 'Here is the ',
      text: 'budget',
      after: ' for Contoso',
      clippedStart: false,
      clippedEnd: false,
    };
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage({ searched: true, threads: [thread(3, { match })] }));
    vi.mocked(readConversationThread)
      .mockResolvedValueOnce(
        threadPage({
          moreAvailable: true,
          nextCursor: 'page-2',
          messages: [message(301, 1, 'prompt', 'Draft a plan for the Contoso offsite'), message(302, 1, 'response', 'Here is a plan.')],
        }),
      )
      .mockResolvedValueOnce(
        threadPage({
          auditId: 52,
          messages: [
            message(303, 2, 'prompt', 'Add a venue'),
            message(304, 2, 'response', 'Added a venue.'),
            message(349, 5, 'prompt', 'What is the budget?'),
            message(350, 5, 'response', 'Here is the budget for Contoso', {
              summary: { outcome: 'summary', text: 'A budget for the offsite.' },
            }),
          ],
        }),
      );
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    await runSearch(user, { keyword: 'budget' });
    await user.click(await screen.findByRole('button', { name: /Here is the budget for Contoso/ }));

    const badge = await screen.findByText('Search match');
    const matched = badge.closest('article')!;
    await waitFor(() => expect(document.activeElement).toBe(matched));
    expect(Element.prototype.scrollIntoView).toHaveBeenCalled();
    expect(readConversationThread).toHaveBeenCalledTimes(2);
    const [first, second] = vi.mocked(readConversationThread).mock.calls.map((call) => call[0]);
    expect(first).toEqual({ conversationId: 3, search: 'budget' });
    expect(second).toEqual({ ...first, cursor: 'page-2' });

    expect(within(matched).getAllByText('budget').every((element) => element.tagName === 'MARK')).toBe(true);
    expect(within(matched).getByText('Written by a model. Check it against the response.')).toBeTruthy();
    // Turns 3 and 4 are no longer kept, so the transcript says so where they were.
    expect(screen.getAllByText('Messages in between are no longer kept')).toHaveLength(1);
    expect(screen.getByRole('heading', { name: 'Turn 5' })).toBeTruthy();
    expect(screen.queryByText(/Access audit reference/)).toBeNull();

    await user.click(screen.getByRole('button', { name: 'Back to results' }));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: /Here is the budget for Contoso/ })));
    expect(listConversationThreads).toHaveBeenCalledTimes(1);
  });

  // Back closes the thread without reloading; Forward does not reopen sensitive content.
  it('closes a thread with the browser Back button as "Back to results" does, and opens nothing on Forward', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage({ threads: [thread(3), thread(4)] }));
    vi.mocked(readConversationThread).mockResolvedValue(
      threadPage({ conversationId: 4, messages: [message(401, 1, 'prompt', 'Draft a plan for the Contoso team day')] }),
    );
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });
    const url = window.location.href;

    await runSearch(user, { keyword: 'offsite' });
    await user.click(await screen.findByRole('button', { name: /Opening prompt 4/ }));
    expect(await screen.findByText('Draft a plan for the Contoso team day')).toBeTruthy();
    // One entry at the same URL, holding the conversation's ID and nothing of the search.
    expect(latest().state).toEqual({ copilotConversationThread: 4 });
    expect(window.location.href).toBe(url);

    await press('back');

    const card = screen.getByRole('button', { name: /Opening prompt 4/ });
    await waitFor(() => expect(document.activeElement).toBe(card));
    expect(screen.getByRole('button', { name: /Opening prompt 3/ })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Back to results' })).toBeNull();
    // One press reached the entry the page started on, so opening the thread added exactly one.
    expect(latest().key).toBe(shown[0].key);
    expect(listConversationThreads).toHaveBeenCalledTimes(1);
    expect(readConversationThread).toHaveBeenCalledTimes(1);

    await press('forward');

    await waitFor(() => expect(latest().state).toBeNull());
    expect(screen.getByRole('button', { name: /Opening prompt 4/ })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Back to results' })).toBeNull();
    expect(readConversationThread).toHaveBeenCalledTimes(1);
    expect(window.location.href).toBe(url);
  });

  it.each(['Back to results', 'Change search'])(
    'takes the thread\'s history entry away with "%s", so the browser buttons stay in step and read nothing',
    async (button) => {
      vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
      vi.mocked(listConversationThreads).mockResolvedValue(threadsPage());
      vi.mocked(readConversationThread).mockResolvedValue(threadPage({ messages: [message(301, 1, 'prompt', 'Add a venue')] }));
      const user = userEvent.setup();
      renderPage({ access: CONTENT_READER });

      await runSearch(user);
      await user.click(await screen.findByRole('button', { name: /Opening prompt 3/ }));
      await screen.findByText('Add a venue');
      await user.click(screen.getByRole('button', { name: button }));

      await waitFor(() => expect(latest().key).toBe(shown[0].key));
      expect(screen.queryByText('Add a venue')).toBeNull();

      await press('forward');

      await waitFor(() => expect(latest().state).toBeNull());
      expect(screen.queryByText('Add a venue')).toBeNull();
      expect(readConversationThread).toHaveBeenCalledTimes(1);
      expect(listConversationThreads).toHaveBeenCalledTimes(1);
    },
  );

  it('opens nothing when the page loads on a thread left in the history, as after a refresh', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage());
    vi.mocked(readConversationThread).mockResolvedValue(threadPage({ messages: [message(301, 1, 'prompt', 'Add a venue')] }));
    const user = userEvent.setup();
    const { unmount } = renderPage({ access: CONTENT_READER });
    await runSearch(user);
    await user.click(await screen.findByRole('button', { name: /Opening prompt 3/ }));
    await screen.findByText('Add a venue');
    unmount();

    renderPage({ access: CONTENT_READER, onCurrentEntry: true });

    expect(shown[0].state).toEqual({ copilotConversationThread: 3 });
    await waitFor(() => expect(latest().state).toBeNull());
    expect(await screen.findByRole('button', { name: 'Show conversations' })).toBeTruthy();
    expect(screen.queryByText('Add a venue')).toBeNull();
    expect(readConversationThread).toHaveBeenCalledTimes(1);
    expect(listConversationThreads).toHaveBeenCalledTimes(1);
  });

  it('says when the conversation opened is not in the database', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage());
    vi.mocked(readConversationThread).mockRejectedValue(new ConversationContentError('conversationThreadNotFound', 404, 'Not found'));
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    await runSearch(user);
    await user.click(await screen.findByRole('button', { name: /Opening prompt 3/ }));

    expect(await screen.findByText('This database has no conversation with that ID.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Retry' })).toBeTruthy();
  });

  it('asks for the database upgrade when it cannot list conversations yet', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockRejectedValue(
      new ConversationContentError('conversationThreadsNotInstalled', 412, 'Precondition failed'),
    );
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    await runSearch(user);

    expect(await screen.findByText(/has not been upgraded to the version that lists and searches conversations/)).toBeTruthy();
    expect(listConversationThreads).toHaveBeenCalledTimes(1);
    expect(readConversationThread).not.toHaveBeenCalled();
  });

  it('says content is unavailable rather than that nobody used Copilot', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage({ resultState: 'unavailable', threads: [], coverage: EXPIRED }));
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    await runSearch(user);

    expect(await screen.findByText(/That does not mean nobody used Copilot/)).toBeTruthy();
    expect(screen.queryByText(/No Copilot conversations were found/)).toBeNull();
    expect(
      screen.getByText('Content from part of this period is no longer available, because of the retention period or an earlier deletion.'),
    ).toBeTruthy();
  });

  it('scopes an empty app search to its filters instead of claiming there were no conversations', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage({ resultState: 'noActivity', threads: [] }));
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    await runSearch(user, { app: 'IPM.SkypeTeams.Message.Copilot.Word' });

    expect(await screen.findByText('No conversations were found for Word with these search filters. Only retained content can be searched.')).toBeTruthy();
    expect(screen.queryByText(/No Copilot conversations were found for this period/)).toBeNull();
  });

  // The reason has more than one cause (the retention period, or an earlier deletion), so neither language names one.
  it('words an expired period without naming a single cause, in Spanish too', async () => {
    await loadCatalog('es');
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage({ resultState: 'unavailable', threads: [], coverage: EXPIRED }));
    const user = userEvent.setup();
    renderPage({ language: 'es', access: CONTENT_READER });

    await user.click(await screen.findByRole('button', { name: 'Mostrar conversaciones' }));

    expect(
      await screen.findByText(
        'El contenido de parte de este período ya no está disponible, por el período de retención o por una eliminación anterior.',
      ),
    ).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Cambiar la búsqueda' })).toBeTruthy();
  });

  it('explains the keyword search limitation in Spanish even when the period is covered', async () => {
    await loadCatalog('es');
    vi.mocked(fetchConversationStatus).mockResolvedValue(READY);
    vi.mocked(listConversationThreads).mockResolvedValue(
      threadsPage({ threads: [], searched: true, coverage: COVERED, resultState: 'unavailable' }),
    );
    renderPage({ language: 'es', access: CONTENT_READER });

    fireEvent.change(await screen.findByLabelText('Palabra clave o frase (opcional)'), { target: { value: 'presupuesto' } });
    fireEvent.click(screen.getByRole('button', { name: 'Mostrar conversaciones' }));

    expect(await screen.findByText('No se encontraron coincidencias para «presupuesto». La búsqueda puede omitir palabras de las conversaciones conservadas.')).toBeTruthy();
  });

  it('with no import that read everyone, says so, and a covered person search shows its own result without contradicting it', async () => {
    vi.mocked(fetchConversationStatus).mockResolvedValue({
      ...READY,
      namesVisible: true,
      policy: { ...READY.policy!, lastImportUtc: null },
    });
    vi.mocked(listConversationThreads).mockResolvedValue(threadsPage({ resultState: 'noActivity', threads: [] }));
    const user = userEvent.setup();
    renderPage({ access: CONTENT_READER });

    expect(
      await screen.findByText(
        'No import has read everyone in scope yet, so a search across everyone never shows a period as having no activity. A search for one person can, for the dates that person was read.',
      ),
    ).toBeTruthy();
    expect(screen.queryByText(/The latest import that read everyone in scope/)).toBeNull();

    await user.type(screen.getByLabelText('Person (user principal name)'), 'megan@contoso.com');
    await runSearch(user);

    expect(
      await screen.findByText(
        'No Copilot conversations were found for this person in this period, and the stored content covers the whole period for them.',
      ),
    ).toBeTruthy();
    expect(screen.queryByText(/for everyone the importer reads/)).toBeNull();
    expect(screen.queryByText('How complete these results are')).toBeNull();
    expect(vi.mocked(listConversationThreads).mock.calls[0][0].userPrincipalName).toBe('megan@contoso.com');
  });

  // Last in this file: it switches the portal to Spanish.
  it('drops a failed status check once a later one succeeds, as after a language change', async () => {
    await loadCatalog('es');
    vi.mocked(fetchConversationStatus).mockRejectedValueOnce(new Error('offline')).mockResolvedValue(READY);
    const user = userEvent.setup();
    renderPage(
      { access: CONTENT_READER },
      <>
        <LanguageSwitcher />
        <CopilotConversationsPage />
      </>,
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
