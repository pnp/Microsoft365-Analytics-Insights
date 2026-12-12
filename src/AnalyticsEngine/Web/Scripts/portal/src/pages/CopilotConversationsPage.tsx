import { useCallback, useEffect, useRef, useState } from 'react';
import {
  Body1,
  Button,
  Card,
  Field,
  Input,
  MessageBar,
  MessageBarBody,
  Select,
  Text,
  Title3,
  makeStyles,
  tokens,
} from '@fluentui/react-components';
import { ArrowDown16Regular, Search16Regular } from '@fluentui/react-icons';
import {
  CASE_REFERENCE_MAX_LENGTH,
  ConversationContentError,
  CONVERSATION_READ_REASONS,
  CONVERSATION_READ_REASON_KEYS,
  COVERAGE_REASON_KEYS,
  MAX_PERIOD_DAYS,
  fetchConversationStatus,
  readConversations,
  type ConversationMessage,
  type ConversationPolicy,
  type ConversationReadReason,
  type ConversationReadRequest,
  type ConversationReadResult,
  type ConversationStatus,
  type ConversationSummary,
} from '../api/conversationContentApi';
import { PortalPermissionError, SessionExpiredError, UnexpectedServerError } from '../api/http';
import GlobalFilterBar from '../components/globalFilter/GlobalFilterBar';
import Spinner from '../components/Spinner';
import { roleForPermission, usePortalAccess } from '../access';
import { formatDateParts, formatList, formatNumber, parseApiDate, plural, useT, type TranslationKey } from '../i18n';

/**
 * Copilot conversations: the governed view of full prompts, responses and response summaries.
 *
 * Only a reader with the Conversation content role reaches this page, and the server checks the role again on
 * every call. Each search - and each further page - writes an access-audit row before any text comes back. Text is
 * always rendered as text, never as markup: the server has already turned HTML and Adaptive Cards into plain text,
 * and a summary is a model's output, so neither is trusted.
 */

const DATE_TIME: Intl.DateTimeFormatOptions = {
  day: 'numeric',
  month: 'short',
  year: 'numeric',
  hour: '2-digit',
  minute: '2-digit',
  timeZone: 'UTC',
  timeZoneName: 'short',
};

const DEFAULT_PERIOD_DAYS = 7;
const DAY_MS = 24 * 60 * 60 * 1000;

const useStyles = makeStyles({
  page: { display: 'flex', flexDirection: 'column', gap: '16px' },
  muted: { color: tokens.colorNeutralForeground3 },
  policy: { display: 'flex', flexDirection: 'column', gap: '4px' },
  form: { display: 'flex', flexWrap: 'wrap', gap: '12px', alignItems: 'end' },
  wide: { minWidth: '280px' },
  messages: { display: 'flex', flexDirection: 'column', gap: '12px' },
  messageHeader: { display: 'flex', flexWrap: 'wrap', gap: '12px', alignItems: 'baseline' },
  body: { whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' },
  summary: {
    display: 'flex',
    flexDirection: 'column',
    gap: '4px',
    paddingLeft: '12px',
    borderLeft: `3px solid ${tokens.colorNeutralStroke2}`,
  },
  coverage: { display: 'flex', flexDirection: 'column', gap: '8px' },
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

/** The worded message of a refusal the portal recognises; anything else (a dropped connection, say) is `null`. */
function knownErrorText(error: unknown): string | null {
  const known =
    error instanceof ConversationContentError ||
    error instanceof PortalPermissionError ||
    error instanceof SessionExpiredError ||
    error instanceof UnexpectedServerError;
  return known && error.message ? error.message : null;
}

interface Results {
  /** The search as first submitted; later pages repeat it with a cursor, whatever the form says now. */
  request: ConversationReadRequest;
  last: ConversationReadResult;
  firstState: ConversationReadResult['resultState'];
  messages: ConversationMessage[];
  auditIds: number[];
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

function SummaryBlock({ summary }: { summary: ConversationSummary }) {
  const t = useT();
  const styles = useStyles();
  if (summary.outcome === 'summary') {
    return (
      <div className={styles.summary}>
        <Text weight="semibold">{t('conversationContent.message.summary')}</Text>
        <Text size={200} className={styles.muted}>{t('conversationContent.message.summaryNote')}</Text>
        <Text block className={styles.body}>{summary.text ?? ''}</Text>
      </div>
    );
  }
  const key: TranslationKey =
    summary.outcome === 'nothingToSummarise'
      ? 'conversationContent.message.summaryNothing'
      : summary.outcome === 'refused'
        ? 'conversationContent.message.summaryRefused'
        : 'conversationContent.message.summaryUnknown';
  return <Text size={200} className={styles.muted}>{t(key)}</Text>;
}

function MessageCard({ message }: { message: ConversationMessage }) {
  const t = useT();
  const styles = useStyles();
  return (
    <Card>
      <div className={styles.messageHeader}>
        <Text weight="semibold">
          {t(message.kind === 'prompt' ? 'conversationContent.message.prompt' : 'conversationContent.message.response')}
        </Text>
        <Text className={styles.muted}>{formatDateParts(parseApiDate(message.createdUtc), DATE_TIME)}</Text>
        <Text className={styles.muted}>
          {message.userPrincipalName ?? t('conversationContent.message.person', { key: message.personKey })}
        </Text>
        <Text className={styles.muted}>
          {t('conversationContent.message.conversation', { id: String(message.conversationId) })}
        </Text>
      </div>
      {message.text != null ? (
        <>
          <Text block className={styles.body}>{message.text}</Text>
          {message.originalFormat != null && message.originalFormat !== 'text' && (
            <Text size={200} className={styles.muted}>{t('conversationContent.message.converted')}</Text>
          )}
        </>
      ) : (
        <Text italic className={styles.muted}>{t('conversationContent.message.textNotKept')}</Text>
      )}
      {message.summary && <SummaryBlock summary={message.summary} />}
    </Card>
  );
}

export default function CopilotConversationsPage() {
  const t = useT();
  const styles = useStyles();
  const access = usePortalAccess();

  const [status, setStatus] = useState<ConversationStatus | null>(null);
  const [statusError, setStatusError] = useState<string | null>(null);
  const [from, setFrom] = useState(() => utcDay(1 - DEFAULT_PERIOD_DAYS));
  const [to, setTo] = useState(() => utcDay(0));
  const [person, setPerson] = useState('');
  const [reason, setReason] = useState<ConversationReadReason | ''>('');
  const [caseReference, setCaseReference] = useState('');
  const [results, setResults] = useState<Results | null>(null);
  const [searching, setSearching] = useState(false);
  const [searchError, setSearchError] = useState<string | null>(null);
  // Bumped by every search, so a page that answers after a newer search started never lands in its results.
  const searchSeq = useRef(0);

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
        if (!cancelled) setStatusError(knownErrorText(e) ?? t('conversationContent.unreachable'));
      });
    return () => {
      cancelled = true;
    };
  }, [t]);

  const namesVisible = status?.namesVisible === true;

  const search = useCallback(async () => {
    if (!reason) {
      setSearchError(t('conversationContent.error.conversationReasonRequired'));
      return;
    }
    if (!validPeriod(from, to)) {
      setSearchError(t('conversationContent.error.conversationRangeInvalid'));
      return;
    }
    const request: ConversationReadRequest = { reason, from, to };
    const trimmedCase = caseReference.trim();
    if (trimmedCase) request.caseReference = trimmedCase;
    const trimmedPerson = person.trim();
    if (namesVisible && trimmedPerson) request.userPrincipalName = trimmedPerson;

    const seq = ++searchSeq.current;
    setSearching(true);
    setSearchError(null);
    setResults(null);
    try {
      const page = await readConversations(request);
      if (seq !== searchSeq.current) return;
      setResults({
        request,
        last: page,
        firstState: page.resultState,
        messages: page.messages,
        auditIds: page.auditId != null ? [page.auditId] : [],
      });
    } catch (e) {
      if (seq === searchSeq.current) setSearchError(knownErrorText(e) ?? t('conversationContent.unreachable'));
    } finally {
      if (seq === searchSeq.current) setSearching(false);
    }
  }, [caseReference, from, namesVisible, person, reason, t, to]);

  const loadMore = useCallback(async () => {
    if (!results?.last.nextCursor) return;
    const seq = ++searchSeq.current;
    setSearching(true);
    setSearchError(null);
    try {
      const page = await readConversations({ ...results.request, cursor: results.last.nextCursor });
      if (seq !== searchSeq.current) return;
      setResults((prev) =>
        prev
          ? {
              ...prev,
              last: page,
              messages: [...prev.messages, ...page.messages],
              auditIds: page.auditId != null ? [...prev.auditIds, page.auditId] : prev.auditIds,
            }
          : prev,
      );
    } catch (e) {
      if (seq === searchSeq.current) setSearchError(knownErrorText(e) ?? t('conversationContent.unreachable'));
    } finally {
      if (seq === searchSeq.current) setSearching(false);
    }
  }, [results, t]);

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
        <MessageBar intent="error"><MessageBarBody>{statusError}</MessageBarBody></MessageBar>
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

  // While more can be loaded, an empty result so far says nothing about the period.
  const moreToLoad = Boolean(results?.last.moreAvailable && results.last.nextCursor);
  const shownState = results && results.messages.length > 0 ? 'content' : moreToLoad ? undefined : results?.firstState;
  const coverageReasons = (results?.last.coverage.reasons ?? []).filter((reasonCode) => COVERAGE_REASON_KEYS.has(reasonCode));

  return (
    <div className={styles.page}>
      {header}
      {/* Reads are scoped by the period and person chosen, never by the administrator's report filter. */}
      <GlobalFilterBar note={t('conversationContent.globalFilterNote')} />
      {status.policy && <PolicyPanel policy={status.policy} />}

      <Card>
        <div className={styles.form}>
          <Field label={t('conversationContent.form.from')}>
            <Input type="date" value={from} onChange={(_, data) => setFrom(data.value)} />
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
          <Field label={t('conversationContent.form.reason')} required>
            <Select value={reason} onChange={(_, data) => setReason(data.value as ConversationReadReason | '')}>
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
          <Button appearance="primary" icon={<Search16Regular />} onClick={search} disabled={searching || !reason}>
            {t('conversationContent.form.submit')}
          </Button>
        </div>
        <Text size={200} className={styles.muted}>{t('conversationContent.form.periodHint')}</Text>
        {!namesVisible && <Text size={200} className={styles.muted}>{t('conversationContent.form.personHidden')}</Text>}
      </Card>

      {searchError && <MessageBar intent="error"><MessageBarBody>{searchError}</MessageBarBody></MessageBar>}
      {searching && !results && <Spinner label={t('conversationContent.results.loading')} />}

      {results && (
        <div className={styles.messages} aria-live="polite">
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
          {shownState === 'noActivity' && (
            <MessageBar intent="info">
              <MessageBarBody>
                {t(results.request.userPrincipalName ? 'conversationContent.results.noActivityPerson' : 'conversationContent.results.noActivity')}
              </MessageBarBody>
            </MessageBar>
          )}
          {shownState === 'unavailable' && (
            <MessageBar intent="warning"><MessageBarBody>{t('conversationContent.results.unavailable')}</MessageBarBody></MessageBar>
          )}
          {results.messages.length > 0 && (
            <>
              <Text>
                {t(plural(results.messages.length, 'conversationContent.results.shown.one', 'conversationContent.results.shown.other'), {
                  count: formatNumber(results.messages.length),
                })}
              </Text>
              {results.messages.map((message) => (
                <MessageCard key={message.interactionId} message={message} />
              ))}
            </>
          )}
          {results.last.moreAvailable && results.last.nextCursor && (
            <div>
              <Button icon={<ArrowDown16Regular />} onClick={loadMore} disabled={searching}>
                {t('conversationContent.results.loadMore')}
              </Button>
              <Text block size={200} className={styles.muted}>{t('conversationContent.results.pagingNote')}</Text>
            </div>
          )}
          {results.auditIds.length > 0 && (
            <Text size={200} className={styles.muted}>
              {t('conversationContent.results.auditReference', { auditId: formatList(results.auditIds.map(String)) })}
            </Text>
          )}
        </div>
      )}
    </div>
  );
}
