import { useCallback, useEffect, useId, useRef, useState, type FormEvent } from 'react';
import {
  Body1,
  Button,
  Card,
  Field,
  Input,
  MessageBar,
  MessageBarActions,
  MessageBarBody,
  Select,
  Text,
  Title3,
  makeStyles,
  tokens,
} from '@fluentui/react-components';
import { ArrowClockwise16Regular, ArrowDown16Regular, Search16Regular } from '@fluentui/react-icons';
import {
  CASE_REFERENCE_MAX_LENGTH,
  CONVERSATION_READ_REASONS,
  CONVERSATION_READ_REASON_KEYS,
  COVERAGE_REASON_KEYS,
  MAX_PERIOD_DAYS,
  SEARCH_MAX_LENGTH,
  fetchConversationStatus,
  normaliseSearch,
  type ConversationPolicy,
  type ConversationReadReason,
  type ConversationStatus,
  type ConversationThread,
  type ConversationThreadsRequest,
} from '../api/conversationContentApi';
import GlobalFilterBar from '../components/globalFilter/GlobalFilterBar';
import Spinner from '../components/Spinner';
import SearchSummaryBar from '../components/copilotConversations/SearchSummaryBar';
import ThreadCard from '../components/copilotConversations/ThreadCard';
import ThreadView from '../components/copilotConversations/ThreadView';
import { DATE_TIME, errorText } from '../components/copilotConversations/conversationText';
import { useThreadHistoryEntry } from '../components/copilotConversations/useThreadHistoryEntry';
import { useThreadList, type ThreadList } from '../components/copilotConversations/useThreadList';
import { useThreadReader } from '../components/copilotConversations/useThreadReader';
import { roleForPermission, usePortalAccess } from '../access';
import { formatDateParts, formatList, formatNumber, parseApiDate, plural, useT } from '../i18n';

/**
 * Copilot conversations: the governed view of full prompts, responses and response summaries, one conversation at a time.
 *
 * Only a reader with the Conversation content role reaches this page, and the server checks the role again on every
 * call. A search lists conversations - each with how it opened and, for a keyword, where the words were found - and
 * opening one reads its transcript. Every page of either writes an access-audit row before any text comes back, so
 * nothing here reads from an effect, and going back to the list never reads it again - nor does the browser's Back
 * button, which closes a thread through a history entry holding only its ID (see `useThreadHistoryEntry`). Text is
 * always rendered as text, never as markup: the server has already turned HTML and Adaptive Cards into plain text, and
 * a summary is a model's output, so neither is trusted.
 */

const DEFAULT_PERIOD_DAYS = 7;
const DAY_MS = 24 * 60 * 60 * 1000;

const useStyles = makeStyles({
  page: { display: 'flex', flexDirection: 'column', gap: '16px', minWidth: 0 },
  muted: { color: tokens.colorNeutralForeground3 },
  policy: { display: 'flex', flexDirection: 'column', gap: '4px' },
  form: { display: 'flex', flexDirection: 'column', gap: '12px' },
  sectionTitle: {
    margin: 0,
    fontSize: tokens.fontSizeBase400,
    lineHeight: tokens.lineHeightBase400,
    fontWeight: tokens.fontWeightSemibold,
  },
  keyword: { maxWidth: '720px' },
  fields: { display: 'flex', flexWrap: 'wrap', gap: '12px', alignItems: 'start' },
  wide: { minWidth: '240px', flexGrow: 1, maxWidth: '360px' },
  notes: { display: 'flex', flexDirection: 'column', gap: '2px' },
  actions: { display: 'flex', flexWrap: 'wrap', gap: '8px' },
  results: { display: 'flex', flexDirection: 'column', gap: '12px', minWidth: 0 },
  resultsHeader: { display: 'flex', flexWrap: 'wrap', alignItems: 'baseline', gap: '4px 12px' },
  list: {
    listStyleType: 'none',
    margin: 0,
    padding: 0,
    display: 'flex',
    flexDirection: 'column',
    gap: '12px',
  },
  coverage: { display: 'flex', flexDirection: 'column', gap: '8px' },
  more: { display: 'flex', flexDirection: 'column', alignItems: 'flex-start', gap: '4px' },
});

/** A UTC calendar day as `yyyy-MM-dd`, `offsetDays` from today. */
function utcDay(offsetDays: number): string {
  const now = new Date();
  return new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate() + offsetDays)).toISOString().slice(0, 10);
}

/** True for a period the server will accept: both days valid, in order, and at most MAX_PERIOD_DAYS long. */
function validPeriod(from: string, to: string): boolean {
  const first = parseApiDate(from).getTime();
  const last = parseApiDate(to).getTime();
  if (Number.isNaN(first) || Number.isNaN(last) || last < first) return false;
  return Math.round((last - first) / DAY_MS) + 1 <= MAX_PERIOD_DAYS;
}

function PolicyPanel({ policy }: { policy: ConversationPolicy }) {
  const t = useT();
  const styles = useStyles();
  const when = (value: string) => formatDateParts(parseApiDate(value), DATE_TIME);

  if (!policy.fullCapture && !policy.summaries) {
    return <MessageBar intent="info"><MessageBarBody>{t('conversationContent.policy.bothOff')}</MessageBarBody></MessageBar>;
  }

  const days = policy.retentionDays;
  return (
    <Card>
      <Text weight="semibold">{t('conversationContent.policy.title')}</Text>
      <div className={styles.policy}>
        <Text>
          {policy.fullCapture && policy.fullCaptureSinceUtc
            ? t('conversationContent.policy.fullCaptureOn', { since: when(policy.fullCaptureSinceUtc) })
            : t('conversationContent.policy.fullCaptureOff')}
        </Text>
        <Text>
          {policy.summaries && policy.summariesSinceUtc
            ? t('conversationContent.policy.summariesOn', { since: when(policy.summariesSinceUtc) })
            : t('conversationContent.policy.summariesOff')}
        </Text>
        {days != null && (
          <Text>
            {t(plural(days, 'conversationContent.policy.retention.one', 'conversationContent.policy.retention.other'), {
              days: formatNumber(days),
            })}
          </Text>
        )}
        <Text className={styles.muted}>
          {policy.lastImportUtc
            ? t('conversationContent.policy.lastImport', { date: when(policy.lastImportUtc) })
            : t('conversationContent.policy.noImport')}
        </Text>
      </div>
    </Card>
  );
}

/** Why the list is empty, once nothing more is to be read; `null` while there is something to show or more to read. */
function EmptyListBanner({ list, request }: { list: ThreadList; request: ConversationThreadsRequest }) {
  const t = useT();
  const { last } = list;
  const quoted = request.search ? t('conversationContent.summary.keyword', { search: request.search }) : '';
  const forPerson = Boolean(request.userPrincipalName);
  const explained = last.coverage.reasons.some((reasonCode) => COVERAGE_REASON_KEYS.has(reasonCode));

  if (last.resultState === 'noActivity' || last.resultState === 'noMatches') {
    let text: string;
    if (request.search) {
      text = forPerson
        ? t('conversationContent.threads.noMatchesPerson', { search: quoted })
        : t('conversationContent.threads.noMatches', { search: quoted });
    } else {
      text = forPerson ? t('conversationContent.results.noActivityPerson') : t('conversationContent.results.noActivity');
    }
    return <MessageBar intent="info"><MessageBarBody>{text}</MessageBarBody></MessageBar>;
  }
  // The server says "unavailable" whenever it can't vouch for the whole period - including a search that took more than
  // one call to finish. With no coverage note to point at, say only that nothing was found.
  if (last.resultState === 'unavailable' && explained) {
    return (
      <MessageBar intent="warning">
        <MessageBarBody>
          {request.search
            ? t('conversationContent.threads.unavailableSearch', { search: quoted })
            : t('conversationContent.results.unavailable')}
        </MessageBarBody>
      </MessageBar>
    );
  }
  return (
    <MessageBar intent="info">
      <MessageBarBody>
        {request.search
          ? t('conversationContent.threads.nothingFoundSearch', { search: quoted })
          : t('conversationContent.threads.nothingFound')}
      </MessageBarBody>
    </MessageBar>
  );
}

export default function CopilotConversationsPage() {
  const t = useT();
  const styles = useStyles();
  const access = usePortalAccess();
  const idPrefix = useId();
  const ids = {
    results: `${idPrefix}-results`,
    change: `${idPrefix}-change`,
    more: `${idPrefix}-more`,
    view: `${idPrefix}-view`,
  };
  const cardId = (conversationId: number) => `${idPrefix}-thread-${conversationId}`;

  const [status, setStatus] = useState<ConversationStatus | null>(null);
  const [statusError, setStatusError] = useState<unknown>(null);
  const [formOpen, setFormOpen] = useState(true);
  const [search, setSearch] = useState('');
  const [from, setFrom] = useState(() => utcDay(1 - DEFAULT_PERIOD_DAYS));
  const [to, setTo] = useState(() => utcDay(0));
  const [person, setPerson] = useState('');
  const [reason, setReason] = useState<ConversationReadReason | ''>('');
  const [caseReference, setCaseReference] = useState('');
  const [invalid, setInvalid] = useState<'reason' | 'period' | null>(null);
  // Set when a reader asks for more, so the button they pressed stays in place (and keeps focus) while it reads.
  const [pagingFromButton, setPagingFromButton] = useState(false);
  const [focusRequest, setFocusRequest] = useState<{ target: () => HTMLElement | null } | null>(null);
  const searchRef = useRef<HTMLInputElement>(null);
  const fromRef = useRef<HTMLInputElement>(null);
  const reasonRef = useRef<HTMLSelectElement>(null);

  const threads = useThreadList();
  const reader = useThreadReader();
  const { state } = threads;
  const { reading, close: closeReader } = reader;

  useEffect(() => {
    let cancelled = false;
    // Re-runs on a language change: a failure from an earlier attempt must not outlive a later success.
    setStatusError(null);
    fetchConversationStatus()
      .then((next) => {
        if (!cancelled) {
          setStatus(next);
          setStatusError(null);
        }
      })
      .catch((e: unknown) => {
        if (!cancelled) setStatusError(e ?? new Error());
      });
    return () => {
      cancelled = true;
    };
  }, [t]);

  // Focus moves after the render that shows its target: the results heading, a card, the form, the "Change search" button.
  useEffect(() => {
    focusRequest?.target()?.focus();
  }, [focusRequest]);
  const focusNext = useCallback((target: () => HTMLElement | null) => setFocusRequest({ target }), []);
  /** Puts focus back on the card a thread was opened from, once the list shows again. */
  const focusCard = (conversationId: number) => focusNext(() => document.getElementById(cardId(conversationId)));

  // The browser's Back button, while a thread is open, does what "Back to results" does: no read, the list as it was.
  const threadEntry = useThreadHistoryEntry((conversationId) => {
    closeReader();
    focusCard(conversationId);
  });

  /** Closes the thread from the page, and its history entry with it. */
  const closeThread = () => {
    closeReader();
    threadEntry.leave();
  };

  const namesVisible = status?.namesVisible === true;

  const submit = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (!reason) {
      setInvalid('reason');
      focusNext(() => reasonRef.current);
      return;
    }
    if (!validPeriod(from, to)) {
      setInvalid('period');
      focusNext(() => fromRef.current);
      return;
    }
    setInvalid(null);
    const request: ConversationThreadsRequest = { reason, from, to };
    const words = normaliseSearch(search);
    if (words) request.search = words;
    const trimmedCase = caseReference.trim();
    if (trimmedCase) request.caseReference = trimmedCase;
    const trimmedPerson = person.trim();
    if (namesVisible && trimmedPerson) request.userPrincipalName = trimmedPerson;

    closeThread();
    setPagingFromButton(false);
    setFormOpen(false);
    focusNext(() => document.getElementById(ids.results));
    void threads.run(request, null);
  };

  const changeSearch = () => {
    threads.stop();
    closeThread();
    const current = state.request;
    if (current) {
      setSearch(current.search ?? '');
      setFrom(current.from);
      setTo(current.to);
      setPerson(current.userPrincipalName ?? '');
      setReason(current.reason);
      setCaseReference(current.caseReference ?? '');
    }
    setInvalid(null);
    setFormOpen(true);
    focusNext(() => searchRef.current);
  };

  const cancelChange = () => {
    setInvalid(null);
    setFormOpen(false);
    focusNext(() => document.getElementById(ids.change));
  };

  /** The next page of the list - or, after a search paused, more of the period - from the reader's own click. */
  const readMore = async () => {
    const current = state.list;
    if (!current || state.loading) return;
    const before = current.threads.length;
    setPagingFromButton(true);
    const { outcome, list: next } = await threads.run(current.request, current);
    if (outcome !== 'done' || !next) return;
    focusNext(() => {
      // Only when focus is still on the button, or was lost with it: a reader who moved on keeps their place.
      const active = document.activeElement;
      if (active && active !== document.body && active.id !== ids.more) return null;
      if (next.threads.length > before) return document.getElementById(cardId(next.threads[before].conversationId));
      return document.getElementById(ids.more) ?? document.getElementById(ids.results);
    });
  };

  const retryList = () => {
    if (state.request) void threads.run(state.request, state.list);
  };

  const openThread = (thread: ConversationThread) => {
    const request = state.list?.request ?? state.request;
    if (!request) return;
    threads.stop();
    reader.open({ thread, reason: request.reason, caseReference: request.caseReference, search: request.search });
    threadEntry.enter(thread.conversationId);
  };

  const backToResults = () => {
    const conversationId = reading?.context.thread.conversationId;
    closeThread();
    if (conversationId != null) focusCard(conversationId);
  };

  const header = (
    <>
      <Title3>{t('conversationContent.title')}</Title3>
      <Body1>{t('conversationContent.description')}</Body1>
    </>
  );

  if (statusError) {
    return (
      <div className={styles.page}>
        {header}
        <MessageBar intent="error"><MessageBarBody>{errorText(t, statusError)}</MessageBarBody></MessageBar>
      </div>
    );
  }
  if (!status) return <Spinner label={t('conversationContent.loadingStatus')} />;

  if (!status.entitled) {
    return (
      <div className={styles.page}>
        {header}
        <MessageBar intent="warning">
          <MessageBarBody>
            {t('conversationContent.notEntitled', { role: roleForPermission(access, 'conversationContent') })}
          </MessageBarBody>
        </MessageBar>
      </div>
    );
  }
  if (status.installed === false || status.ready === false) {
    return (
      <div className={styles.page}>
        {header}
        <MessageBar intent="warning">
          <MessageBarBody>
            {t(status.installed === false ? 'conversationContent.coverage.notInstalled' : 'conversationContent.coverage.serviceRoleMissing')}
          </MessageBarBody>
        </MessageBar>
      </div>
    );
  }

  const request = state.request;
  const list = state.list;
  const more = Boolean(list?.last.moreAvailable && list.last.nextCursor);
  const coverageReasons = (list?.last.coverage.reasons ?? []).filter((reasonCode) => COVERAGE_REASON_KEYS.has(reasonCode));
  const showMoreButton = list != null && more && state.error == null && (!state.loading || pagingFromButton);
  const paused = list != null && more && !state.loading && state.error == null && !list.lastAdded;
  const scanned = list?.scanned ?? 0;

  let progress = null;
  if (state.loading) {
    progress =
      scanned > 0 ? (
        <Spinner
          size={20}
          label={t(plural(scanned, 'conversationContent.threads.progress.one', 'conversationContent.threads.progress.other'), {
            count: formatNumber(scanned),
          })}
        />
      ) : (
        <Spinner size={20} label={request?.search ? t('conversationContent.threads.searching') : t('conversationContent.results.loading')} />
      );
  } else if (paused) {
    progress = (
      <Text>
        {list.threads.length > 0
          ? t(plural(scanned, 'conversationContent.threads.paused.one', 'conversationContent.threads.paused.other'), {
              count: formatNumber(scanned),
            })
          : t(plural(scanned, 'conversationContent.threads.pausedNone.one', 'conversationContent.threads.pausedNone.other'), {
              count: formatNumber(scanned),
            })}
      </Text>
    );
  }

  const form = (
    <Card>
      <form className={styles.form} onSubmit={submit} noValidate aria-labelledby={`${idPrefix}-form`}>
        <h2 id={`${idPrefix}-form`} className={styles.sectionTitle}>{t('conversationContent.form.title')}</h2>
        <Field label={t('conversationContent.form.search')} hint={t('conversationContent.form.searchHint')} className={styles.keyword}>
          <Input
            ref={searchRef}
            type="search"
            value={search}
            maxLength={SEARCH_MAX_LENGTH}
            contentBefore={<Search16Regular />}
            onChange={(_, data) => setSearch(data.value)}
          />
        </Field>
        <div className={styles.fields}>
          <Field
            label={t('conversationContent.form.from')}
            validationState={invalid === 'period' ? 'error' : 'none'}
            validationMessage={invalid === 'period' ? t('conversationContent.error.conversationRangeInvalid') : undefined}
          >
            <Input ref={fromRef} type="date" value={from} onChange={(_, data) => setFrom(data.value)} />
          </Field>
          <Field label={t('conversationContent.form.to')}>
            <Input type="date" value={to} onChange={(_, data) => setTo(data.value)} />
          </Field>
          {namesVisible && (
            <Field label={t('conversationContent.form.person')} className={styles.wide}>
              <Input
                value={person}
                placeholder={t('conversationContent.form.personPlaceholder')}
                onChange={(_, data) => setPerson(data.value)}
              />
            </Field>
          )}
          <Field
            label={t('conversationContent.form.reason')}
            required
            validationState={invalid === 'reason' ? 'error' : 'none'}
            validationMessage={invalid === 'reason' ? t('conversationContent.error.conversationReasonRequired') : undefined}
          >
            <Select ref={reasonRef} value={reason} onChange={(_, data) => setReason(data.value as ConversationReadReason | '')}>
              <option value="" disabled>{t('conversationContent.form.reasonPlaceholder')}</option>
              {CONVERSATION_READ_REASONS.map((code) => (
                <option key={code} value={code}>{t(CONVERSATION_READ_REASON_KEYS[code])}</option>
              ))}
            </Select>
          </Field>
          <Field
            label={t('conversationContent.form.caseReference')}
            hint={t('conversationContent.form.caseReferenceHint')}
            className={styles.wide}
          >
            <Input
              value={caseReference}
              maxLength={CASE_REFERENCE_MAX_LENGTH}
              onChange={(_, data) => setCaseReference(data.value)}
            />
          </Field>
        </div>
        <div className={styles.notes}>
          <Text size={200} className={styles.muted}>{t('conversationContent.form.periodHint')}</Text>
          {!namesVisible && <Text size={200} className={styles.muted}>{t('conversationContent.form.personHidden')}</Text>}
        </div>
        <div className={styles.actions}>
          <Button type="submit" appearance="primary" icon={<Search16Regular />}>
            {t('conversationContent.form.submit')}
          </Button>
          {request && (
            <Button type="button" onClick={cancelChange}>
              {t('common.action.cancel')}
            </Button>
          )}
        </div>
      </form>
    </Card>
  );

  return (
    <div className={styles.page}>
      {header}
      {/* Reads are scoped by the period and person chosen, never by the administrator's report filter. */}
      <GlobalFilterBar note={t('conversationContent.globalFilterNote')} />

      {formOpen || !request ? (
        <>
          {status.policy && <PolicyPanel policy={status.policy} />}
          {form}
        </>
      ) : (
        <>
          <SearchSummaryBar request={request} onChange={changeSearch} changeButtonId={ids.change} />
          {reading ? (
            <ThreadView
              reading={reading}
              idPrefix={ids.view}
              onBack={backToResults}
              onLoadLater={reader.loadLater}
              onRetry={reader.retry}
            />
          ) : (
            <section className={styles.results} aria-labelledby={ids.results}>
              <div className={styles.resultsHeader}>
                <h2 id={ids.results} tabIndex={-1} className={styles.sectionTitle}>
                  {t('conversationContent.threads.heading')}
                </h2>
                {list && list.threads.length > 0 && (
                  <Text className={styles.muted}>
                    {t(plural(list.threads.length, 'conversationContent.threads.shown.one', 'conversationContent.threads.shown.other'), {
                      count: formatNumber(list.threads.length),
                    })}
                  </Text>
                )}
              </div>

              {coverageReasons.length > 0 && (
                <div className={styles.coverage}>
                  <Text weight="semibold">{t('conversationContent.results.coverageTitle')}</Text>
                  {coverageReasons.map((reasonCode) => (
                    <MessageBar key={reasonCode} intent="warning">
                      <MessageBarBody>{t(COVERAGE_REASON_KEYS.get(reasonCode)!)}</MessageBarBody>
                    </MessageBar>
                  ))}
                </div>
              )}

              {list && list.threads.length === 0 && !more && !state.loading && state.error == null && (
                <EmptyListBanner list={list} request={list.request} />
              )}

              {list && list.threads.length > 0 && (
                <ul className={styles.list}>
                  {list.threads.map((thread) => (
                    <li key={thread.conversationId}>
                      <ThreadCard thread={thread} buttonId={cardId(thread.conversationId)} onOpen={openThread} />
                    </li>
                  ))}
                </ul>
              )}

              <div role="status">{progress}</div>

              {state.error != null && (
                <MessageBar intent="error">
                  <MessageBarBody>{errorText(t, state.error)}</MessageBarBody>
                  <MessageBarActions>
                    <Button icon={<ArrowClockwise16Regular />} onClick={retryList}>
                      {t('common.action.retry')}
                    </Button>
                  </MessageBarActions>
                </MessageBar>
              )}

              {showMoreButton && (
                <div className={styles.more}>
                  <Button
                    id={ids.more}
                    icon={list.lastAdded ? <ArrowDown16Regular /> : <Search16Regular />}
                    onClick={readMore}
                    disabledFocusable={state.loading}
                  >
                    {list.lastAdded ? t('conversationContent.threads.loadMore') : t('conversationContent.threads.keepSearching')}
                  </Button>
                  <Text size={200} className={styles.muted}>{t('conversationContent.threads.pagingNote')}</Text>
                </div>
              )}

              {list && list.auditIds.length > 0 && (
                <Text size={200} className={styles.muted}>
                  {t('conversationContent.results.auditReference', { auditId: formatList(list.auditIds.map(String)) })}
                </Text>
              )}
            </section>
          )}
        </>
      )}
    </div>
  );
}
