import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useInRouterContext, useSearchParams } from 'react-router-dom';
import {
  makeStyles,
  tokens,
  Title3,
  Body1,
  Text,
  Button,
  Card,
  Tab,
  TabList,
  Tooltip,
  MessageBar,
  MessageBarBody,
  Link,
  Accordion,
  AccordionHeader,
  AccordionItem,
  AccordionPanel,
  type SelectTabEventHandler,
} from '@fluentui/react-components';
import { ArrowDownload16Regular, Clock20Regular, PeopleList20Regular } from '@fluentui/react-icons';
import {
  fetchAdoptionAvailability,
  fetchAdoptionFilters,
  fetchAdoptionSql,
  fetchAdoptionSummary,
  rebuildAdoption,
  canRetryAdoptionRequest,
  adoptionFailure,
  adoptionFailureText,
  AdoptionRequestError,
  AdoptionGenerationChangedError,
  workbookExportUrl,
  type AdoptionFailure,
} from '../api/copilotAdoptionApi';
import type {
  AccountabilityRollupRow,
  AdoptionProgress,
  AdoptionFilterOptions,
  CopilotAdoptionAvailability,
  CopilotAdoptionSummary,
} from '../types/copilotAdoption';
import { UNSCOPED_SECTIONS } from '../types/copilotAdoption';
import AdoptionLoadingCard, { type OptionalAdoptionLoad } from '../components/copilotAdoption/AdoptionLoadingCard';
import SqlPopover from '../components/SqlPopover';
import TimeSeriesChart from '../components/charts/TimeSeriesChart';
import CategoryBarChart from '../components/charts/CategoryBarChart';
import DonutChart from '../components/charts/DonutChart';
import TreemapChart from '../components/charts/TreemapChart';
import StackedAreaChart from '../components/charts/StackedAreaChart';
import GaugeRing, { bandTone, describeBands } from '../components/charts/GaugeRing';
import RadarChart from '../components/charts/RadarChart';
import AdoptionFunnel from '../components/copilotAdoption/AdoptionFunnel';
import { ScoreSettingsBanner, ScoreSettingsMethodNote } from '../components/copilotAdoption/ScoreSettingsNotice';
import LicensedUsersPanel from '../components/copilotAdoption/LicensedUsersPanel';
import CoworkPanel from '../components/copilotAdoption/CoworkPanel';
import OpportunitiesPanel from '../components/copilotAdoption/OpportunitiesPanel';
import HabitStrip from '../components/copilotAdoption/HabitStrip';
import IntensityScatter from '../components/copilotAdoption/IntensityScatter';
import ActionPlan from '../components/copilotAdoption/ActionPlan';
import MeetingWorkload from '../components/copilotAdoption/MeetingWorkload';
import AgentsPanel from '../components/copilotAdoption/AgentsPanel';
import UnlicensedPanel from '../components/copilotAdoption/UnlicensedPanel';
import ResourceTypesPanel from '../components/copilotAdoption/ResourceTypesPanel';
import EmailDomainPanel from '../components/copilotAdoption/EmailDomainPanel';
import LeadershipComparisonCard from '../components/copilotAdoption/LeadershipComparisonCard';
import MicrosoftReportFigures from '../components/copilotAdoption/MicrosoftReportFigures';
import SeatLicenceTable from '../components/copilotAdoption/SeatLicenceTable';
import { ConcentrationBar, CombinedSegmentTable } from '../components/copilotAdoption/CombinedViews';
import InfoTip from '../components/shared/InfoTip';
import PrintButton from '../components/shared/PrintButton';
import { PRINT_ROW_LIMIT } from '../components/shared/printPreparation';
import { serverPlaceholderText } from '../components/shared/serverPlaceholder';
import DismissibleWarnings from '../components/shared/DismissibleWarnings';
import WorkloadCoverageNotice from '../components/copilotAdoption/WorkloadCoverageNotice';
import AdoptionPeriodControl, { periodLabel, type FixedPeriod } from '../components/copilotAdoption/AdoptionPeriodControl';
import SeatHolderTimeSavedModel from '../components/copilotAdoption/SeatHolderTimeSavedModel';
import PiiHiddenNote from '../components/shared/PiiHiddenNote';
import { SegmentTable, BAND_COLOUR_LIST, PRIVACY_FLOOR, SmallestGroupWithheldNote, FewPeopleDash } from '../components/copilotAdoption/adoptionShared';
import { ManagerModellingLine, hasManagerModelling } from '../components/copilotAdoption/ManagerModelling';
import { KpiGrid, formatCount, formatDate, formatPct, weightSharePct } from '../components/shared/KpiGrid';
import type { KpiDefinition } from '../components/shared/KpiGrid';
import { activeLocale, formatList, formatNumber, plural, useT, useTNode, type TFunction, type TranslationKey } from '../i18n';
import {
  adoptionBandLabel,
  availabilityMessages,
  copilotAdoptionWarningIdentity,
  copilotAdoptionWarningText,
  incompleteDatasetText,
  reclaimCaveatText,
  scoreProfileLabel,
} from '../components/copilotAdoption/serverText';
import {
  compactHoursRange,
  projectCoworkTimeSaved,
  projectCoworkAdoption,
  projectLicenceTimeSaved,
  projectSeatHolderTimeSaved,
  timeSavedExportParams,
  useTimeSavedAssumptions,
  type TimeSavedAssumptions,
} from '../components/copilotAdoption/coworkTimeSaved';
import {
  resolveTimeSavedCohort,
  useTimeSavedCohorts,
  type TimeSavedCohorts,
} from '../components/copilotAdoption/timeSavedCohort';
import UserFilterBar from '../components/userFilter/UserFilterBar';
import LinkFilterNotApplied from '../components/userFilter/LinkFilterNotApplied';
import UserFilterPrintSummary from '../components/userFilter/UserFilterPrintSummary';
import GlobalFilterBar from '../components/globalFilter/GlobalFilterBar';
import { describeGlobalFilter } from '../components/globalFilter/describeGlobalFilter';
import {
  describeClause,
  describeUserFilter,
  dimensionLabel,
  joinConditions,
} from '../components/userFilter/describeUserFilter';
import { useUserFilterDimensions } from '../components/userFilter/useUserFilterDimensions';
import {
  EMAIL_DOMAIN_DIMENSION,
  fitsLimits,
  isEmptyFilter,
  parseUserFilter,
  serializeUserFilter,
  singleValueFor,
  withDimensionValue,
} from '../components/userFilter/userFilterModel';
import { notify } from '../components/toast';
import { EMPTY_USER_FILTER, type UserFilter, type UserFilterDimension } from '../types/userFilter';
import { usePortalAccess } from '../access';

function PastRangeNamedListsHiddenNote() {
  const t = useT();
  return (
    <MessageBar intent="info">
      <MessageBarBody>{t('copilotAdoption.server.warning.pastRangeNamedListsHidden')}</MessageBarBody>
    </MessageBar>
  );
}

type AdoptionTab = 'executive' | 'analyst' | 'licensed' | 'cowork' | 'unlicensed' | 'agents' | 'opportunities' | 'method';

/**
 * The Licensed users tab's sections. The list is the tab's purpose and opens first; the seat holders'
 * time-saved model is there for whoever wants it, as the licence estimate sits beside the candidate
 * list rather than above it.
 */
type LicensedSection = 'people' | 'timeSaved';

/** Opens a tab - on the Licensed users tab, at the section that explains the figure. */
type OpenTab = (tab: AdoptionTab, section?: LicensedSection) => void;

type AccountabilityDimensionText = {
  labelKey: TranslationKey;
  aggregateViewKey: TranslationKey;
  safeViewKey: TranslationKey;
};

export const ACCOUNTABILITY_DIMENSION_TEXT: Record<string, AccountabilityDimensionText> = {
  directManager: {
    labelKey: 'copilotAdoption.page.accountability.dimension.directManager.label',
    aggregateViewKey: 'copilotAdoption.page.accountability.aggregateView.directManager',
    safeViewKey: 'copilotAdoption.page.accountability.safeView.directManager',
  },
  department: {
    labelKey: 'copilotAdoption.page.accountability.dimension.department.label',
    aggregateViewKey: 'copilotAdoption.page.accountability.aggregateView.department',
    safeViewKey: 'copilotAdoption.page.accountability.safeView.department',
  },
  country: {
    labelKey: 'copilotAdoption.page.accountability.dimension.country.label',
    aggregateViewKey: 'copilotAdoption.page.accountability.aggregateView.country',
    safeViewKey: 'copilotAdoption.page.accountability.safeView.country',
  },
  office: {
    labelKey: 'copilotAdoption.page.accountability.dimension.office.label',
    aggregateViewKey: 'copilotAdoption.page.accountability.aggregateView.office',
    safeViewKey: 'copilotAdoption.page.accountability.safeView.office',
  },
  company: {
    labelKey: 'copilotAdoption.page.accountability.dimension.company.label',
    aggregateViewKey: 'copilotAdoption.page.accountability.aggregateView.company',
    safeViewKey: 'copilotAdoption.page.accountability.safeView.company',
  },
};

export const ACCOUNTABILITY_EMPTY_SEGMENT_KEYS: Record<string, TranslationKey> = {
  noManager: 'copilotAdoption.page.accountability.empty.noManager',
  noDepartment: 'copilotAdoption.page.accountability.empty.noDepartment',
  noCountry: 'copilotAdoption.page.accountability.empty.noCountry',
  noOffice: 'copilotAdoption.page.accountability.empty.noOffice',
  noCompany: 'copilotAdoption.page.accountability.empty.noCompany',
};

/**
 * The tab strip, in order.
 *
 * Single source of truth so the strip and the print caption cannot drift: the caption names the
 * view on a printout, where the tab strip itself is hidden and the reader has no other way to tell
 * which of the eight views the sheet in their hand is.
 */
const TAB_LABEL_KEYS: Record<AdoptionTab, TranslationKey> = {
  executive: 'copilotAdoption.page.tab.executive',
  analyst: 'copilotAdoption.page.tab.analyst',
  licensed: 'copilotAdoption.page.tab.licensed',
  cowork: 'copilotAdoption.page.tab.cowork',
  unlicensed: 'copilotAdoption.page.tab.unlicensed',
  agents: 'copilotAdoption.page.tab.agents',
  opportunities: 'copilotAdoption.page.tab.opportunities',
  method: 'copilotAdoption.page.tab.method',
};

/** Plain-English names for the sections the server could not narrow to one email domain. */
const UNSCOPED_SECTION_LABEL_KEYS: Record<string, TranslationKey> = {
  usageByApp: 'copilotAdoption.page.unscoped.usageByApp',
  topResourceTypes: 'copilotAdoption.page.unscoped.topResourceTypes',
  weeklyTrend: 'copilotAdoption.page.unscoped.weeklyTrend',
  agents: 'copilotAdoption.page.unscoped.agents',
  purchasedSeats: 'copilotAdoption.page.unscoped.purchasedSeats',
  coworkCredits: 'copilotAdoption.page.unscoped.coworkCredits',
  microsoftReport: 'copilotAdoption.page.unscoped.microsoftReport',
};

/**
 * Lists the tenant-wide sections in a sentence.
 *
 * Says which ones rather than a bare count, because "four sections are tenant-wide" leaves the
 * reader to work out whether the chart in front of them is one of them.
 */
function describeUnscopedSections(t: TFunction, sections: string[]): string {
  const labels = sections.map((s) => {
    const key = UNSCOPED_SECTION_LABEL_KEYS[s];
    return key ? t(key) : s;
  });
  return new Intl.ListFormat(activeLocale(), { style: 'long', type: 'conjunction' }).format(labels);
}

/**
 * Whether the server left a section out because the administrator's report filter applies, so the page
 * says so rather than showing it empty, as if nothing had been measured.
 */
function isWithheld(summary: CopilotAdoptionSummary, section: string): boolean {
  return (summary.withheldSections ?? []).includes(section);
}

function hasTrendGaps(series: { points: { value: number | null }[] }[]): boolean {
  return series.some((s) => s.points.some((p) => p.value === null));
}

/** Whether the server left out a week because fewer than five people are behind it (#844). */
function hasWithheldPoints(series: { points: { withheld?: boolean }[] }[]): boolean {
  return series.some((s) => s.points.some((p) => p.withheld));
}

const MICROSOFT_COPILOT_USAGE_REPORT_FAQ_URL =
  'https://learn.microsoft.com/en-us/microsoft-365/admin/activity-reports/microsoft-365-copilot-usage?view=o365-worldwide#whats-the-difference-between-the-user-activity-table-and-audit-log';
const MICROSOFT_COPILOT_USAGE_REPORT_API_URL =
  'https://learn.microsoft.com/en-us/microsoft-365/copilot/extensibility/api/admin-settings/reports/copilotreportroot-getmicrosoft365copilotusageuserdetail';

const useStyles = makeStyles({
  header: {
    display: 'flex',
    flexDirection: 'column',
  },
  // One row under the title: the reporting period on the left, what can be done with the report on
  // the right. Wraps as a whole on a narrow window rather than squeezing the buttons' labels.
  toolbar: {
    display: 'flex',
    alignItems: 'flex-start',
    justifyContent: 'space-between',
    flexWrap: 'wrap',
    gap: '12px',
    marginTop: '16px',
  },
  actions: {
    display: 'flex',
    alignItems: 'center',
    gap: '8px',
    flexShrink: 0,
    whiteSpace: 'nowrap',
  },
  intro: {
    marginTop: '8px',
    maxWidth: '780px',
  },
  // Paper only - see the `data-print` contract in index.css. The filter controls and the tab strip
  // are both hidden when printing, which would otherwise leave a printout that does not say which
  // view, which period or which email domain it is a report of.
  printScope: {
    display: 'none',
    marginTop: '8px',
    color: tokens.colorNeutralForeground2,
  },
  subTabs: {
    marginTop: '16px',
  },
  tabList: {
    flexWrap: 'wrap',
  },
  // The Licensed users tab's own sections, styled as the Licence opportunities tab's.
  sectionNav: {
    marginBottom: '12px',
    borderBottomWidth: '1px',
    borderBottomStyle: 'solid',
    borderBottomColor: tokens.colorNeutralStroke2,
  },
  stack: {
    display: 'flex',
    flexDirection: 'column',
    gap: '16px',
    marginTop: '16px',
  },
  twoUp: {
    display: 'grid',
    gridTemplateColumns: 'repeat(auto-fit, minmax(min(320px, 100%), 1fr))',
    gap: '16px',
  },
  sectionHead: {
    display: 'flex',
    alignItems: 'baseline',
    gap: '12px',
    marginTop: '12px',
    paddingBottom: '6px',
    borderBottomWidth: '2px',
    borderBottomStyle: 'solid',
    borderBottomColor: tokens.colorBrandStroke1,
  },
  sectionIndex: {
    color: tokens.colorBrandForeground1,
    fontVariantNumeric: 'tabular-nums',
  },
  cardHead: {
    display: 'flex',
    alignItems: 'flex-start',
    justifyContent: 'space-between',
    gap: '12px',
  },
  cardTools: {
    display: 'flex',
    alignItems: 'center',
    gap: '4px',
    flexShrink: 0,
  },
  muted: {
    color: tokens.colorNeutralForeground3,
  },
  cardBody: {
    marginTop: '10px',
  },
  gauges: {
    display: 'flex',
    flexWrap: 'wrap',
    gap: '28px',
    justifyContent: 'space-around',
    alignItems: 'flex-start',
  },
  method: {
    display: 'flex',
    flexDirection: 'column',
    gap: '8px',
    color: tokens.colorNeutralForeground2,
    maxWidth: '860px',
  },
  formula: {
    fontFamily: tokens.fontFamilyMonospace,
    fontSize: '12px',
    lineHeight: '18px',
    backgroundColor: tokens.colorNeutralBackground3,
    borderRadius: tokens.borderRadiusSmall,
    padding: '10px 12px',
    whiteSpace: 'pre-wrap',
    color: tokens.colorNeutralForeground1,
  },
  skuTable: {
    width: '100%',
    borderCollapse: 'collapse',
  },
  skuCell: {
    padding: '6px 10px',
    borderBottomWidth: '1px',
    borderBottomStyle: 'solid',
    borderBottomColor: tokens.colorNeutralStroke3,
    textAlign: 'left',
  },
});

/**
 * The numbered heading that opens each act of a view ("1. Where we stand").
 *
 * One component rather than seven copies of the markup, because each heading also carries the page
 * break that makes the printed report readable: every act starts a fresh sheet, and no heading is
 * left stranded at the foot of a page with its content overleaf. Act 1 deliberately does not break
 * - it belongs with the KPI tiles on the report's front page.
 */
function SectionHead({ index, title, blurb }: { index: number; title: string; blurb: string }) {
  const styles = useStyles();
  return (
    <div className={styles.sectionHead} data-print={index === 1 ? 'keep-with-next' : 'page-break'}>
      <Text weight="semibold" size={500}>
        <span className={styles.sectionIndex}>{index}.</span> {title}
      </Text>
      <Text size={200} className={styles.muted}>
        {blurb}
      </Text>
    </div>
  );
}

/**
 * The Copilot Adoption area.
 *
 * Answers the two questions that decide Copilot spend: which licensed users are not getting value
 * from their seat (as a graded score, not a yes/no), and which unlicensed heavy Microsoft 365 users
 * have the strongest case for one. Both lists export to CSV so they can be handed to department
 * leads or attached to a licence request.
 *
 * Deliberately built for an executive reader: every headline number has its definition on the page,
 * the segment breakdowns show absolute counts next to percentages, and the "How these numbers are
 * calculated" tab spells out the formula and the exact SKUs that were counted as Copilot seats -
 * because the first question anyone asks about a number like this is "where did that come from?".
 *
 * Inside the portal the page keeps its user filter in the address (`?filter=`), so a filtered view
 * is a link that can be bookmarked or sent to a colleague. Rendered outside a router - in a test -
 * it simply holds the filter in state.
 */
export default function CopilotAdoptionPage() {
  return useInRouterContext() ? <RoutedCopilotAdoptionPage /> : <CopilotAdoptionView />;
}

/** The URL parameter the page's user filter is kept in, in its wire form. */
export const USER_FILTER_URL_PARAM = 'filter';

function RoutedCopilotAdoptionPage() {
  const [params, setParams] = useSearchParams();
  // The address is the source of truth: opening a different ?filter= link while already on the page
  // changes the location without remounting it, and the page must follow.
  const raw = params.get(USER_FILTER_URL_PARAM);
  const userFilter = useMemo(() => parseUserFilter(raw), [raw]);

  const onUserFilterChange = useCallback(
    (filter: UserFilter) => {
      setParams(
        (current) => {
          const next = new URLSearchParams(current);
          const serialized = serializeUserFilter(filter);
          if (serialized) next.set(USER_FILTER_URL_PARAM, serialized);
          else next.delete(USER_FILTER_URL_PARAM);
          return next;
        },
        // Replaced, not pushed: every condition added would otherwise be a Back-button stop.
        { replace: true },
      );
    },
    [setParams],
  );

  return <CopilotAdoptionView userFilter={userFilter} onUserFilterChange={onUserFilterChange} />;
}

function CopilotAdoptionView({
  userFilter: controlledFilter,
  onUserFilterChange,
}: {
  /** The filter, when something outside owns it - the address. Held in state here otherwise. */
  userFilter?: UserFilter;
  onUserFilterChange?: (filter: UserFilter) => void;
}) {
  const styles = useStyles();
  const t = useT();
  const tNode = useTNode();
  const access = usePortalAccess();
  const canSeePii = access.seePii;

  const [availability, setAvailability] = useState<CopilotAdoptionAvailability | null>(null);
  const [availabilityError, setAvailabilityError] = useState<AdoptionFailure | null>(null);
  const [availabilityRetryable, setAvailabilityRetryable] = useState(false);
  const [availabilityChecking, setAvailabilityChecking] = useState(true);
  const [availabilityAttempt, setAvailabilityAttempt] = useState(0);
  const [windowDays, setWindowDays] = useState(28);
  // A period with explicit dates - last calendar month or quarter, or the reader's own range. Null for
  // a rolling window, which ends today. `windowDays` keeps the last rolling window chosen meanwhile.
  const [fixedPeriod, setFixedPeriod] = useState<FixedPeriod | null>(null);
  const dateRange = fixedPeriod?.range ?? null;
  // Who every visual on the page describes: conditions on people's Entra ID attributes and custom
  // organisations - email domain included - or no conditions for the whole tenant.
  //
  // A page-wide filter rather than a per-panel one: "how is the business we acquired doing" or "how
  // is the EMEA sales organisation doing" is a question about the whole report, not about one table.
  // The server re-scores the cached analysis for the people the filter matches, so the figures are
  // recomputed rather than merely hidden.
  const [ownFilter, setOwnFilter] = useState<UserFilter>(EMPTY_USER_FILTER);
  const requestedUserFilter = controlledFilter ?? ownFilter;
  const userFilter = canSeePii ? requestedUserFilter : EMPTY_USER_FILTER;
  const setUserFilter = useCallback(
    (next: UserFilter) => {
      if (controlledFilter === undefined) setOwnFilter(next);
      onUserFilterChange?.(next);
    },
    [controlledFilter, onUserFilterChange],
  );
  const userFilterParam = serializeUserFilter(userFilter);
  const userFilterScope = userFilterParam ?? '';
  const scopeKey = `${windowDays}::${dateRange?.from ?? 'rolling'}::${dateRange?.to ?? 'rolling'}::${userFilterScope}`;
  const selectedEmailDomain = singleValueFor(userFilter, EMAIL_DOMAIN_DIMENSION);
  const selectEmailDomain = (domain: string | null) => {
    const next = withDimensionValue(userFilter, EMAIL_DOMAIN_DIMENSION, domain);
    // Adding the domain to every OR group can take a long filter past what the server accepts.
    // Refused here with the reason, rather than sent and answered with an error page.
    if (!fitsLimits(next)) {
      notify(t('userFilter.editor.tooLong'), 'warning');
      return;
    }
    setUserFilter(next);
  };
  const { list: filterDimensions } = useUserFilterDimensions(canSeePii);
  const [tab, setTab] = useState<AdoptionTab>('executive');
  // The licensed-user list is nothing but named people. The Cowork and opportunities tabs keep their
  // aggregate sections for a reader without See PII and hide only their lists (see those panels).
  const visibleTabs = (Object.keys(TAB_LABEL_KEYS) as AdoptionTab[]).filter((value) => canSeePii || value !== 'licensed');
  // Set when the user drills through from the enablement plan, so the licensed-user list they land
  // on is pre-filtered to exactly the group the plan counted. Cleared when they choose a tab
  // themselves - otherwise a filter they never asked for reappears every time they come back.
  const [drillAction, setDrillAction] = useState<string | undefined>(undefined);
  const [licensedSection, setLicensedSection] = useState<LicensedSection>('people');

  const [summary, setSummary] = useState<CopilotAdoptionSummary | null>(null);
  const [summaryLoading, setSummaryLoading] = useState(true);
  const [summaryError, setSummaryError] = useState<AdoptionFailure | null>(null);
  const [summaryRetryable, setSummaryRetryable] = useState(false);
  const [progress, setProgress] = useState<AdoptionProgress | null>(null);
  const [loadRequest, setLoadRequest] = useState<{ attempt: number; after?: string; rebuild?: boolean }>({ attempt: 0 });
  const [cooldownUntil, setCooldownUntil] = useState(0);
  const [now, setNow] = useState(Date.now());
  const [filterOptions, setFilterOptions] = useState<AdoptionFilterOptions | null>(null);
  const [sql, setSql] = useState<Record<string, string> | null>(null);
  const [filtersLoad, setFiltersLoad] = useState<OptionalAdoptionLoad>({ state: 'pending' });
  const [sqlLoad, setSqlLoad] = useState<OptionalAdoptionLoad>({ state: 'pending' });
  const [filtersAttempt, setFiltersAttempt] = useState(0);
  const [sqlAttempt, setSqlAttempt] = useState(0);
  const [listLoading, setListLoading] = useState(false);
  const [generationMismatch, setGenerationMismatch] = useState(false);
  const [dismissedStatusKey, setDismissedStatusKey] = useState<string | null>(null);
  const lastSummaryScope = useRef<string | null>(null);
  const lastRebuildAttempt = useRef(-1);
  const autoReconciled = useRef(false);
  // The reader's own time-saved figures, if any, so the Excel report models the hours on screen.
  const timeSaved = useTimeSavedAssumptions(summary);

  // Keyed on the attempt alone, never on the language: asking again on a language switch reloaded the
  // whole report behind it. A failure stays on screen, in whichever language is being read, until a
  // later check succeeds; its retry button is disabled while that check runs.
  useEffect(() => {
    let cancelled = false;
    const controller = new AbortController();
    setAvailabilityChecking(true);
    fetchAdoptionAvailability(controller.signal)
      .then((a) => {
        if (cancelled) return;
        setAvailability(a);
        setAvailabilityError(null);
      })
      .catch((e: unknown) => {
        if (!cancelled) {
          setAvailabilityError(adoptionFailure(e, 'copilotAdoption.page.errors.checkAvailability'));
          setAvailabilityRetryable(canRetryAdoptionRequest(e));
        }
      })
      .finally(() => {
        if (!cancelled) setAvailabilityChecking(false);
      });
    return () => {
      cancelled = true;
      controller.abort();
    };
  }, [availabilityAttempt]);

  useEffect(() => {
    if (cooldownUntil <= Date.now()) return;
    const timer = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(timer);
  }, [cooldownUntil]);

  const onGenerationChanged = useCallback(() => {
    if (autoReconciled.current) {
      setGenerationMismatch(true);
      return false;
    }
    autoReconciled.current = true;
    setLoadRequest(request => ({ attempt: request.attempt + 1 }));
    return true;
  }, []);

  useEffect(() => {
    if (!availability?.available) {
      setSummaryLoading(false);
      return;
    }

    let cancelled = false;
    const controller = new AbortController();
    // Keyed on the WHOLE scope, not just the period. Leaving a stale summary in place while a new
    // scope loads kept the Excel button pointing at one population and enabled against another -
    // and if the new request then failed, the page went on rendering the previous organisation's
    // figures underneath a heading naming the newly selected one.
    const sameScope = lastSummaryScope.current === scopeKey;
    const startRebuild = loadRequest.rebuild && loadRequest.after && sameScope
      && lastRebuildAttempt.current !== loadRequest.attempt;
    if (loadRequest.rebuild) lastRebuildAttempt.current = loadRequest.attempt;
    if (!sameScope) {
      setSummary(null);
      autoReconciled.current = false;
    }
    setGenerationMismatch(false);
    setSummaryLoading(true);
    setSummaryError(null);
    setProgress(null);
    setFilterOptions(null);
    setSql(null);
    setFiltersLoad({ state: 'pending' });
    setSqlLoad({ state: 'pending' });

    const load = async () => {
      if (startRebuild && loadRequest.after) {
        const replacement = await rebuildAdoption(
          windowDays, loadRequest.after, controller.signal, userFilterScope || null, dateRange,
        );
        if (!cancelled && replacement.progress) setProgress(replacement.progress);
        if (cancelled) return null;
      }
      return fetchAdoptionSummary(windowDays, undefined, controller.signal, null, userFilterScope || null, dateRange, {
        after: sameScope ? loadRequest.after : undefined,
        onProgress: update => { if (!cancelled) setProgress(update); },
      });
    };
    load()
      .then((s) => {
        if (!cancelled && s) {
          lastSummaryScope.current = scopeKey;
          setSummary(s);
          setProgress(s.diagnostics?.progress ?? null);
        }
      })
      .catch((e: unknown) => {
        if (cancelled || controller.signal.aborted) return;
        setSummaryError(adoptionFailure(e, 'copilotAdoption.page.errors.loadSummary'));
        setSummaryRetryable(canRetryAdoptionRequest(e));
        if (e instanceof AdoptionRequestError && e.retryAfterSeconds > 0) {
          setNow(Date.now());
          setCooldownUntil(Date.now() + e.retryAfterSeconds * 1000);
        }
      })
      .finally(() => {
        if (!cancelled) setSummaryLoading(false);
      });

    return () => {
      cancelled = true;
      controller.abort();
    };
  }, [availability, windowDays, dateRange, userFilterScope, scopeKey, loadRequest]);

  const generationId = summary?.diagnostics?.generationId;

  useEffect(() => {
    if (!summary || summaryLoading) return;
    let cancelled = false;
    const controller = new AbortController();
    setFiltersLoad({ state: 'running' });
    setFilterOptions(null);
    fetchAdoptionFilters(windowDays, undefined, controller.signal, dateRange, { generationId })
      .then((f) => {
        if (!cancelled) {
          setFilterOptions(f);
          setFiltersLoad({ state: 'loaded' });
        }
      })
      .catch((e: unknown) => {
        if (cancelled || controller.signal.aborted) return;
        if (e instanceof AdoptionGenerationChangedError && onGenerationChanged()) return;
        setFiltersLoad({
          state: 'failed',
          error: adoptionFailure(e, 'copilotAdoption.loading.state.failed'),
          retryable: canRetryAdoptionRequest(e),
        });
      });
    return () => { cancelled = true; controller.abort(); };
  }, [summary, summaryLoading, generationId, windowDays, dateRange, filtersAttempt, onGenerationChanged]);

  useEffect(() => {
    if (!summary || summaryLoading) return;
    let cancelled = false;
    const controller = new AbortController();
    setSqlLoad({ state: 'running' });
    setSql(null);
    fetchAdoptionSql(windowDays, undefined, controller.signal, dateRange, { generationId })
      .then((s) => {
        if (!cancelled) { setSql(s); setSqlLoad({ state: 'loaded' }); }
      })
      .catch((e: unknown) => {
        if (cancelled || controller.signal.aborted) return;
        if (e instanceof AdoptionGenerationChangedError && onGenerationChanged()) return;
        setSqlLoad({
          state: 'failed',
          error: adoptionFailure(e, 'copilotAdoption.loading.state.failed'),
          retryable: canRetryAdoptionRequest(e),
        });
      });
    return () => { cancelled = true; controller.abort(); };
  }, [summary, summaryLoading, generationId, windowDays, dateRange, sqlAttempt, onGenerationChanged]);

  const cooldownSeconds = Math.max(0, Math.ceil((cooldownUntil - now) / 1000));
  const hasFailedAnalysis = summary?.diagnostics?.steps.some(step => step.failed) ?? false;
  const canRetryFailedAnalysis = hasFailedAnalysis && summary?.diagnostics?.canRetryFailedStages !== false;
  const statusKey = JSON.stringify([scopeKey, loadRequest.attempt, progress?.generationId ?? generationId ?? null]);
  const canDismissStatus = !!summary && lastSummaryScope.current === scopeKey
    && !summaryLoading && !summaryError && !hasFailedAnalysis && !generationMismatch
    && !progress?.steps.some(step => step.state === 'failed')
    && filtersLoad.state === 'loaded' && !filtersLoad.error
    && sqlLoad.state === 'loaded' && !sqlLoad.error;
  const reportBusy = summaryLoading || listLoading
    || filtersLoad.state === 'running' || filtersLoad.state === 'pending'
    || sqlLoad.state === 'running' || sqlLoad.state === 'pending';
  const retryAnalysis = () => {
    if (!generationId || summaryLoading || cooldownSeconds > 0) return;
    setNow(Date.now());
    setCooldownUntil(Date.now() + 60_000);
    setSummaryLoading(true);
    autoReconciled.current = false;
    setLoadRequest(request => ({ attempt: request.attempt + 1, after: generationId, rebuild: true }));
  };

  const onTabSelect: SelectTabEventHandler = (_e: unknown, data: { value: unknown }) => {
    setDrillAction(undefined);
    setTab(data.value as AdoptionTab);
  };

  useEffect(() => {
    if (!canSeePii && tab === 'licensed') {
      setTab('executive');
    }
  }, [canSeePii, tab]);

  const drillToAction = (code: string) => {
    setDrillAction(code);
    setLicensedSection('people');
    setTab('licensed');
  };

  const showLicensedDetails = () => {
    setDrillAction(undefined);
    setLicensedSection('people');
    setTab('licensed');
  };

  const showOpportunityDetails = () => {
    setDrillAction(undefined);
    setTab('opportunities');
  };

  /**
   * Where a headline tile's link takes the reader - the tab that explains the figure, and on the
   * Licensed users tab the section that does: the seat holders' time saved is not the list.
   */
  const openTab = (next: AdoptionTab, section?: LicensedSection) => {
    setDrillAction(undefined);
    if (next === 'licensed') setLicensedSection(section ?? 'people');
    setTab(next);
  };

  const periodName = periodLabel(t, windowDays, fixedPeriod);
  // The Licensed users tab is split into the list and the seat holders' time saved only when there is
  // a time-saved estimate to show; otherwise it is the list alone, as before.
  const seatTimeSectioned = !!summary && projectSeatHolderTimeSaved(summary.seatHolderTimeSavedEstimate, timeSaved.assumptions) !== null;

  return (
    <div>
      <div className={styles.header}>
        <Title3>{t('copilotAdoption.page.title')}</Title3>
        <Body1 block className={styles.intro}>{t('copilotAdoption.page.intro')}</Body1>
      </div>

      <div className={styles.toolbar} data-print="hide">
        <AdoptionPeriodControl
          windowDays={windowDays}
          fixed={fixedPeriod}
          onRollingChange={(days) => {
            setWindowDays(days);
            setFixedPeriod(null);
          }}
          onFixedChange={setFixedPeriod}
        />

        {availability?.available && (
          <div className={styles.actions}>
            <PrintButton
              disabled={!summary || reportBusy}
              tooltip={t('copilotAdoption.page.controls.printTooltip', {
                v0: t(TAB_LABEL_KEYS[tab]),
                limit: formatCount(PRINT_ROW_LIMIT),
              })}
            />
            <Tooltip
              relationship="description"
              content={
                summary && !reportBusy
                  ? t(canSeePii ? 'copilotAdoption.page.controls.excelTooltipReady' : 'copilotAdoption.page.controls.excelTooltipReadyNoPii')
                  : t('copilotAdoption.page.controls.excelTooltipLoading')
              }
            >
              {/* Disabled until the summary is in. The export is an <a href> download, so it cannot poll:
                  clicking it before the analysis is cached makes the browser wait out the whole run, which
                  on a large tenant is longer than the platform allows. See issue #360. */}
              <Button
                appearance="primary"
                icon={<ArrowDownload16Regular />}
                as="a"
                href={
                  summary && !reportBusy
                    ? workbookExportUrl(windowDays, undefined, null, timeSavedExportParams(timeSaved), userFilterParam, ...(dateRange ? [dateRange] as const : []))
                    : undefined
                }
                disabled={!summary || reportBusy}
              >{t('copilotAdoption.page.controls.excelReport')}</Button>
            </Tooltip>
          </div>
        )}
      </div>

      {availability?.available && (
        <div className={styles.printScope} data-print="only">
          <Text size={200}>
            {t(TAB_LABEL_KEYS[tab])}
            {' \u00b7 '}
            {periodName}
            {summary && <> {t('copilotAdoption.page.print.dateRange', { v0: formatDate(summary.fromUtc), v1: formatDate(summary.toUtc) })}</>}
            {' \u00b7 '}
            {isEmptyFilter(userFilter) && !summary?.globalFilter
              ? t('copilotAdoption.page.print.everyone')
              : t('copilotAdoption.page.print.filtered')}
            {summary && <> · {t('copilotAdoption.page.print.generatedDate', { v0: formatDate(summary.generatedUtc) })}</>}
          </Text>
        </div>
      )}

      {/* The administrator's conditions sit directly above the reader's own, so the two read as one
          filter in two parts: the locked half and the half the reader controls. Shown to every reader:
          it narrows their figures whether or not they may add a filter of their own. */}
      <GlobalFilterBar />

      {/* A shared link's filter dropped for a reader without See PII is said, not silently replaced. */}
      <LinkFilterNotApplied requested={requestedUserFilter} />

      {availability?.available && canSeePii && (
        <>
          <UserFilterBar filter={userFilter} onChange={setUserFilter} echoNames={summary?.userFilter?.dimensionNames} />
          <UserFilterPrintSummary
            filter={userFilter}
            echo={summary?.userFilter}
            dimensions={filterDimensions?.dimensions}
            withinGlobalFilter={!!summary?.globalFilter}
          />
        </>
      )}

      {availabilityError && (
        <MessageBar intent="error" style={{ marginTop: '16px' }}>
          <MessageBarBody>
            {adoptionFailureText(t, availabilityError)}
            {availabilityRetryable && (
              <Button disabled={availabilityChecking} onClick={() => setAvailabilityAttempt(attempt => attempt + 1)}>
                {t('copilotAdoption.loading.retryRequest')}
              </Button>
            )}
          </MessageBarBody>
        </MessageBar>
      )}

      {availability && !availability.available && (
        <MessageBar intent="info" style={{ marginTop: '16px' }}>
          <MessageBarBody>{t('copilotAdoption.page.unavailable.message')}<ul style={{ margin: '6px 0 0 0', paddingInlineStart: '20px' }}>
              {availabilityMessages(t, availability).map((m) => (
                <li key={m}>{m}</li>
              ))}
            </ul>
          </MessageBarBody>
        </MessageBar>
      )}

      {availability?.available && (
        <>
          {availability.messages.length > 0 && (
            <DismissibleWarnings messages={availabilityMessages(t, availability)} style={{ marginTop: '16px' }} />
          )}

          <div className={styles.subTabs} data-print="hide">
            <TabList className={styles.tabList} selectedValue={tab} onTabSelect={onTabSelect}>
              {visibleTabs.map((value) => (
                <Tab key={value} value={value}>
                  {t(TAB_LABEL_KEYS[value])}
                </Tab>
              ))}
            </TabList>
          </div>

          {(!canDismissStatus || dismissedStatusKey !== statusKey) && (
            <AdoptionLoadingCard
              progress={progress}
              busy={summaryLoading}
              keepingReport={!!summary}
              error={summaryError}
              filters={filtersLoad}
              sql={sqlLoad}
              onCheckAgain={(summaryError && summaryRetryable) || generationMismatch
                ? () => {
                  autoReconciled.current = false;
                  setGenerationMismatch(false);
                  // Reads the report as it stands, never "the replacement for" an earlier one: after a failed retry, asking
                  // for that replacement again only ever repeated its failure.
                  setLoadRequest(request => ({ attempt: request.attempt + 1 }));
                } : undefined}
              onRebuild={canRetryFailedAnalysis && generationId ? retryAnalysis : undefined}
              onRetryFilters={() => setFiltersAttempt(attempt => attempt + 1)}
              onRetrySql={() => setSqlAttempt(attempt => attempt + 1)}
              cooldownSeconds={cooldownSeconds}
              onDismiss={canDismissStatus ? () => setDismissedStatusKey(statusKey) : undefined}
            />
          )}

          {summary && (
            <div className={styles.stack} data-print="flow" inert={summaryLoading || undefined}>
              <WorkloadCoverageNotice coverage={summary.dataSources.workloadCoverage} />
              {summary.figuresIncomplete && (
                <MessageBar intent="error">
                  <MessageBarBody>
                    {summary.incompleteReasons.length > 0
                      ? tNode('copilotAdoption.page.incomplete.messageWithReasons', {
                          warning: <strong>{t('copilotAdoption.page.incomplete.warning')}</strong>,
                          reasons: formatList(summary.incompleteReasons.map((reason) => incompleteDatasetText(t, reason))),
                        })
                      : tNode('copilotAdoption.page.incomplete.message', {
                          warning: <strong>{t('copilotAdoption.page.incomplete.warning')}</strong>,
                        })}
                  </MessageBarBody>
                </MessageBar>
              )}

              {summary.warnings.length > 0 && (
                <DismissibleWarnings
                  messages={summary.warnings.map((warning, index) =>
                    copilotAdoptionWarningText(t, summary.warningDetails?.[index], warning))}
                  identities={summary.warnings.map((warning, index) =>
                    copilotAdoptionWarningIdentity(summary.warningDetails?.[index], warning))}
                />
              )}

              {/* Stated on screen, every time. A dashboard silently showing one subsidiary - or one
                  department - is the fastest way to get a licence decision wrong, and the filter bar
                  is easy to miss once the page has scrolled. */}
              {isNarrowed(summary) && (
                <FilterBanner
                  summary={summary}
                  dimensions={filterDimensions?.dimensions}
                  onClear={() => setUserFilter(EMPTY_USER_FILTER)}
                />
              )}

              {/* Every tab, every reader: a customised score changes who counts as a Champion (#683, #684). */}
              <ScoreSettingsBanner options={summary.options} />

              {tab === 'executive' &&
                (summary.licensedUsers === 0 && !summary.figuresIncomplete && !isNarrowed(summary) ? (
                  // Only a GENUINE zero means "nothing set up yet". When the licence queries timed out the
                  // count also degrades to zero, and showing the first-run screen then tells a tenant with
                  // thousands of seats that it has none at all.
                  //
                  // A domain filter is the same trap one level down: an acquired business using Copilot
                  // Chat with no seats of its own is precisely what this view exists to find, and telling
                  // the reader who just went looking for it that "licence data has not been imported" is
                  // both wrong and the opposite of the finding.
                  <FirstRunState summary={summary} />
                ) : (
                  <ExecutiveTab
                    summary={summary}
                    onDrillToAction={canSeePii ? drillToAction : undefined}
                    onShowLicensedDetails={showLicensedDetails}
                    onShowOpportunityDetails={showOpportunityDetails}
                    onOpenTab={openTab}
                    selectedEmailDomain={selectedEmailDomain}
                    onSelectEmailDomain={canSeePii ? selectEmailDomain : undefined}
                    canSeePii={canSeePii}
                  />
                ))}

              {tab === 'analyst' && (
                <AnalystTab
                  summary={summary}
                  sql={sql}
                  onDrillToAction={canSeePii ? drillToAction : undefined}
                  onOpenTab={openTab}
                  selectedEmailDomain={selectedEmailDomain}
                  onSelectEmailDomain={canSeePii ? selectEmailDomain : undefined}
                  canSeePii={canSeePii}
                />
              )}

              {tab === 'licensed' && (
                <LicensedTabSections
                  section={licensedSection}
                  onSectionChange={setLicensedSection}
                  timeSaved={seatTimeSectioned ? <SeatHolderTimeSavedModel summary={summary} timeSaved={timeSaved} /> : null}
                >
                  {dateRange ? (
                    <PastRangeNamedListsHiddenNote />
                  ) : canSeePii ? (
                    <LicensedUsersPanel
                      key={`${drillAction ?? 'all'}::${userFilterScope}`}
                      windowDays={windowDays} dateRange={dateRange}
                      filterOptions={filterOptions}
                      actionPlan={summary.actionPlan}
                      options={summary.options}
                      dataSources={summary.dataSources}
                      generationId={generationId}
                      onGenerationChanged={onGenerationChanged}
                      onLoadingChange={setListLoading}
                      initialAction={drillAction}
                      userFilter={userFilterParam}
                      shown={!seatTimeSectioned || licensedSection === 'people'}
                    />
                  ) : <PiiHiddenNote />}
                </LicensedTabSections>
              )}

              {tab === 'unlicensed' && (
                <UnlicensedPanel
                  unlicensed={summary.unlicensed}
                  options={summary.options}
                  sql={sql}
                  usageByAppWithheld={isWithheld(summary, UNSCOPED_SECTIONS.usageByApp)}
                  smallestGroupsWithheld={summary.smallestGroupsWithheld}
                />
              )}

              {tab === 'agents' && (isWithheld(summary, UNSCOPED_SECTIONS.agents) ? (
                <Card>
                  <Text className={styles.muted}>{t('copilotAdoption.page.withheldByReportFilter')}</Text>
                </Card>
              ) : (
                <AgentsPanel
                  estate={summary.agents}
                  agents={summary.agents.agents}
                  options={summary.options}
                  sql={sql}
                  topUsers={summary.topAgentUsers}
                  topUsersCapped={summary.topAgentUsersCapped}
                  canSeePii={canSeePii}
                  smallestGroupsWithheld={summary.smallestGroupsWithheld}
                />
              ))}

              {tab === 'cowork' && (
                <CoworkPanel
                  key={userFilterScope || 'all'}
                  windowDays={windowDays} dateRange={dateRange}
                  summary={summary}
                  onGenerationChanged={onGenerationChanged}
                  onLoadingChange={setListLoading}
                  options={summary.options}
                  userFilter={userFilterParam}
                  canSeePii={canSeePii && !dateRange}
                  hiddenListNote={canSeePii && dateRange ? <PastRangeNamedListsHiddenNote /> : undefined}
                />
              )}

              {tab === 'opportunities' && (
                <OpportunitiesPanel
                  key={userFilterScope || 'all'}
                  windowDays={windowDays} dateRange={dateRange}
                  summary={summary}
                  onGenerationChanged={onGenerationChanged}
                  onLoadingChange={setListLoading}
                  options={summary.options}
                  guidanceLinks={summary.guidanceLinks}
                  userFilter={userFilterParam}
                  canSeePii={canSeePii && !dateRange}
                  hiddenListNote={canSeePii && dateRange ? <PastRangeNamedListsHiddenNote /> : undefined}
                />
              )}

              {tab === 'method' && <MethodTab summary={summary} />}
            </div>
          )}
        </>
      )}
    </div>
  );
}

/**
 * What the overview shows when there is nothing to show.
 *
 * The undesigned version of this state is seventeen cards each saying "no data", which reads as a
 * broken page rather than an unfinished import - and gives the reader no idea which of several
 * quite different causes applies. Zero licensed users is nearly always one of three things, so say
 * which three and what to do about each.
 */

/** Whether a summary describes fewer people than the whole tenant. */
function isNarrowed(summary: CopilotAdoptionSummary): boolean {
  return !!summary.scopedEmailDomain || !!summary.userFilter || !!summary.globalFilter;
}

function resourceTypesFailed(summary: CopilotAdoptionSummary): boolean {
  return summary.diagnostics?.steps.some(step => step.step === 'ResourceTypes' && step.failed) ?? false;
}

/**
 * States above the figures which people they describe, in the reader's language, from what the
 * server says it applied rather than from what the page asked for.
 *
 * Says how much of the tenant that is ("312 of 4,210 licence holders"), because the proportion is what
 * tells a reader whether a slice is representative, and names the sections that could not be narrowed
 * so nobody compares a tenant-wide chart with the filtered figures beside it.
 */
function FilterBanner({
  summary,
  dimensions,
  onClear,
}: {
  summary: CopilotAdoptionSummary;
  dimensions?: UserFilterDimension[] | null;
  onClear: () => void;
}) {
  const t = useT();
  const tNode = useTNode();
  const echo = summary.userFilter;
  const global = summary.globalFilter;

  const parts: string[] = [];
  // The administrator's conditions first, and said to be theirs: the reader cannot clear them, so the
  // banner must not make them look like part of the filter its "Clear filter" link removes.
  if (global && global.clauses.length > 0) {
    parts.push(
      t('globalFilter.banner.setByAdmin', {
        description: describeGlobalFilter(t, global.clauses, 'reader', { dimensions, names: global.dimensionNames }),
      }),
    );
  }
  if (summary.scopedEmailDomain) {
    parts.push(
      describeClause(
        t,
        { join: 'and', dimension: EMAIL_DOMAIN_DIMENSION, operator: 'is', values: [summary.scopedEmailDomain], includeNotSet: false },
        dimensionLabel(t, EMAIL_DOMAIN_DIMENSION),
      ),
    );
  }
  if (echo && echo.clauses.length > 0) {
    parts.push(describeUserFilter(t, { clauses: echo.clauses }, { dimensions, names: echo.dimensionNames }));
  }

  const coverage =
    summary.unscopedLicensedUsers !== undefined && summary.unscopedLicensedUsers !== null
      ? t('copilotAdoption.page.filterBanner.coverage', {
          licensed: formatCount(summary.licensedUsers),
          total: formatCount(summary.unscopedLicensedUsers),
        })
      : t('copilotAdoption.page.filterBanner.coverageNoTotal');

  return (
    <MessageBar intent="info" layout="multiline">
      <MessageBarBody>
        {tNode('copilotAdoption.page.filterBanner.message', {
          heading: <strong>{t('copilotAdoption.page.filterBanner.heading')}</strong>,
          description: joinConditions(t, parts, 'and'),
          coverage,
          unscoped:
            ((summary.unscopedSections?.length ?? 0) > 0
              ? ` ${t('copilotAdoption.page.scopeBanner.unscopedSections', {
                  v0: describeUnscopedSections(t, summary.unscopedSections ?? []),
                })}`
              : '') +
            ((summary.withheldSections?.length ?? 0) > 0
              ? ` ${t('copilotAdoption.page.scopeBanner.withheldSections', {
                  v0: describeUnscopedSections(t, summary.withheldSections ?? []),
                })}`
              : ''),
          unknown:
            (echo?.unknownDimensions?.length ?? 0) > 0 || (global?.unknownDimensions?.length ?? 0) > 0
              ? ` ${t('userFilter.print.unknown')}`
              : '',
          // Only the reader's own narrowing can be cleared; the administrator's stays whatever they click.
          link:
            echo || summary.scopedEmailDomain ? (
              <Link onClick={onClear} data-print="hide">
                {t('copilotAdoption.page.filterBanner.clear')}
              </Link>
            ) : (
              ''
            ),
        })}
      </MessageBarBody>
    </MessageBar>
  );
}

function FirstRunState({ summary }: { summary: CopilotAdoptionSummary }) {
  const styles = useStyles();
  const t = useT();
  const tNode = useTNode();

  return (
    <Card>
      <div className={styles.cardHead}>
        <div>
          <Text weight="semibold" size={500}>{t('copilotAdoption.noLicences.title')}</Text>
          <Text size={300} block className={styles.muted}>{t('copilotAdoption.noLicences.completedEmpty')}</Text>
        </div>
      </div>
      <div className={styles.cardBody}>
        <Text size={300} block style={{ marginBottom: '10px' }}>{t('copilotAdoption.noLicences.reasonIntro')}</Text>
        <ol style={{ margin: 0, paddingInlineStart: '20px', lineHeight: 1.7 }}>
          <li>
            {tNode('copilotAdoption.noLicences.reason.importPending.body', {
              heading: <strong>{t('copilotAdoption.noLicences.reason.importPending.title')}</strong>,
            })}
          </li>
          <li>
            {tNode('copilotAdoption.noLicences.reason.noSkuMarked.body', {
              heading: <strong>{t('copilotAdoption.noLicences.reason.noSkuMarked.title')}</strong>,
            })}
          </li>
          <li>
            {tNode('copilotAdoption.noLicences.reason.noTenantLicences.body', {
              heading: <strong>{t('copilotAdoption.noLicences.reason.noTenantLicences.title')}</strong>,
              tab: <em>{t('copilotAdoption.noLicences.licenceOpportunitiesTab')}</em>,
            })}
          </li>
        </ol>
        {summary.unlicensed?.activeUsers > 0 && (
          <MessageBar intent="info" style={{ marginTop: '14px' }}>
            <MessageBarBody>
              {t('copilotAdoption.noLicences.unlicensedActivityWarning', { v0: formatCount(summary.unlicensed.activeUsers) })}
            </MessageBarBody>
          </MessageBar>
        )}
      </div>
    </Card>
  );
}


/**
 * Says once why the cards about what licensed people did are missing: fewer than five of them used
 * Copilot in the period, and the reader does not hold the See PII permission (#844).
 */
function LicensedActivityWithheldNote({ summary }: { summary: CopilotAdoptionSummary }) {
  const t = useT();
  if (!summary.licensedActivityWithheld) return null;
  return (
    <MessageBar intent="info">
      <MessageBarBody>
        {t('copilotAdoption.page.licensedActivityWithheld', { min: formatNumber(PRIVACY_FLOOR) })}
      </MessageBarBody>
    </MessageBar>
  );
}

/** The executive view: a board-pack summary in three acts, with detail one click away. */
function ExecutiveTab({
  summary,
  onDrillToAction,
  onShowLicensedDetails,
  onShowOpportunityDetails,
  onOpenTab,
  selectedEmailDomain,
  onSelectEmailDomain,
  canSeePii,
}: {
  summary: CopilotAdoptionSummary;
  onDrillToAction?: (code: string) => void;
  onShowLicensedDetails: () => void;
  onShowOpportunityDetails: () => void;
  onOpenTab?: OpenTab;
  selectedEmailDomain?: string | null;
  onSelectEmailDomain?: (domain: string | null) => void;
  canSeePii: boolean;
}) {
  const styles = useStyles();
  const t = useT();
  const o = summary.options;
  const { assumptions: timeSavedAssumptions } = useTimeSavedAssumptions(summary);
  const { cohorts: timeSavedCohorts } = useTimeSavedCohorts();
  const kpis = buildExecutiveKpis(summary, t, timeSavedAssumptions, timeSavedCohorts, onOpenTab, canSeePii);
  return (
    <>
      <KpiGrid items={kpis} />
      <LicensedActivityWithheldNote summary={summary} />
      <MicrosoftReportFigures summary={summary} />

      <SectionHead
        index={1}
        title={t('copilotAdoption.page.whereWeStand')}
        blurb={t('copilotAdoption.page.executive.whereWeStandBlurb')}
      />

      <div className={styles.twoUp}>
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.licencePosition')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.theBoardPackViewManySeatsUseManyBecome')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.licencePosition2')}
              content={{
                what: t('copilotAdoption.page.theHeadlineLicencePositionAssignedSeatsAdoptionHabitReclaim'),
                how: t('copilotAdoption.page.adoptionMeansLeastOneCopilotInteractionDaysHabitMeans', { v0: formatNumber(o.windowDays), v1: formatNumber(o.establishedScore) }),
                source:
                  t('copilotAdoption.page.useAnalystViewSqlLicensedUsersLicenceOpportunitiesTabs'),
              }}
            />
          </div>
          <div className={`${styles.cardBody} ${styles.gauges}`}>
            <GaugeRing
              value={summary.adoptionRatePct}
              label={t('copilotAdoption.page.adoptionRate')}
              sublabel={t('copilotAdoption.page.gauge.activeOfLicensed', { active: formatCount(summary.activeUsers), total: formatCount(summary.scoredUsers) })}
            />
            {summary.habitRatePct !== null && (
              <GaugeRing
                value={summary.habitRatePct}
                label={t('copilotAdoption.page.habitRate')}
                sublabel={t('copilotAdoption.page.gauge.establishedOrChampion', { count: formatCount(summary.habitualUsers ?? 0) })}
              />
            )}
          </div>
          {/* Drill-through into another tab. On paper there is no other tab to drill into. Both lists
              name people, so a reader without the See PII permission has nothing to drill into. */}
          {canSeePii && (
            <div style={{ display: 'flex', gap: '8px', flexWrap: 'wrap', marginTop: '12px' }} data-print="hide">
              <Button appearance="secondary" onClick={onShowLicensedDetails}>{t('copilotAdoption.page.reviewLicensedUsers')}</Button>
              {summary.recommendedForLicence > 0 && (
                <Button appearance="secondary" onClick={onShowOpportunityDetails}>{t('copilotAdoption.page.reviewLicenceCandidates')}</Button>
              )}
            </div>
          )}
        </Card>

        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.reclaimConfidenceSplit')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.actionableReclaimDeliberatelyNarrowerAllIdleSeatsDisabledAccounts')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.reclaimConfidenceSplit2')}
              content={{
                what: t('copilotAdoption.page.idleDisabledCopilotSeatsSplitSafelyReclaimed'),
                how: t('copilotAdoption.page.certainDisabledAccountsProbableEnabledLongTenuredNeverUsed', { v0: formatCount(summary.reclaimReviewSeats), v1: formatCount(summary.reclaimExcludedUsers) }),
                source:
                  t('copilotAdoption.page.theSameReclaimTiersAvailableLicensedUsersTabAdministrators'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            <CategoryBarChart
              valueLabel={t('copilotAdoption.page.seats')}
              categories={[
                { label: t('copilotAdoption.page.certain'), value: summary.reclaimCertainSeats },
                { label: t('copilotAdoption.page.probable'), value: summary.reclaimProbableSeats },
                { label: t('copilotAdoption.page.review'), value: summary.reclaimReviewSeats },
                { label: t('copilotAdoption.page.excluded'), value: summary.reclaimExcludedUsers },
              ].filter((c) => c.value > 0)}
            />
            {summary.reclaimableSeats === 0 && (
              <Text className={styles.muted}>{t('copilotAdoption.page.noSeatsCurrentlyMeetCertainProbableReclaimRules')}</Text>
            )}
          </div>
        </Card>
      </div>

      <SectionHead
        index={2}
        title={t('copilotAdoption.page.whereWorkingFailing')}
        blurb={t('copilotAdoption.page.executive.workingFailingBlurb')}
      />

      {!summary.licensedActivityWithheld && (
        <div className={styles.twoUp}>
          <Card>
            <div className={styles.cardHead}>
              <div>
                <Text weight="semibold" size={400}>{t('copilotAdoption.page.departmentLeagueTable')}</Text>
                <Text size={200} block className={styles.muted}>
                  {t('copilotAdoption.page.lowestHabitRateDepartmentsCappedTopDepartmentsAboveSeat', { v0: formatNumber(o.topSegments) })}
                </Text>
              </div>
              <InfoTip
                title={t('copilotAdoption.page.departmentLeagueTable2')}
                content={{
                  what: t('copilotAdoption.page.departmentsRankedShareLicensedUsersFormedCopilotHabit'),
                  how: t('copilotAdoption.page.habitualUsersEstablishedChampionDepartmentsLicencesOmittedExecutiveTable', { v0: formatNumber(o.minSeatsPerSegment), v1: formatNumber(o.topSegments) }),
                  source:
                    t('copilotAdoption.page.theAnalystViewKeepsFullAdoptionOpportunityBreakdownsDetail'),
                }}
              />
            </div>
            <div className={styles.cardBody}>
              <ExecutiveDepartmentTable summary={summary} />
            </div>
          </Card>

          <Card>
            <div className={styles.cardHead}>
              <div>
                <Text weight="semibold" size={400}>{t('copilotAdoption.page.adoptionFunnel')}</Text>
                <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.everyStageSubsetOneAboveLargestDropExecutiveDiagnosis')}</Text>
              </div>
              <InfoTip
                title={t('copilotAdoption.page.adoptionFunnel2')}
                content={{
                  what: t('copilotAdoption.page.theLicensedPopulationNarrowedOneStageTimeSingleBiggest'),
                  how: t('copilotAdoption.page.licensedCopilotSeatHoldersEverUsedIncludesActiveDormant', { v0: formatNumber(o.windowDays), v1: formatNumber(o.establishedScore), v2: formatNumber(o.championScore) }),
                  source: t('copilotAdoption.page.theSameFunnelAppearsAnalystViewSqlUsedReproduce'),
                }}
              />
            </div>
            <div className={styles.cardBody}>
              <AdoptionFunnel stages={summary.funnel} options={o} />
            </div>
          </Card>
        </div>
      )}

      {/* Do people managers use Copilot themselves, and how do their teams compare (#641)? One line
          with its caveat; the analyst view's department table carries the same figures per department. */}
      {hasManagerModelling(summary) && (
        <Card>
          <ManagerModellingLine summary={summary} />
        </Card>
      )}

      {/* Only shown on a multi-domain tenant. On a single-domain one it is a table comparing an
          organisation with itself, which is noise on the board-pack view.

          Read defensively because during a rolling deploy the SPA can be newer than the API that
          answers it, and a missing array would take the whole page down rather than hide one card. */}
      {(summary.emailDomains?.length ?? 0) > 1 && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.adoptionEmailDomain')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.theOrganisationsSharingTenantComparedSideSideWorstAdoption')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.adoptionEmailDomain2')}
              content={{
                what: t('copilotAdoption.page.copilotAdoptionEachEmailDomainTenantPracticeEachOrganisations'),
                how: t('copilotAdoption.page.theDomainTakenEachPersonSignNameDomainNeeds', { v0: formatNumber(o.minSeatsPerSegment) }),
                source:
                  t('copilotAdoption.page.worthReadingAlongsideDepartmentTableInsteadTenantBuiltAcquisition'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            <EmailDomainPanel
              summary={summary}
              selectedDomain={selectedEmailDomain}
              onSelectDomain={onSelectEmailDomain}
            />
          </div>
        </Card>
      )}

      <SectionHead
        index={3}
        title={t('copilotAdoption.page.whatWeDoingAbout')}
        blurb={t('copilotAdoption.page.executive.enablementBlurb')}
      />

      <MeetingWorkload evidence={summary.meetingWorkload}
        onCoach={onDrillToAction && !o.usesExplicitDates ? () => onDrillToAction('coach') : undefined} />

      {!summary.licensedActivityWithheld && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.enablementPlan')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.everyLicensedUserNeedsExactlyOneNextStepClick')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.enablementPlan2')}
              content={{
                what: t('copilotAdoption.page.thePerUserRecommendedActionsAggregatedWorkProgrammeRun'),
                how: t('copilotAdoption.page.derivedEngagementBandMiddleBandsBreadthCopilotUseClick'),
                source: t('copilotAdoption.page.countsSumLicensedUsersAnalysisScoredOwnerOutcomeFields', { v0: formatCount(summary.scoredUsers) }),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            <ActionPlan actions={summary.actionPlan} options={o} onSelect={onDrillToAction} />
          </div>
        </Card>
      )}
    </>
  );
}

function ExecutiveDepartmentTable({ summary }: { summary: CopilotAdoptionSummary }) {
  const styles = useStyles();
  const t = useT();
  // Absent when the analysis returned early (a failed licence-types query marks the summary incomplete
  // without populating the segment breakdowns), so it cannot be spread unguarded.
  // Each row carries its own department's candidate count, counted by the server over every candidate. It
  // used to be looked up in opportunityByDepartment, which keeps the departments with the MOST candidates
  // while these rows are the ones with the LOWEST habit rate, so most rows found nothing. A null count is
  // withheld (too few to show) or unknown: a dash and no reassignment signal, never a zero. For a reader without See
  // PII a larger count can be withheld too, when with the tenant's recommended candidates it would give a smaller one
  // back (#844); that dash says so.
  const rows = [...(summary.habitByDepartment ?? [])]
    .map((row) => {
      const habitRatePct = row.habitualUsers == null ? null : row.licensedUsers > 0 ? (row.habitualUsers / row.licensedUsers) * 100 : 0;
      const idleSeats = row.neverUsedUsers;
      const candidates = row.recommendedCandidates ?? undefined;
      return {
        ...row,
        habitRatePct,
        idleSeats,
        candidates,
        netOpportunity: candidates === undefined ? undefined : candidates - idleSeats,
      };
    })
    .sort((a, b) => (a.habitRatePct ?? Infinity) - (b.habitRatePct ?? Infinity) || b.licensedUsers - a.licensedUsers)
    .slice(0, 8);

  if (rows.length === 0) {
    return (
      <Text className={styles.muted}>{t('copilotAdoption.page.noDepartmentEnoughCopilotLicencesProduceMeaningfulExecutiveLeague')}</Text>
    );
  }

  const floor = formatCount(PRIVACY_FLOOR);
  const complementText = t('copilotAdoption.page.candidatesWithheld.revealsSmallerGroup', { count: floor });
  const complement = rows.some((row) => row.candidates === undefined && row.recommendedCandidatesWithheld);

  return (
    <>
      <table className={styles.skuTable} aria-label={t('copilotAdoption.page.departmentLeagueTable3')}>
        <thead>
          <tr>
            <th className={styles.skuCell}>{t('copilotAdoption.page.department')}</th>
            <th className={styles.skuCell}>{t('copilotAdoption.page.habitRate2')}</th>
            <th className={styles.skuCell}>{t('copilotAdoption.page.licences')}</th>
            <th className={styles.skuCell}>{t('copilotAdoption.page.neverUsed')}</th>
            <th className={styles.skuCell}>{t('copilotAdoption.page.candidates')}</th>
            <th className={styles.skuCell}>{t('copilotAdoption.page.reassignmentSignal')}</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => (
            <tr key={row.segment}>
              <td className={styles.skuCell}>{serverPlaceholderText(t, row.segment)}</td>
              <td className={styles.skuCell}>{row.habitRatePct === null ? <FewPeopleDash /> : formatPct(row.habitRatePct)}</td>
              <td className={styles.skuCell}>{formatCount(row.licensedUsers)}</td>
              <td className={styles.skuCell}>{formatCount(row.idleSeats)}</td>
              <td className={styles.skuCell}>
                {row.candidates !== undefined
                  ? formatCount(row.candidates)
                  : row.recommendedCandidatesWithheld
                    ? <span className={styles.muted} title={complementText} aria-label={complementText}>{'\u2014'}</span>
                    : '\u2014'}
              </td>
              <td className={styles.skuCell}>
                {row.netOpportunity === undefined
                  ? '\u2014'
                  : row.netOpportunity > 0
                    ? t('copilotAdoption.page.moreCandidatesNeverUsedSeats', { v0: formatCount(row.netOpportunity) })
                    : row.netOpportunity < 0
                      ? t('copilotAdoption.page.moreNeverUsedSeatsCandidates', { v0: formatCount(Math.abs(row.netOpportunity)) })
                      : t('copilotAdoption.page.balanced')}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {complement && (
        <Text size={200} block className={styles.muted}>
          {t('copilotAdoption.page.candidatesWithheldNote', { count: floor })}
        </Text>
      )}
      <SmallestGroupWithheldNote withheld={summary.smallestGroupsWithheld} breakdowns={['departments']} />
    </>
  );
}

function accountabilityDimensionCopy(summary: CopilotAdoptionSummary, t: TFunction): {
  label: string;
  aggregateView: string;
  safeView: string;
} {
  const dimension = summary.accountabilityDimension ?? 'directManager';
  const text = ACCOUNTABILITY_DIMENSION_TEXT[dimension];
  const fallbackLabel = summary.accountabilityDimensionLabel ?? t(ACCOUNTABILITY_DIMENSION_TEXT.directManager.labelKey);

  if (!text) {
    const fallbackDescription = fallbackLabel.toLowerCase();
    return {
      label: fallbackLabel,
      aggregateView: t('copilotAdoption.page.aggregateOnlyViewSortedLargestAbsoluteOpportunityFirstGroups', {
        v0: fallbackDescription,
        v1: formatNumber(summary.options.minSeatsPerSegment),
      }),
      safeView: t('copilotAdoption.page.leaderSafeAggregateViewSeatsAdoptionHabitReclaimTiers', {
        v0: fallbackDescription,
      }),
    };
  }

  return {
    label: t(text.labelKey),
    aggregateView: t(text.aggregateViewKey, { minSeats: formatNumber(summary.options.minSeatsPerSegment) }),
    safeView: t(text.safeViewKey),
  };
}

/** The analyst view: every diagnostic chart and the SQL popovers admins use to verify them. */
function AnalystTab({
  summary,
  sql,
  onDrillToAction,
  onOpenTab,
  selectedEmailDomain,
  onSelectEmailDomain,
  canSeePii,
}: {
  summary: CopilotAdoptionSummary;
  sql: Record<string, string> | null;
  onDrillToAction?: (code: string) => void;
  onOpenTab?: OpenTab;
  selectedEmailDomain?: string | null;
  onSelectEmailDomain?: (domain: string | null) => void;
  canSeePii: boolean;
}) {
  const styles = useStyles();
  const t = useT();
  const { assumptions: timeSavedAssumptions } = useTimeSavedAssumptions(summary);
  const { cohorts: timeSavedCohorts } = useTimeSavedCohorts();
  const kpis = buildKpis(summary, t, timeSavedAssumptions, timeSavedCohorts, onOpenTab, canSeePii);
  const o = summary.options;
  const accountabilityCopy = accountabilityDimensionCopy(summary, t);

  // The band slices and the action plan are built from the users actually scored, which is capped by
  // MaxLicensedUsersScored. That cap is far above any real Copilot deployment and raises an explicit
  // warning when it bites - but the donut must still add up to what it is drawing, so the centre is
  // the sum of the slices rather than the licence count.
  const analysedUsers = summary.scoredUsers;
  // The scored population and the seat count are identical on all but the very largest tenants.
  // Only introduce the word "analysed" when they actually differ - otherwise it is an internal row
  // cap leaking into the UI as a business term, and it makes a simple number look qualified.
  const capped = summary.scoredUsers > 0 && summary.scoredUsers < summary.licensedUsers;
  const populationWordKey = capped ? 'copilotAdoption.page.population.analysed' : 'copilotAdoption.page.population.licensed';
  const bandThresholds = {
    champion: o.championScore,
    established: o.establishedScore,
    developing: o.developingScore,
  };

  // Readiness for Cowork, from the readiness assessment rather than from Cowork usage. This is the
  // gauge that must survive: the Cowork ADOPTION percentage below is suppressed whenever the Cowork
  // spending-policy scope is unknown - which is the normal case, because nothing in the import can
  // see that scope - so gating the whole Cowork slot on it removed Cowork from this card entirely on
  // most tenants. Readiness has no such denominator: it is a share of the seat holders this tool
  // actually scored, so it is always answerable when the readiness step ran - provided the Microsoft
  // 365 usage reports are verified for the period. When they are not, nobody can be assessed as a
  // prime candidate, so "recommended" is only the people already using Cowork and the share would
  // read as near zero - a finding about the import, not about readiness (release critique of #909).
  const coworkReadinessPct =
    summary.coworkReadinessAvailable && summary.dataSources.m365UsageReportsAvailable
      && !summary.coworkReadinessWithheld
      && summary.coworkScoredUsers !== null && summary.coworkScoredUsers > 0
      && summary.coworkRecommendedForPolicy !== null
      ? (summary.coworkRecommendedForPolicy / summary.coworkScoredUsers) * 100
      : null;

  return (
    <>
      <KpiGrid items={kpis} />
      <LicensedActivityWithheldNote summary={summary} />
      <MicrosoftReportFigures summary={summary} sql={sql?.microsoftReportFigures} />


      <SectionHead
        index={1}
        title={t('copilotAdoption.page.whereStand')}
        blurb={t('copilotAdoption.page.analyst.whereStandBlurb')}
      />

      <Card>
        <div className={styles.cardHead}>
          <div>
            <Text weight="semibold" size={400}>{t('copilotAdoption.page.whereStand2')}</Text>
            <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.theRatesDecideWhetherLicencesEarningKeepAgainstScale')}</Text>
          </div>
          <InfoTip
            title={t('copilotAdoption.page.whereStand3')}
            content={{
              what: t('copilotAdoption.page.adoptionRateShareLicensedUsersTouchedCopilotAllHabit'),
              how: t('copilotAdoption.page.theColouredArcJudgementScaleSmoothGradientContinuousRamp', { v0: describeBands(), v1: formatNumber(o.establishedScore), v2: formatNumber(o.coworkLoadMinScore), v3: formatNumber(o.coworkFluencyMinScore) }),
              source:
                t('copilotAdoption.page.theGapBetweenAdoptionHabitGaugesFindingAdoptionHabit'),
            }}
          />
        </div>
        <div className={`${styles.cardBody} ${styles.gauges}`}>
          <GaugeRing
            value={summary.adoptionRatePct}
            label={t('copilotAdoption.page.adoptionRate2')}
            sublabel={t('copilotAdoption.page.gauge.usersTouchedCopilot', { active: formatCount(summary.activeUsers), total: formatCount(summary.scoredUsers), population: t(populationWordKey) })}
          />
          {summary.habitRatePct !== null && (
            <GaugeRing
              value={summary.habitRatePct}
              label={t('copilotAdoption.page.habitRate3')}
              sublabel={t('copilotAdoption.page.gauge.madePartWorkingWeek', { count: formatCount(summary.habitualUsers ?? 0) })}
            />
          )}
          {summary.coworkDetected && summary.coworkUsers !== null && summary.coworkAdoptionPct !== null && (
            <GaugeRing
              value={summary.coworkAdoptionPct}
              label={t('copilotAdoption.page.coworkAdoption')}
              sublabel={t('copilotAdoption.page.gauge.eligibleUsedCowork', { count: formatCount(summary.coworkUsers) })}
            />
          )}
          {coworkReadinessPct !== null && (
            <GaugeRing
              value={coworkReadinessPct}
              label={t('copilotAdoption.page.readinessCowork')}
              sublabel={t('copilotAdoption.page.gauge.readyForCoworkScope', {
                ready: formatCount(summary.coworkRecommendedForPolicy ?? 0),
                total: formatCount(summary.coworkScoredUsers ?? 0),
              })}
            />
          )}
        </div>
      </Card>

      {!summary.licensedActivityWithheld && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.adoptionFunnel3')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.everyStageSubsetOneAboveBiggestDropEffortShould')}</Text>
            </div>
            <div className={styles.cardTools}>
              <InfoTip
                title={t('copilotAdoption.page.adoptionFunnel4')}
                content={{
                  what: t('copilotAdoption.page.theLicensedPopulationNarrowedOneStageTimeSingleBiggest2'),
                  how: t('copilotAdoption.page.licensedHoldersCopilotLicenceSkuEverUsedCountedActive', { v0: formatNumber(o.establishedScore), v1: formatNumber(o.championScore) }),
                  source:
                    t('copilotAdoption.page.licensedCountsComeImportedLicenceAssignmentsEveryActivityStage'),
                }}
              />
              {sql?.licensedUsers && <SqlPopover sql={sql.licensedUsers} title={t('copilotAdoption.page.sqlBehindTheseFigures')} />}
            </div>
          </div>
          <div className={styles.cardBody}>
            <AdoptionFunnel stages={summary.funnel} options={o} />
          </div>
        </Card>
      )}

      <SectionHead
        index={2}
        title={t('copilotAdoption.page.whatNext')}
        blurb={t('copilotAdoption.page.analyst.whatNextBlurb')}
      />

      {!summary.licensedActivityWithheld && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.departmentLeagueTable4')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.theExecutiveDepartmentSummaryRepeatedHereHabitRateUnused')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.departmentLeagueTable5')}
              content={{
                what: t('copilotAdoption.page.departmentsRankedHabitRateReassignmentSignalShownCountsColour'),
                how: t('copilotAdoption.page.habitRateHabitualUsersDividedLicensedUsersNeverUsed'),
                source: t('copilotAdoption.page.thisRepeatsExecutiveViewFigureNoExecutiveOnlyNumber'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            <ExecutiveDepartmentTable summary={summary} />
          </div>
        </Card>
      )}

      {!summary.licensedActivityWithheld && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.enablementPlan3')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.everyLicensedUserNeedsExactlyOneTheseNextSteps')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.enablementPlan4')}
              content={{
                what: t('copilotAdoption.page.thePerUserRecommendedActionsAggregatedEachActionStated'),
                how: t('copilotAdoption.page.derivedEngagementBandMiddleBandsBreadthScoreWellUser'),
                source: t('copilotAdoption.page.orderedSizeEveryUserGetsExactlyOneActionCounts', { v0: formatCount(
                  analysedUsers,
                ) }),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            <ActionPlan actions={summary.actionPlan} options={o} onSelect={onDrillToAction} />
          </div>
        </Card>
      )}

      <MeetingWorkload evidence={summary.meetingWorkload} showProfile
        onCoach={onDrillToAction && !o.usesExplicitDates ? () => onDrillToAction('coach') : undefined} />

      {!summary.licensedActivityWithheld && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.accountabilityRollUp')}</Text>
              <Text size={200} block className={styles.muted}>
                {accountabilityCopy.aggregateView}
              </Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.accountabilityRollUp2')}
              content={{
                what: accountabilityCopy.safeView,
                how: t('copilotAdoption.page.theDimensionDefaultsDirectManagerUsersManagerGroupedExplicitly', { v0: formatNumber(o.minSeatsPerSegment) }),
                source:
                  t('copilotAdoption.page.thisDeliberatelyAddNamedPerUserLeaderViewDrill'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            {summary.accountabilityDimension !== 'directManager' || (canSeePii && !o.usesExplicitDates) ? (
              <>
                <AccountabilityRollupTable
                  rows={summary.accountabilityRollup}
                  segmentLabel={accountabilityCopy.label}
                />
                <SmallestGroupWithheldNote withheld={summary.smallestGroupsWithheld} breakdowns={['accountability']} />
              </>
            ) : !canSeePii ? (
              // Grouped by direct manager, every row is labelled with a manager's sign-in name. The server
              // sends none of them to a reader without the See PII permission; say so rather than showing
              // an empty table that reads as "no groups".
              <PiiHiddenNote />
            ) : (
              // Nor to anyone for a period that does not end today. That is not a shortage of licensed users,
              // which is what the empty table would say.
              <MessageBar intent="info">
                <MessageBarBody>{t('copilotAdoption.page.pastRangeManagerRollupHidden')}</MessageBarBody>
              </MessageBar>
            )}
          </div>
        </Card>
      )}

      <LeadershipComparisonCard comparison={summary.leadershipComparison} />

      {!summary.licensedActivityWithheld && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.adoptionDepartment')}</Text>
              <Text size={200} block className={styles.muted}>
                {t('copilotAdoption.page.lowestAdoptionFirstRunningOrderEnablementPlanDepartmentsFewer', { v0: formatNumber(o.minSeatsPerSegment) })}
              </Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.adoptionDepartment2')}
              content={{
                what: t('copilotAdoption.page.copilotAdoptionEachDepartmentWorstFirstRawLicenceCounts'),
                how: t('copilotAdoption.page.departmentComesImportedUserMetadataUsersNoneGroupedNo', { v0: formatNumber(o.minSeatsPerSegment) }),
                source:
                  t('copilotAdoption.page.theCountsShownNextRateDeliberatelyAcrossSixLicences'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            {hasManagerModelling(summary) && (
              <div style={{ marginBottom: '16px' }}>
                <ManagerModellingLine summary={summary} detail />
              </div>
            )}
            <SegmentTable
              rows={summary.adoptionByDepartment}
              segmentLabel={t('copilotAdoption.page.department')}
              bands={bandThresholds}
              managerModelling={summary.managerModellingByDepartment}
            />
            <SmallestGroupWithheldNote withheld={summary.smallestGroupsWithheld} breakdowns={['departments']} />
          </div>
        </Card>
      )}

      {(summary.emailDomains?.length ?? 0) > 1 && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.adoptionEmailDomain3')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.eachRowOneOrganisationsSharingTenantIdleSeatsNext')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.adoptionEmailDomain4')}
              content={{
                what: t('copilotAdoption.page.adoptionReclaimUnlicensedDemandLicenceCandidatesEachEmailDomain'),
                how: t('copilotAdoption.page.theDomainTakenEachPersonSignNamePeopleWhose', { v0: formatNumber(o.minSeatsPerSegment) }),
                source:
                  t('copilotAdoption.page.invitedGuestsAttributedOwnHomeOrganisationTenantUsingDomain'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            <EmailDomainPanel
              summary={summary}
              selectedDomain={selectedEmailDomain}
              onSelectDomain={onSelectEmailDomain}
            />
          </div>
        </Card>
      )}

      {summary.opportunityByDepartment.length > 0 && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.whereUnmetDemand')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.departmentsMostRecommendedLicenceCandidatesPairDepartmentAdoptionTable')}</Text>
            </div>
            <div className={styles.cardTools}>
              <InfoTip
                title={t('copilotAdoption.page.whereUnmetDemand2')}
                content={{
                  what: t('copilotAdoption.page.howManyUnlicensedUsersEachDepartmentRecommendedLicenceEither', { v0: formatNumber(o.opportunityProvenDemandMinActiveDays), v1: formatNumber(o.opportunityRecommendScore) }),
                  how: t('copilotAdoption.page.onlyRecommendedCandidatesCountedEveryUnlicensedUserDisabledAccounts'),
                  source:
                    t('copilotAdoption.page.readAgainstDepartmentAdoptionTableDepartmentAppearsBothLicences'),
                }}
              />
              {sql?.licenceOpportunities && (
                <SqlPopover sql={sql.licenceOpportunities} title={t('copilotAdoption.page.sqlBehindChart')} />
              )}
            </div>
          </div>
          <div className={styles.cardBody}>
            <CategoryBarChart categories={summary.opportunityByDepartment} valueLabel={t('copilotAdoption.page.candidates2')} />
            {summary.opportunityByDepartmentWithheld && (
              <Text size={200} block className={styles.muted}>
                {t('copilotAdoption.page.opportunityByDepartmentWithheldNote', { count: formatCount(PRIVACY_FLOOR) })}
              </Text>
            )}
          </div>
        </Card>
      )}

      <SectionHead
        index={3}
        title={t('copilotAdoption.page.howCopilotBeingUsed')}
        blurb={t('copilotAdoption.page.analyst.evidenceBlurb')}
      />

      {!summary.licensedActivityWithheld && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.howOftenPeopleOpenCopilot')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.ofLicensedUsersUsedCopilotAllManyDaysMonth')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.howOftenPeopleOpenCopilot2')}
              content={{
                what: t('copilotAdoption.page.activeLicensedUsersSplitOftenUseCopilotNoWeighting'),
                how: t('copilotAdoption.page.activeDaysSelectedPeriodRestatedDaysPerDayMonth', {
                  v0: formatNumber(o.habitBucketNormalisationDays),
                  v1: formatNumber(o.habitModerateMinDays - 1),
                  v2: formatNumber(o.habitModerateMinDays),
                  v3: formatNumber(o.habitFrequentMinDays - 1),
                  v4: formatNumber(o.habitFrequentMinDays),
                  v5: formatNumber(o.habitDailyMinDays - 1),
                  v6: formatNumber(o.habitDailyMinDays),
                }),
                formula: t('copilotAdoption.page.dayspermonthRoundActivedays', { v0: formatNumber(o.habitBucketNormalisationDays), v1: formatNumber(o.windowDays) }),
                source:
                  t('copilotAdoption.page.thisDeliberatelySameMeasureHabitRateTopPageOne'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            <HabitStrip buckets={summary.habitBuckets} options={o} />
          </div>
        </Card>
      )}

      {!summary.licensedActivityWithheld && (
        <div className={styles.twoUp}>
          <Card>
            <div className={styles.cardHead}>
              <div>
                <Text weight="semibold" size={400}>{t('copilotAdoption.page.engagementMix')}</Text>
                <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.everyLicensedUserExactlyOneBandNeverUsedDormant')}</Text>
              </div>
              <InfoTip
                title={t('copilotAdoption.page.engagementMix2')}
                content={{
                  what: t('copilotAdoption.page.theWholeLicensedPopulationSplitSixMutuallyExclusiveEngagement'),
                  how: t('copilotAdoption.page.championEstablishedDevelopingTriallingAnyoneNoActivityPeriodScored', { v0: formatNumber(o.championScore), v1: formatNumber(o.establishedScore), v2: formatNumber(o.developingScore), v3: formatNumber(o.historyDays) }),
                  source:
                    t('copilotAdoption.page.theTwoZeroActivityBandsSeparatedNeedOppositeResponses'),
                }}
              />
            </div>
            <div className={styles.cardBody}>
              <DonutChart
                categories={summary.bandBreakdown.map((b) => ({ ...b, label: adoptionBandLabel(t, b.label, b.label) }))}
                colours={BAND_COLOUR_LIST}
                centreValue={formatCount(analysedUsers)}
                centreLabel={t('copilotAdoption.page.licensedUsersCentreLabel')}
              />
            </div>
          </Card>

          <Card>
            <div className={styles.cardHead}>
              <div>
                <Text weight="semibold" size={400}>{t('copilotAdoption.page.whereCopilotUsed')}</Text>
                <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.interactionsAppAcrossLicensedUsersOftenFastestWaySpot')}</Text>
              </div>
              <div className={styles.cardTools}>
                <InfoTip
                  title={t('copilotAdoption.page.whereCopilotUsed2')}
                  content={{
                    what: t('copilotAdoption.page.totalCopilotInteractionsPeriodAppHappenedSizedArea'),
                    how: t('copilotAdoption.page.everyInteractionCopilotAuditLogLicensedUserAttributedApp', { v0: formatNumber(o.topSegments) }),
                    source:
                      t('copilotAdoption.page.needsCopilotAuditImportMicrosoftOwnUsageReportBreak'),
                  }}
                />
                {sql?.usageByApp && <SqlPopover sql={sql.usageByApp} title={t('copilotAdoption.page.sqlBehindChart2')} />}
              </div>
            </div>
            <div className={styles.cardBody}>
              {summary.usageByApp.length > 0 ? (
                <TreemapChart categories={summary.usageByApp} valueLabel={t('copilotAdoption.page.interactions')} />
              ) : isWithheld(summary, UNSCOPED_SECTIONS.usageByApp) ? (
                <Text className={styles.muted}>{t('copilotAdoption.page.withheldByReportFilter')}</Text>
              ) : summary.interactionTotalsWithheld ? (
                <Text className={styles.muted}>{t('copilotAdoption.shared.fewPeople', { min: formatNumber(PRIVACY_FLOOR) })}</Text>
              ) : (
                <Text className={styles.muted}>{t('copilotAdoption.page.noPerAppBreakdownAvailableNeedsCopilotAuditImport')}</Text>
              )}
            </div>
          </Card>
        </div>
      )}

      {summary.scoreProfiles.length > 0 && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.theShapeAdoption')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.whereTypicalUserDiffersBestOnesThereforeWhatEnablement')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.theShapeAdoption2')}
              content={{
                what: t('copilotAdoption.page.theThreeComponentsEngagementScoreAveragedTypicalActiveUser'),
                how: t('copilotAdoption.page.averagedOverActiveUsersOnlyIdleLicenceScoresZero'),
                source:
                  t('copilotAdoption.page.theGapBetweenTwoOutlinesFindingSizeIfAverage'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            <RadarChart
              axes={[
                t('copilotAdoption.page.radar.axis.frequency'),
                t('copilotAdoption.page.radar.axis.depth'),
                t('copilotAdoption.page.radar.axis.breadth'),
              ]}
              series={summary.scoreProfiles.map((p, i) => ({
                name: `${scoreProfileLabel(t, p.label)} (${formatCount(p.users)})`,
                colour: i === 0 ? '#0f6cbd' : '#107c10',
                values: [p.frequencyScore, p.depthScore, p.breadthScore],
              }))}
            />
            {summary.championProfileWithheld && (
              <Text size={200} block className={styles.muted}>
                {t('copilotAdoption.page.championProfileWithheld', { min: formatNumber(PRIVACY_FLOOR) })}
              </Text>
            )}
          </div>
        </Card>
      )}

      {(summary.intensityByDepartment.length > 0 || summary.smallestGroupsWithheld?.includes('fewActiveDepartments')) && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.usageFrequencyIntensity')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.twoDepartmentsSameAdoptionRateSitOppositeCornersChart')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.usageFrequencyIntensity2')}
              content={{
                what: t('copilotAdoption.page.eachDepartmentPlottedOftenUsersOpenCopilotHorizontalAgainst'),
                how: t('copilotAdoption.page.onlyUsersWereActiveLeastOnceAveragedUnusedLicences', { v0: formatNumber(o.habitBucketNormalisationDays), v1: formatNumber(o.minSeatsPerSegment) }),
                formula:
                  t('copilotAdoption.page.intensityFormula', { normalisationDays: formatNumber(o.habitBucketNormalisationDays), windowDays: formatNumber(o.windowDays) }),
                source:
                  t('copilotAdoption.page.bottomRightFrequentButShallowThoseUsersNeedRicher'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            {summary.intensityByDepartment.length > 0 && <IntensityScatter points={summary.intensityByDepartment} options={o} />}
            <SmallestGroupWithheldNote withheld={summary.smallestGroupsWithheld} breakdowns={['departments', 'fewActiveDepartments']} />
          </div>
        </Card>
      )}

      {(summary.concentrationWithheld || summary.concentration.length > 0) && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.howConcentratedUsage')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.shareAllCopilotActivityCohortActiveLicensedUsersHeaviest')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.howConcentratedUsage2')}
              content={{
                what: t('copilotAdoption.page.activeLicensedUsersRankedInteractionCountCutCohortsShowing'),
                how: t('copilotAdoption.page.onlyUsersWereActiveLeastOnceRankedIncludingIdle'),
                source:
                  t('copilotAdoption.page.thisFigureAdoptionPercentageHidesAdoptionSpreadEvenlyAdoption'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            {summary.concentrationWithheld
              ? <Text size={200} className={styles.muted}>{t('copilotAdoption.page.concentrationWithheld')}</Text>
              : <ConcentrationBar bands={summary.concentration} />}
          </div>
        </Card>
      )}

      {summary.weeklyVolumeTrend.length > 1 && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.whoDoingCopilotWork')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.theSameWeeklyVolumeCompositionComparisonTotalHeightAll')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.whoDoingCopilotWork2')}
              content={{
                what: t('copilotAdoption.page.weeklyCopilotInteractionsStackedTotalMakeUpReadableOnce'),
                how: t('copilotAdoption.page.drawnSameSeriesVolumeChartAboveButHiddenWhen'),
                source:
                  t('copilotAdoption.page.worthStatingTradeOffOnlyBottomBandSitsFlat'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            {hasWithheldPoints(summary.weeklyVolumeTrend) ? (
              <MessageBar intent="info">
                <MessageBarBody>{t('copilotAdoption.page.compositionHiddenFewPeople', { min: formatNumber(PRIVACY_FLOOR) })}</MessageBarBody>
              </MessageBar>
            ) : hasTrendGaps(summary.weeklyVolumeTrend) ? (
              <MessageBar intent="warning">
                <MessageBarBody>{t('copilotAdoption.page.compositionHiddenLeastOneCompletedWeekUnverifiableImportCoverage')}</MessageBarBody>
              </MessageBar>
            ) : (
              <StackedAreaChart series={summary.weeklyVolumeTrend} valueLabel={t('copilotAdoption.page.interactions')} />
            )}
          </div>
        </Card>
      )}

      {(summary.topResourceTypes.length > 0 || resourceTypesFailed(summary) || summary.resourceTypesWithheld) && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.whatCopilotReferenced')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.howMicrosoftAuditLogTypedResourcesBehindCopilotAnswers')}</Text>
            </div>
            <div className={styles.cardTools}>
              <InfoTip
                title={t('copilotAdoption.page.whatCopilotReferenced2')}
                content={{
                  what: t('copilotAdoption.page.theRawAccessedresourcesTypeValuesRecordedAgainstEachCopilot', { v0: formatNumber(o.topSegments) }),
                  how: t('copilotAdoption.page.readGroupsSeparatelyOneRankingOnlyTenantContentAnswers'),
                  source:
                    t('copilotAdoption.page.microsoftPublishesNoListPossibleValuesFieldPurviewDocumentation'),
                }}
              />
              {sql?.resourceTypes && <SqlPopover sql={sql.resourceTypes} title={t('copilotAdoption.page.sqlBehindChart3')} />}
            </div>
          </div>
          <div className={styles.cardBody}>
            {resourceTypesFailed(summary)
              ? <MessageBar intent="error"><MessageBarBody>{t('copilotAdoption.loading.resourcesFailed')}</MessageBarBody></MessageBar>
              : summary.resourceTypesWithheld
                ? <Text className={styles.muted}>{t('copilotAdoption.shared.fewPeople', { min: formatNumber(PRIVACY_FLOOR) })}</Text>
                : <ResourceTypesPanel rows={summary.topResourceTypes} />}
          </div>
        </Card>
      )}

      <SectionHead
        index={4}
        title={t('copilotAdoption.page.trendWiderReach')}
        blurb={t('copilotAdoption.page.analyst.trendBlurb')}
      />

      {summary.weeklyTrend.length > 0 && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.weeklyActiveLicensedUsers')}</Text>
              <Text size={200} block className={styles.muted}>
                {t('copilotAdoption.page.singleAdoptionRateCannotShowWhetherEnablementProgrammeWorking', {
                  v0: summary.coworkDetected ? ` ${t('copilotAdoption.page.theSecondLineTracksMicrosoftCopilotCoworkAdoption')}` : '',
                })}
              </Text>
            </div>
            <div className={styles.cardTools}>
              <InfoTip
                title={t('copilotAdoption.page.weeklyActiveLicensedUsers2')}
                content={{
                  what: t('copilotAdoption.page.distinctLicensedUsersLeastOneCopilotInteractionEachCalendar'),
                  how: t('copilotAdoption.page.weeksStartMondayCountedUtcCurrentPartialWeekExcluded'),
                  source:
                    t('copilotAdoption.page.sixMonthsCompletedHistoryRegardlessPeriodSelectedAboveTrend'),
                }}
              />
              {sql?.weeklyTrend && <SqlPopover sql={sql.weeklyTrend} title={t('copilotAdoption.page.sqlBehindChart4')} />}
            </div>
          </div>
          <div className={styles.cardBody}>
            <TimeSeriesChart series={summary.weeklyTrend} valueLabel={t('copilotAdoption.page.users')} gapNote={t('copilotAdoption.page.trendGapNote')} />
          </div>
        </Card>
      )}

      {summary.weeklyVolumeTrend.length > 0 && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.weeklyCopilotVolume')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.interactionsPeopleLicensedAgainstUnlicensedHeadcountFlattenWhileVolume')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.weeklyCopilotVolume2')}
              content={{
                what: t('copilotAdoption.page.totalCopilotInteractionsEachWeekSplitWhetherPersonHolds'),
                how: t('copilotAdoption.page.countsInteractionsPeopleCurrentPartialWeekExcludedUnverifiableAudit'),
                source:
                  t('copilotAdoption.page.bothSeriesComeOnePassOverCopilotAuditLog'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            <TimeSeriesChart series={summary.weeklyVolumeTrend} valueLabel={t('copilotAdoption.page.interactions2')} gapNote={t('copilotAdoption.page.trendGapNote')} />
          </div>
        </Card>
      )}

      {summary.combinedByDepartment.length > 0 && (
        <Card>
          <div className={styles.cardHead}>
            <div>
              <Text weight="semibold" size={400}>{t('copilotAdoption.page.licensedUnlicensedSideSide')}</Text>
              <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.departmentIdleLicencesHeavyUnlicensedUseLicenceAllocationProblem')}</Text>
            </div>
            <InfoTip
              title={t('copilotAdoption.page.licensedUnlicensedSideSide2')}
              content={{
                what: t('copilotAdoption.page.forEachDepartmentMuchCopilotLicencesUsedMuchCopilot'),
                how: t('copilotAdoption.page.bothInteractionsPerUserColumnsNormalisedDayMonthLicensed', { v0: formatNumber(o.habitBucketNormalisationDays), v1: formatNumber(o.minSeatsPerSegment) }),
                source:
                  t('copilotAdoption.page.theShadingMarksOutliersEachColumnLookDepartmentRight'),
              }}
            />
          </div>
          <div className={styles.cardBody}>
            <CombinedSegmentTable
              rows={summary.combinedByDepartment}
              agentTotals={summary}
              minSeatsPerSegment={o.minSeatsPerSegment}
            />
            <SmallestGroupWithheldNote
              withheld={summary.smallestGroupsWithheld}
              breakdowns={['departments', 'unlicensedDepartments', 'agentDepartments', 'builderDepartments']}
            />
          </div>
        </Card>
      )}

      {summary.adoptionByCountry.length > 0 && (
        <Card>
          <Text weight="semibold" size={400}>{t('copilotAdoption.page.adoptionCountry')}</Text>
          <Text size={200} block className={styles.muted}>{t('copilotAdoption.page.theSameMeasuresDepartmentTableOrganisationsRunEnablementRegionally')}</Text>
          <div className={styles.cardBody}>
            <SegmentTable rows={summary.adoptionByCountry} segmentLabel={t('copilotAdoption.page.country')} bands={bandThresholds} />
            <SmallestGroupWithheldNote withheld={summary.smallestGroupsWithheld} breakdowns={['countries']} />
          </div>
        </Card>
      )}
    </>
  );
}

function AccountabilityRollupTable({
  rows,
  segmentLabel,
}: {
  rows: AccountabilityRollupRow[] | null | undefined;
  segmentLabel: string;
}) {
  const styles = useStyles();
  const t = useT();

  // The roll-up is absent whenever the analysis returned early - a failed licence-types query
  // leaves the summary marked incomplete with none of the accountability fields populated - so
  // this cannot assume the server supplied an array.
  if (!rows || rows.length === 0) {
    return <Text className={styles.muted}>{t('copilotAdoption.page.notEnoughLicensedUsersAnyAccountableGroupBreakDown')}</Text>;
  }

  return (
    <table className={styles.skuTable}>
      <thead>
        <tr>
          <th className={styles.skuCell}>{segmentLabel}</th>
          <th className={styles.skuCell}>{t('copilotAdoption.page.seats2')}</th>
          <th className={styles.skuCell}>{t('copilotAdoption.page.adoption')}</th>
          <th className={styles.skuCell}>{t('copilotAdoption.page.habit')}</th>
          <th className={styles.skuCell}>{t('copilotAdoption.page.reclaimTier')}</th>
          <th className={styles.skuCell}>{t('copilotAdoption.page.actionCounts')}</th>
        </tr>
      </thead>
      <tbody>
        {rows.map((row) => {
          const segment = row.emptySegmentKey && ACCOUNTABILITY_EMPTY_SEGMENT_KEYS[row.emptySegmentKey]
            ? t(ACCOUNTABILITY_EMPTY_SEGMENT_KEYS[row.emptySegmentKey])
            : row.segment;

          return (
            <tr key={row.segment}>
              <td className={styles.skuCell}>{segment}</td>
              <td className={styles.skuCell}>{formatCount(row.licensedUsers)}</td>
              <td className={styles.skuCell}>
                {t('copilotAdoption.page.active', {
                  v0: formatPct(row.adoptionRatePct),
                  v1: formatCount(row.activeUsers),
                })}
              </td>
              <td className={styles.skuCell}>
                {row.habitualUsers == null ? <FewPeopleDash /> : t('copilotAdoption.page.habitual', {
                  v0: formatPct(row.licensedUsers === 0 ? 0 : (row.habitualUsers / row.licensedUsers) * 100),
                  v1: formatCount(row.habitualUsers),
                })}
              </td>
              <td className={styles.skuCell}>
                {row.reclaimableSeats == null ? <FewPeopleDash /> : t('copilotAdoption.page.reclaimableCertainProbableReview', {
                  v0: formatCount(row.reclaimableSeats),
                  v1: formatCount(row.reclaimCertainSeats),
                  v2: formatCount(row.reclaimProbableSeats),
                  v3: formatCount(row.reclaimReviewSeats),
                })}
              </td>
              <td className={styles.skuCell}>
                {row.opportunityUsers == null ? <FewPeopleDash /> : t('copilotAdoption.page.needActionReclaimWinBackCoachBroadenDeepenReview', {
                  v0: formatCount(row.opportunityUsers),
                  v1: formatCount(row.reclaimUsers),
                  v2: formatCount(row.reengageUsers),
                  v3: formatCount(row.coachUsers),
                  v4: formatCount(row.broadenUsers),
                  v5: formatCount(row.growUsers),
                  v6: formatCount(row.reviewUsers),
                })}
              </td>
            </tr>
          );
        })}
      </tbody>
    </table>
  );
}

/**
 * The methodology tab.
 *
 * Not optional decoration: the first question asked about any adoption figure is "how did you get
 * that?", and a report used to justify licence spend has to be able to answer it without someone
 * reading the source code.
 */
function MethodTab({ summary }: { summary: CopilotAdoptionSummary }) {
  const styles = useStyles();
  const t = useT();
  const tNode = useTNode();
  const o = summary.options;
  const weights = [o.frequencyWeight, o.depthWeight, o.breadthWeight];
  const weightSum = weights.reduce((total, w) => total + w, 0);
  // Arithmetic uses the exact denominator; full marks need the next whole active day.
  const frequencyTargetExact = Math.max(1, o.windowDays * (o.workingDaysPerWeek / 7) * o.frequencyTargetRatio);
  const frequencyTargetDays = Math.ceil(frequencyTargetExact);
  // Mirrors CopilotAdoptionScoring.OpportunityCopilotTargetForWindow. The Copilot opportunity target is
  // the only one of the four that is a raw total rather than a per-active-day average, so it is scaled
  // from its basis period to the selected window. Quoting the unscaled number here would document a
  // formula that cannot reproduce the scores shown on the Licence opportunities tab.
  // Shown as the computation rather than a rounded product: printing "64.3" at a 90-day period would put
  // the published formula on the wrong side of the recommendation bar for a candidate sitting exactly on
  // it. `approx` is for prose only, never for the formula.
  const opportunityCopilotTargetExpression =
    `${formatNumber(o.opportunityCopilotTarget)} x ${formatNumber(o.windowDays)} / ${formatNumber(o.opportunityCopilotTargetBasisDays)}`;
  const opportunityCopilotTargetApprox =
    Math.round(
      Math.max(
        1,
        (o.opportunityCopilotTarget * Math.max(1, o.windowDays)) /
          Math.max(1, o.opportunityCopilotTargetBasisDays),
      ) * 10,
    ) / 10;
  // The worked example below has to be computed, not asserted: at a 7-day period half the frequency
  // target is fewer than depthMinActiveDays, so hard-coding full depth would print a score the scorer
  // would never produce - in a panel whose entire purpose is to reproduce the scorer. Active days are a
  // count of distinct calendar dates, so the example uses a whole number.
  const exampleActiveDays = Math.max(1, Math.round(frequencyTargetExact / 2));
  const exampleFrequency = Math.min(1, exampleActiveDays / frequencyTargetExact);
  const exampleDepthConfidence = Math.min(1, exampleActiveDays / Math.max(1, o.depthMinActiveDays));
  const exampleScore = Math.round(
    ((exampleFrequency * o.frequencyWeight +
      1 * exampleDepthConfidence * o.depthWeight +
      (1 / o.breadthTargetApps) * o.breadthWeight) /
      (weightSum || 1)) *
      100,
  );

  return (
    <Card>
      <Accordion multiple collapsible defaultOpenItems={['score']}>
        <AccordionItem value="score">
          <AccordionHeader>{t('copilotAdoption.page.howEngagementScoreCalculated')}</AccordionHeader>
          <AccordionPanel>
            <div className={styles.method}>
              <ScoreSettingsMethodNote options={o} />
              <Text>{t('copilotAdoption.page.eachLicensedUserGetsScoreOutBuiltThreeComponents')}</Text>
              <Text>
                {tNode('copilotAdoption.page.howManyDistinctDaysUsedCopilotAgainstTargetWorking', {
                  heading: <strong>{t('copilotAdoption.page.frequencyScore', { v0: formatPct(weightSharePct(o.frequencyWeight, weights)) })}</strong>,
                  targetRatio: formatPct(o.frequencyTargetRatio * 100),
                  workingDays: formatNumber(o.workingDaysPerWeek),
                  windowDays: formatNumber(o.windowDays),
                  targetDays: <strong>{t('copilotAdoption.page.activeDays', { v0: formatNumber(frequencyTargetDays) })}</strong>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.interactionsPerActiveDayAgainstTargetPerDayWhat', {
                  heading: <strong>{t('copilotAdoption.page.depth', { v0: formatPct(weightSharePct(o.depthWeight, weights)) })}</strong>,
                  target: formatNumber(o.depthTargetInteractionsPerActiveDay),
                  active: <em>{t('copilotAdoption.page.active3')}</em>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.becauseDepthDividesNumberUserControlsScaledDownActive', {
                  minDays: formatNumber(o.depthMinActiveDays),
                  fewer: <em>{t('copilotAdoption.page.fewer')}</em>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.howManyDistinctCopilotSurfacesTeamsWordOutlookCopilot', {
                  heading: <strong>{t('copilotAdoption.page.breadth', { v0: formatPct(weightSharePct(o.breadthWeight, weights)) })}</strong>,
                  target: formatNumber(o.breadthTargetApps),
                })}
              </Text>
              <Text>{t('copilotAdoption.page.eachComponentRatioCappedBeforeWeightedNothingAboveTarget')}</Text>
              <div className={styles.formula}>
                {[
                  t('copilotAdoption.page.frequencyMinActivedaysExpectedactivedays'),
                  t('copilotAdoption.page.confidenceMinActivedays', { v0: formatNumber(o.depthMinActiveDays) }),
                  t('copilotAdoption.page.depthMinInteractionsActivedaysConfidence', { v0: formatNumber(o.depthTargetInteractionsPerActiveDay) }),
                  t('copilotAdoption.page.breadthMinAppsused', { v0: formatNumber(o.breadthTargetApps) }),
                  '',
                  `${t('copilotAdoption.page.scoreFrequencyDepthBreadth', {
                    v0: formatNumber(o.frequencyWeight),
                    v1: formatNumber(o.depthWeight),
                    v2: formatNumber(o.breadthWeight),
                  })}\n        / ${formatNumber(weightSum)} x 100`,
                ].join('\n')}
              </div>
              <Text>
                {tNode('copilotAdoption.page.overDayPeriodFrequencyTargetActiveDaysUserActive', {
                  heading: <strong>{t('copilotAdoption.page.workedExample')}</strong>,
                  windowDays: formatNumber(o.windowDays),
                  frequencyTargetDays: formatNumber(frequencyTargetDays),
                  exampleActiveDays: formatNumber(exampleActiveDays),
                  depthTarget: formatNumber(o.depthTargetInteractionsPerActiveDay),
                  exampleScore: formatNumber(exampleScore),
                  confidence:
                    exampleDepthConfidence < 1
                      ? t('copilotAdoption.page.overShortPeriodActiveDaysNeededFullConfidenceDepth', {
                          v0: formatNumber(exampleActiveDays),
                          v1: formatNumber(o.depthMinActiveDays),
                          v2: formatPct(exampleDepthConfidence * 100),
                        })
                      : t('copilotAdoption.page.activeDaysAboveDepthConfidenceFactorHereChangeNumber', {
                          v0: formatNumber(exampleActiveDays),
                          v1: formatNumber(o.depthMinActiveDays),
                        }),
                })}
              </Text>
            </div>
          </AccordionPanel>
        </AccordionItem>

        <AccordionItem value="bands">
          <AccordionHeader>{t('copilotAdoption.page.whatEngagementBandsHabitBucketsMean')}</AccordionHeader>
          <AccordionPanel>
            <div className={styles.method}>
              <Text>
                {tNode('copilotAdoption.page.turnScoreDecisionChampionAboveEstablishedDevelopingTriallingPoint', {
                  bands: <strong>{t('copilotAdoption.page.bands')}</strong>,
                  championScore: formatNumber(o.championScore),
                  establishedScore: formatNumber(o.establishedScore),
                  developingScore: formatNumber(o.developingScore),
                  habitualUsers: <strong>{t('copilotAdoption.page.establishedAboveWhatHabitualUsersCounts')}</strong>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.usersActivityPeriodNeverScoredAllScoreZeroPut', {
                  no: <em>{t('copilotAdoption.page.no2')}</em>,
                  dormant: <em>{t('copilotAdoption.page.dormant')}</em>,
                  historyDays: formatNumber(o.historyDays),
                  neverUsed: <em>{t('copilotAdoption.page.neverUsed2')}</em>,
                  idleSeats: <strong>{t('copilotAdoption.page.idleSeats')}</strong>,
                  not: <em>{t('copilotAdoption.page.not')}</em>,
                  reclaimableLicences: <strong>{t('copilotAdoption.page.reclaimableLicences')}</strong>,
                  certain: <em>{t('copilotAdoption.page.certain2')}</em>,
                  probable: <em>{t('copilotAdoption.page.probable2')}</em>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.answersNarrowerQuestionNoWeightingWhatMakesUsefulSceptical', {
                  heading: <strong>{t('copilotAdoption.page.howOftenPeopleOpenCopilot3')}</strong>,
                  infrequentMax: formatNumber(o.habitModerateMinDays - 1),
                  moderateMin: formatNumber(o.habitModerateMinDays),
                  moderateMax: formatNumber(o.habitFrequentMinDays - 1),
                  frequentMin: formatNumber(o.habitFrequentMinDays),
                  frequentMax: formatNumber(o.habitDailyMinDays - 1),
                  dailyMin: formatNumber(o.habitDailyMinDays),
                })}
              </Text>
              <Text>{t('copilotAdoption.page.becauseReportingPeriodAdjustableActiveDaysRestatedDaysPer', { v0: formatNumber(o.habitBucketNormalisationDays) })}</Text>
              <div className={styles.formula}>
                {t('copilotAdoption.page.dayspermonthRoundActivedays2', { v0: formatNumber(o.habitBucketNormalisationDays), v1: formatNumber(o.windowDays) })}
              </div>
              <Text>
                {tNode('copilotAdoption.page.theHabitPercentagesShareUsersAllLicencesSomeoneNever', {
                  active: <em>{t('copilotAdoption.page.active3')}</em>,
                })}
              </Text>
            </div>
          </AccordionPanel>
        </AccordionItem>

        <AccordionItem value="actions">
          <AccordionHeader>{t('copilotAdoption.page.howRecommendedActionChosen')}</AccordionHeader>
          <AccordionPanel>
            <div className={styles.method}>
              <Text>{t('copilotAdoption.page.everyLicensedUserGetsExactlyOneRecommendedActionCounts')}</Text>
              <ActionPlan actions={summary.actionPlan} options={o} />
              <Text className={styles.muted}>{t('copilotAdoption.page.onScreenEachUserCarriesTwoWordTagMeaning')}</Text>
            </div>
          </AccordionPanel>
        </AccordionItem>

        <AccordionItem value="opportunity">
          <AccordionHeader>{t('copilotAdoption.page.howLicenceCandidatesRanked')}</AccordionHeader>          <AccordionPanel>
            <div className={styles.method}>
              <Text>
                {tNode('copilotAdoption.page.unlicensedUsersScoredOutFourWeightedSignalsWeightingSet', {
                  provenDemand: <strong>{t('copilotAdoption.page.provenDemand')}</strong>,
                  minDays: formatNumber(o.opportunityProvenDemandMinActiveDays),
                  workloadInferred: <strong>{t('copilotAdoption.page.workloadInferred')}</strong>,
                  score: formatNumber(o.opportunityRecommendScore),
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.provenDemandQualifyOwnCopilotSignalWorthScoreBar', {
                  copilotWeight: formatNumber(o.opportunityUnlicensedCopilotWeight),
                  score: formatNumber(o.opportunityRecommendScore),
                  proves: <em>{t('copilotAdoption.page.proves')}</em>,
                  otherWeights: formatNumber(
                    o.opportunityCollaborationWeight + o.opportunityEmailWeight + o.opportunityDocumentWeight,
                  ),
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.theHeaviestSignalWideMarginOnlyOneProvesDemand', {
                  heading: <strong>{t('copilotAdoption.page.alreadyUsingCopilotChatLicencePoints', { v0: formatNumber(o.opportunityUnlicensedCopilotWeight) })}</strong>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.andMakeUpRestIdentifyHeavyKnowledgeWorkersBenefit', {
                  collaboration: <strong>{t('copilotAdoption.page.teamsCollaboration', { v0: formatNumber(o.opportunityCollaborationWeight) })}</strong>,
                  email: <strong>{t('copilotAdoption.page.emailVolume', { v0: formatNumber(o.opportunityEmailWeight) })}</strong>,
                  documents: <strong>{t('copilotAdoption.page.documentWork', { v0: formatNumber(o.opportunityDocumentWeight) })}</strong>,
                })}
              </Text>
              <div className={styles.formula}>
                {[
                  t('copilotAdoption.page.copilotMinUnlicensedcopilotinteractions', { v0: opportunityCopilotTargetExpression }),
                  t('copilotAdoption.page.collabMinTeamsmessagesTeamsmeetings', { v0: formatNumber(o.opportunityCollaborationTarget) }),
                  t('copilotAdoption.page.emailMinEmailssentEmailsread', { v0: formatNumber(o.opportunityEmailTarget) }),
                  t('copilotAdoption.page.documentsMinFilesviewedoredited', { v0: formatNumber(o.opportunityDocumentTarget) }),
                  '',
                  `${t('copilotAdoption.page.scoreCopilotCollab', {
                    v0: formatNumber(o.opportunityUnlicensedCopilotWeight),
                    v1: formatNumber(o.opportunityCollaborationWeight),
                  })} ${t('copilotAdoption.page.emailDocuments', {
                    v0: formatNumber(o.opportunityEmailWeight),
                    v1: formatNumber(o.opportunityDocumentWeight),
                  })}`,
                  '',
                  `${t('copilotAdoption.page.recommendedWhenUnlicensedcopilotactivedays', {
                    v0: formatNumber(o.opportunityProvenDemandMinActiveDays),
                  })} ${t('copilotAdoption.page.provenDemand2')}`,
                  `               ${t('copilotAdoption.page.orScoreWorkloadInferred', { v0: formatNumber(o.opportunityRecommendScore) })}`,
                ].join('\n')}
              </div>
              <Text>
                {t('copilotAdoption.page.theCopilotTargetInteractionsPerDaysScaledDayPeriod', {
                  v0: formatNumber(o.opportunityCopilotTarget),
                  v1: formatNumber(o.opportunityCopilotTargetBasisDays),
                  v2: formatNumber(o.windowDays),
                  v3: formatNumber(opportunityCopilotTargetApprox),
                })}
              </Text>
              <Text>
                {t('copilotAdoption.page.eachSignalCappedTargetBeforeWeightingMattersCapSingle', {
                  v0:
                    o.opportunityCollaborationWeight + o.opportunityEmailWeight + o.opportunityDocumentWeight >=
                    o.opportunityRecommendScore
                      ? t('copilotAdoption.page.moreOne')
                      : t('copilotAdoption.page.every'),
                })}
              </Text>
              <Text>{t('copilotAdoption.page.disabledAccountsExcludedCandidateListHoweverKeptLicensedUser')}</Text>
              <Text>
                {tNode('copilotAdoption.page.method.licenceTimeSaved', {
                  heading: <strong>{t('copilotAdoption.page.method.licenceTimeSavedHeading')}</strong>,
                  meetingMinutes: formatNumber(o.copilotMinutesSavedPerMeeting, { maximumFractionDigits: 2 }),
                  mailMinutes: formatNumber(o.copilotMinutesSavedPerMailThread, { maximumFractionDigits: 2 }),
                  documentMinutes: formatNumber(o.copilotMinutesSavedPerDocument, { maximumFractionDigits: 2 }),
                })}
              </Text>
            </div>
          </AccordionPanel>
        </AccordionItem>

        <AccordionItem value="cowork">
          <AccordionHeader>{t('copilotAdoption.page.howCoworkReadinessAssessed')}</AccordionHeader>
          <AccordionPanel>
            <div className={styles.method}>
              <Text>
                {tNode('copilotAdoption.page.itRequiresMicrosoftCopilotLicencePrerequisiteThenBilledUsage', {
                  heading: <strong>{t('copilotAdoption.page.microsoftCopilotCoworkNoLicenceOwn')}</strong>,
                  policy: <em>{t('copilotAdoption.page.spendingPolicy')}</em>,
                })}
              </Text>
              <Text>{t('copilotAdoption.page.coworkAgenticDelegationLayerDescribeOutcomePlansRunsMulti')}</Text>
              <Text>
                {tNode('copilotAdoption.page.isMuchDelegableMultiStepWorkPersonCarriesFour', {
                  heading: <strong>{t('copilotAdoption.page.coordinationLoad')}</strong>,
                  meetingWeight: formatNumber(o.coworkMeetingWeight),
                  meetingTarget: formatNumber(o.coworkMeetingTarget),
                  emailWeight: formatNumber(o.coworkEmailWeight),
                  emailTarget: formatNumber(o.coworkEmailTarget),
                  collaborationWeight: formatNumber(o.coworkCollaborationWeight),
                  collaborationTarget: formatNumber(o.coworkCollaborationTarget),
                  documentWeight: formatNumber(o.coworkDocumentWeight),
                  documentTarget: formatNumber(o.coworkDocumentTarget),
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.isEngagementScoreLicensedUsersTabPlusUpPoints', {
                  heading: <strong>{t('copilotAdoption.page.copilotFluency')}</strong>,
                  uplift: formatNumber(o.coworkAgentFamiliarityUplift),
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.theBarsCoordinationLoadFluencyMoreSeparateDaysUse', {
                  load: formatNumber(o.coworkLoadMinScore),
                  fluency: formatNumber(o.coworkFluencyMinScore),
                  observed: <strong>{t('copilotAdoption.page.observedCoworkUseTestedFirstWinsOutright')}</strong>,
                  regularDays: formatNumber(o.coworkRegularMinActiveDays),
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.establishedTriallingDescribeWhatSomebodyActuallyDonePrimeCandidate', {
                  heading: <strong>{t('copilotAdoption.page.twoSixTiersEvidenceFourPredictions')}</strong>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.theRecommendedPolicyListPrimeCandidatesEveryoneAlreadyUsing', {
                  plus: <em>{t('copilotAdoption.page.plus')}</em>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.method.coworkTimeSaved', {
                  heading: <strong>{t('copilotAdoption.page.method.coworkTimeSavedHeading')}</strong>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.microsoftMetersCoworkAgainstSameCreditPoolCopilotStudio', {
                  heading: <strong>{t('copilotAdoption.page.creditFiguresSharedCopilotCreditsPoolCoworkSpend')}</strong>,
                })}
              </Text>
            </div>
          </AccordionPanel>
        </AccordionItem>

        <AccordionItem value="agents">
          <AccordionHeader>{t('copilotAdoption.page.howAgentsUnlicensedUseMeasured')}</AccordionHeader>
          <AccordionPanel>
            <div className={styles.method}>
              <Text>
                {tNode('copilotAdoption.page.anAgentAppearsHereOnlyOnceBeenInvokedCopilot', {
                  heading: <strong>{t('copilotAdoption.page.agents')}</strong>,
                  used: <em>{t('copilotAdoption.page.used')}</em>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.retireDaysUseReviewBetweenDaysWhileStillCurrent', {
                  heading: <strong>{t('copilotAdoption.page.agentVerdicts')}</strong>,
                  retireDays: formatNumber(o.agentRetireInactiveDays),
                  reviewDays: formatNumber(o.agentReviewInactiveDays),
                  minUsers: formatNumber(o.agentMinUsers),
                  newDays: formatNumber(o.agentNewDays),
                  newLabel: <em>{t('copilotAdoption.page.new')}</em>,
                })}
              </Text>
              <Text>
                {t('copilotAdoption.page.theInventoryDeliberatelyCoversShorterHistoryRestAnalysisDays', {
                  v0: formatNumber(summary.agents.historyDays),
                  v1: formatNumber(o.historyDays),
                  v2: formatNumber(o.agentRetireInactiveDays),
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.isReportedPopulationOwnRightUsingIdenticalHabitRules', {
                  heading: <strong>{t('copilotAdoption.page.unlicensedCopilotChat')}</strong>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.ranksActiveLicensedUsersInteractionCountCutsPercentileCohorts', {
                  heading: <strong>{t('copilotAdoption.page.usageConcentration')}</strong>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.isDomainEachPersonSignNameLowerCasedTenant', {
                  heading: <strong>{t('copilotAdoption.page.emailDomain')}</strong>,
                  home: <em>{t('copilotAdoption.page.home')}</em>,
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.reCalculatesEveryFigurePageDomainPeopleSimplyHide', {
                  heading: <strong>{t('copilotAdoption.page.filteringEmailDomain')}</strong>,
                })}
              </Text>
            </div>
          </AccordionPanel>
        </AccordionItem>

        <AccordionItem value="sources">
          <AccordionHeader>{t('copilotAdoption.page.whereDataComes')}</AccordionHeader>          <AccordionPanel>
            <div className={styles.method}>
              <Text>
                {summary.dataSources.auditAvailable
                  ? tNode('copilotAdoption.page.sources.audit.available', {
                      heading: <strong>{t('copilotAdoption.page.copilotAuditLog')}</strong>,
                    })
                  : tNode('copilotAdoption.page.sources.audit.noData', {
                      heading: <strong>{t('copilotAdoption.page.copilotAuditLog')}</strong>,
                    })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.microsoftSaysAuditLogAggregatesIntendedMatchOfficialCopilot', {
                  heading: <strong>{t('copilotAdoption.page.whyDiffersMicrosoftReport')}</strong>,
                  link: <Link href={MICROSOFT_COPILOT_USAGE_REPORT_FAQ_URL} target="_blank" rel="noreferrer">{t('copilotAdoption.page.copilotUsageReportFaq')}</Link>,
                  windowDays: formatNumber(o.windowDays),
                })}
              </Text>
              <Text>
                {tNode('copilotAdoption.page.microsoftAlsoStatesUnlicensedCopilotChatUsageAvailableThrough', {
                  heading: <strong>{t('copilotAdoption.page.whyAuditLogStillRightSourceHere')}</strong>,
                  link: <Link href={MICROSOFT_COPILOT_USAGE_REPORT_API_URL} target="_blank" rel="noreferrer">{t('copilotAdoption.page.copilotUsageReportApi')}</Link>,
                })}
              </Text>
              <Text>
                {summary.dataSources.copilotUsageReportAvailable
                  ? tNode('copilotAdoption.page.sources.copilotUsageReport.snapshot', {
                      heading: <strong>{t('copilotAdoption.page.microsoftCopilotUsageReport')}</strong>,
                      date: formatDate(summary.dataSources.copilotUsageReportDate),
                    })
                  : tNode('copilotAdoption.page.sources.copilotUsageReport.notImported', {
                      heading: <strong>{t('copilotAdoption.page.microsoftCopilotUsageReport')}</strong>,
                    })}
              </Text>
              <Text>
                {/* Under an administrator's report filter the tenant-wide report is withheld, not missing: say which. */}
                {isWithheld(summary, UNSCOPED_SECTIONS.microsoftReport)
                  ? tNode('copilotAdoption.page.microsoftReport.method.withheld', {
                      heading: <strong>{t('copilotAdoption.page.microsoftReport.methodHeading')}</strong>,
                    })
                  : summary.microsoftReportDate && summary.microsoftReportPeriodDays != null
                    ? tNode('copilotAdoption.page.microsoftReport.method.period', {
                        heading: <strong>{t('copilotAdoption.page.microsoftReport.methodHeading')}</strong>,
                        days: formatCount(summary.microsoftReportPeriodDays),
                        date: formatDate(summary.microsoftReportDate),
                      })
                    : tNode('copilotAdoption.page.microsoftReport.method.notImported', {
                        heading: <strong>{t('copilotAdoption.page.microsoftReport.methodHeading')}</strong>,
                      })}
              </Text>
              <Text>
                {summary.dataSources.m365UsageReportsAvailable
                  ? tNode('copilotAdoption.page.sources.m365UsageReports.snapshot', {
                      heading: <strong>{t('copilotAdoption.page.microsoftUsageReports')}</strong>,
                      date: formatDate(summary.dataSources.m365UsageReportDate),
                    })
                  : tNode('copilotAdoption.page.sources.m365UsageReports.notImported', {
                      heading: <strong>{t('copilotAdoption.page.microsoftUsageReports')}</strong>,
                    })}
              </Text>
              <Text className={styles.muted}>
                {t('copilotAdoption.page.analysisGeneratedCovering', {
                  v0: formatDate(summary.generatedUtc),
                  v1: formatDate(summary.fromUtc),
                  v2: formatDate(summary.toUtc),
                })}
              </Text>
            </div>
          </AccordionPanel>
        </AccordionItem>

        <AccordionItem value="skus">
          <AccordionHeader>{t('copilotAdoption.page.whichSkusWereCountedCopilotLicences')}</AccordionHeader>
          <AccordionPanel>
            <div className={styles.method}>
              <Text>{t('copilotAdoption.page.microsoftShipsCopilotBrandedSkusMicrosoftCopilotLicenceCopilot')}</Text>
              <SeatLicenceTable licences={summary.seatLicenceTypes ?? []} />
            </div>
          </AccordionPanel>
        </AccordionItem>
      </Accordion>
    </Card>
  );
}

/**
 * The Licensed users tab, split into the list and the seat holders' time saved when there is an
 * estimate to show - the same section strip the Licence opportunities and Cowork tabs use.
 *
 * The time-saved model is a view the reader opens, not a panel above the list: the list is what the
 * tab is for, and fifty rows should not start below a calculator. The list stays mounted while the
 * other section is open, so its filters and page survive the round trip.
 */
function LicensedTabSections({
  section,
  onSectionChange,
  timeSaved,
  children,
}: {
  section: LicensedSection;
  onSectionChange: (section: LicensedSection) => void;
  /** The seat holders' time-saved model, or null when there is no estimate to show. */
  timeSaved: ReactNode;
  /** The list, or the note standing in for it. */
  children: ReactNode;
}) {
  const styles = useStyles();
  const t = useT();
  if (!timeSaved) return <>{children}</>;

  return (
    <div>
      <div className={styles.sectionNav} data-print="hide">
        <TabList
          selectedValue={section}
          onTabSelect={(_e: unknown, d: { value: unknown }) => onSectionChange(d.value as LicensedSection)}
          aria-label={t('copilotAdoptionUsers.licensed.sections.ariaLabel')}
        >
          <Tab value="people" icon={<PeopleList20Regular />}>
            {t('copilotAdoptionUsers.licensed.sections.people')}
          </Tab>
          <Tab value="timeSaved" icon={<Clock20Regular />}>
            {t('copilotAdoptionUsers.licensed.sections.timeSaved')}
          </Tab>
        </TabList>
      </div>

      <div role="tabpanel" aria-label={t('copilotAdoptionUsers.licensed.sections.people')} hidden={section !== 'people'}>
        {children}
      </div>

      <div role="tabpanel" aria-label={t('copilotAdoptionUsers.licensed.sections.timeSaved')} hidden={section !== 'timeSaved'}>
        {timeSaved}
      </div>
    </div>
  );
}

/** The Executive view keeps only the board-pack headlines; the Analyst view keeps the full KPI set. */
function buildExecutiveKpis(
  summary: CopilotAdoptionSummary,
  t: TFunction,
  timeSaved: TimeSavedAssumptions,
  cohorts: TimeSavedCohorts,
  onOpenTab?: OpenTab,
  canSeePii = true,
): KpiDefinition[] {
  const executiveKeys = new Set([
    'licensed',
    'adoption',
    'habit',
    'reclaim',
    'unlicensed',
    'candidates',
    'licenceTimeSaved',
    'seatHolderTimeSaved',
    'coworkTimeSaved',
  ]);
  return buildKpis(summary, t, timeSaved, cohorts, onOpenTab, canSeePii).filter((item) => executiveKeys.has(item.key));
}

/**
 * The two modelled time-back figures, promoted to the overview - one tile per decision.
 *
 * "Time back from licensing" sizes buying Copilot licences for the people recommended for one, with
 * minutes evidenced by published Copilot studies. "Time back from Cowork" sizes enabling Cowork, paid
 * for in Copilot Credits, for the people ready for it now - on top of what their licences already
 * save, and resting on an assumption no study has tested. They are never added together: they justify
 * different decisions on different evidence, and a sum would recreate the blended figure that let
 * Copilot's evidence stand behind Cowork's.
 *
 * Built from the same projections, assumptions and cohorts as the tabs that explain them - the
 * reader's own for this session, or the product defaults - so the overview can never quote a model
 * differently from its tab, or for different people: a reader who chose to model every licence
 * candidate or every Copilot seat holder on a tab sees that figure here too, and so does a tenant
 * where nobody is recommended. Each is badged and drawn as modelled, links to its tab, and is absent
 * rather than a modelled zero when there is nobody to model. The values use compact numbers where they
 * are shorter in the reader's language, so a seven-digit range still fits the tile and the "h" never
 * wraps onto a line of its own.
 */
function buildTimeSavedKpis(
  summary: CopilotAdoptionSummary,
  t: TFunction,
  assumptions: TimeSavedAssumptions,
  cohorts: TimeSavedCohorts,
  onOpenTab?: OpenTab,
  canSeePii = true,
): KpiDefinition[] {
  const o = summary.options;
  const items: KpiDefinition[] = [];
  const percent = formatNumber(assumptions.conservativeRatio * 100, { maximumFractionDigits: 1 });
  const minutes = (value: number) => formatNumber(value, { maximumFractionDigits: 2 });

  const licenceCohort = resolveTimeSavedCohort(
    cohorts.licence,
    projectLicenceTimeSaved(summary.licenceOpportunityEstimate, assumptions, o),
    projectLicenceTimeSaved(summary.licenceAllCandidatesEstimate, assumptions, o),
  );
  if (licenceCohort) {
    const licence = licenceCohort.projection;
    const everyone = licenceCohort.cohort === 'all';
    items.push({
      key: 'licenceTimeSaved',
      label: t('copilotAdoption.page.kpi.licenceTimeSaved.label'),
      value: t('copilotAdoption.page.kpi.hoursValue', { range: compactHoursRange(t, licence.hoursLow, licence.hoursHigh) }),
      // A capped list cannot say "all": every candidate past its limit is missing, so the figure is a floor.
      hint: everyone
        ? licence.candidatesCapped
          ? t('copilotAdoption.page.kpi.licenceTimeSaved.hintAllCapped', { users: formatCount(licence.cohortUsers) })
          : t(
              plural(licence.cohortUsers, 'copilotAdoption.page.kpi.licenceTimeSaved.hintAll.one', 'copilotAdoption.page.kpi.licenceTimeSaved.hintAll.other'),
              { users: formatCount(licence.cohortUsers) },
            )
        : t(
            plural(licence.cohortUsers, 'copilotAdoption.page.kpi.licenceTimeSaved.hint.one', 'copilotAdoption.page.kpi.licenceTimeSaved.hint.other'),
            { users: formatCount(licence.cohortUsers) },
          ),
      tone: 'opportunity',
      modelledBadge: t(licence.partialData
        ? 'copilotAdoptionTimeSaved.licence.partialBadge'
        : 'copilotAdoption.page.kpi.modelledBadge'),
      action: onOpenTab
        ? { label: t('copilotAdoption.page.kpi.licenceTimeSaved.open'), onClick: () => onOpenTab('opportunities') }
        : undefined,
      info: {
        what: everyone
          ? licence.candidatesCapped
            ? t('copilotAdoption.page.kpi.licenceTimeSaved.whatAllCapped', { users: formatCount(licence.cohortUsers) })
            : t('copilotAdoption.page.kpi.licenceTimeSaved.whatAll')
          : t('copilotAdoption.page.kpi.licenceTimeSaved.what'),
        how: t('copilotAdoption.page.kpi.licenceTimeSaved.how')
          + (licence.partialData ? ' ' + t('copilotAdoptionTimeSaved.licence.assumption.partialData') : ''),
        formula: t('copilotAdoption.page.kpi.licenceTimeSaved.formula', {
          meeting: minutes(assumptions.meetingMinutes),
          email: minutes(assumptions.emailMinutes),
          document: minutes(assumptions.documentMinutes),
          percent,
        }),
        source: t('copilotAdoption.page.kpi.licenceTimeSaved.source'),
      },
    });
  }

  const seatTime = projectSeatHolderTimeSaved(summary.seatHolderTimeSavedEstimate, assumptions);
  if (summary.seatHolderTimeSavedWithheld) {
    items.push({
      key: 'seatHolderTimeSaved',
      label: t('copilotAdoption.page.kpi.seatHolderTimeSaved.label'),
      value: '\u2014',
      hint: t('copilotAdoption.page.kpi.seatHolderTimeSaved.withheld'),
      info: { what: t('copilotAdoption.page.kpi.seatHolderTimeSaved.what') },
    });
  } else if (seatTime && seatTime.cohortUsers > 0) {
    items.push({
      key: 'seatHolderTimeSaved',
      label: t('copilotAdoption.page.kpi.seatHolderTimeSaved.label'),
      value: t('copilotAdoption.page.kpi.hoursValue', { range: compactHoursRange(t, seatTime.hoursLow, seatTime.hoursHigh) }),
      hint: t(
        plural(seatTime.cohortUsers, 'copilotAdoption.page.kpi.seatHolderTimeSaved.hint.one', 'copilotAdoption.page.kpi.seatHolderTimeSaved.hint.other'),
        { users: formatCount(seatTime.cohortUsers) },
      ),
      tone: 'opportunity',
      modelledBadge: t('copilotAdoption.page.kpi.modelledBadge'),
      action: onOpenTab && canSeePii ? { label: t('copilotAdoption.page.kpi.seatHolderTimeSaved.open'), onClick: () => onOpenTab('licensed', 'timeSaved') } : undefined,
      info: {
        what: t('copilotAdoption.page.kpi.seatHolderTimeSaved.what'),
        how: t('copilotAdoption.page.kpi.seatHolderTimeSaved.how'),
        formula: t('copilotAdoption.page.kpi.seatHolderTimeSaved.formula', {
          outlook: minutes(assumptions.seatOutlookMinutes),
          office: minutes(assumptions.seatOfficeMinutes),
          meeting: minutes(assumptions.seatMeetingMinutes),
          other: minutes(assumptions.seatUncreditedMinutes),
          percent,
        }),
        source: t('copilotAdoption.page.kpi.seatHolderTimeSaved.source'),
      },
    });
  }

  if (summary.coworkReadinessAvailable && !summary.coworkReadinessWithheld) {
    const { ready, full } = projectCoworkAdoption(summary, assumptions, o);
    const coworkCohort = resolveTimeSavedCohort(
      cohorts.cowork,
      ready,
      full,
      projectCoworkTimeSaved(summary.coworkWithoutLicenceEstimate, assumptions, o),
    );
    if (coworkCohort) {
      const cowork = coworkCohort.projection;
      items.push({
        key: 'coworkTimeSaved',
        label: t(coworkCohort.cohort === 'withoutLicence'
          ? 'copilotAdoptionCowork.timeSaved.hero.licensingEyebrow'
          : 'copilotAdoption.page.kpi.coworkTimeSaved.label'),
        value: t('copilotAdoption.page.kpi.hoursValue', { range: compactHoursRange(t, cowork.hoursLow, cowork.hoursHigh) }),
        hint: (
          coworkCohort.cohort === 'recommended'
            ? t(
                plural(cowork.cohortUsers, 'copilotAdoption.page.kpi.coworkTimeSaved.hintReady.one', 'copilotAdoption.page.kpi.coworkTimeSaved.hintReady.other'),
                { users: formatCount(cowork.cohortUsers) },
              )
            : coworkCohort.cohort === 'withoutLicence'
              ? t(
                  plural(cowork.cohortUsers, 'copilotAdoption.page.kpi.coworkTimeSaved.hintWithoutLicence.one', 'copilotAdoption.page.kpi.coworkTimeSaved.hintWithoutLicence.other'),
                  { users: formatCount(cowork.cohortUsers) },
                )
              : t(
                  plural(cowork.cohortUsers, 'copilotAdoption.page.kpi.coworkTimeSaved.hintCeiling.one', 'copilotAdoption.page.kpi.coworkTimeSaved.hintCeiling.other'),
                  { users: formatCount(cowork.cohortUsers) },
                )) + ' ' + t('copilotAdoptionCowork.coverage.period', {
                  from: formatDate(summary.fromUtc), to: formatDate(summary.toUtc),
                }),
        tone: 'opportunity',
        modelledBadge: t('copilotAdoption.page.kpi.modelledBadge'),
        action: onOpenTab
          ? { label: t('copilotAdoption.page.kpi.coworkTimeSaved.open'), onClick: () => onOpenTab('cowork') }
          : undefined,
        info: {
          what: t(coworkCohort.cohort === 'withoutLicence'
            ? 'copilotAdoptionCowork.timeSaved.hero.info.whatWithoutLicence'
            : 'copilotAdoption.page.kpi.coworkTimeSaved.what'),
          how: t('copilotAdoption.page.kpi.coworkTimeSaved.how'),
          formula: t('copilotAdoption.page.kpi.coworkTimeSaved.formula', {
            percent,
          }),
          source: t('copilotAdoption.page.kpi.coworkTimeSaved.source'),
        },
      });
    }
  }

  return items;
}

/**
 * The headline figures used by the Analyst view. The Executive view filters this list down to the
 * board-pack subset so the two views cannot drift apart.
 */
function buildKpis(
  summary: CopilotAdoptionSummary,
  t: TFunction,
  timeSaved: TimeSavedAssumptions,
  cohorts: TimeSavedCohorts,
  onOpenTab?: OpenTab,
  canSeePii = true,
): KpiDefinition[] {
  const o = summary.options;
  const seatSkus = (summary.seatLicenceTypes ?? []).filter((l) => l.isCopilotSeat);
  const scoreWeights = [o.frequencyWeight, o.depthWeight, o.breadthWeight];
  const purchasesWithheld = isWithheld(summary, UNSCOPED_SECTIONS.purchasedSeats);
  const fewPeople = t('copilotAdoption.shared.fewPeople', { min: formatNumber(PRIVACY_FLOOR) });

  // Identical unless the detail query hit its row cap. When they differ, every rate below describes
  // the scored subset, and saying so is the difference between a caveat and a wrong number.
  const capped = summary.scoredUsers > 0 && summary.scoredUsers < summary.licensedUsers;
  const denominatorNote = capped
    ? ' ' + t('copilotAdoption.page.kpi.denominatorCappedNote', {
        scored: formatCount(summary.scoredUsers),
        total: formatCount(summary.licensedUsers),
      })
    : '';

  const items: KpiDefinition[] = [
    {
      key: 'licensed',
      label: t('copilotAdoption.page.copilotLicences'),
      value: formatCount(summary.licensedUsers),
      hint: capped
        ? t('copilotAdoption.page.kpi.licensedHintCapped', { scored: formatCount(summary.scoredUsers), skus: seatSkus.length })
        : t('copilotAdoption.page.kpi.licensedHint', { skus: seatSkus.length }),
      info: {
        what: t('copilotAdoption.page.peopleHoldingLeastOneLicenceToolClassifiedMicrosoftCopilot'),
        how: t('copilotAdoption.page.countedImportedLicenceAssignmentsDeDuplicatedPerUserSomeone'),
        source:
          t('copilotAdoption.page.needsUserMetadataImportLicenceAssignmentCountPurchaseCount'),
      },
    },
    {
      key: 'purchased',
      label: t('copilotAdoption.page.purchasedSeats'),
      value: summary.purchasedCopilotSeats != null
        ? formatCount(summary.purchasedCopilotSeats)
        : purchasesWithheld ? '\u2014' : t('copilotAdoption.page.unknown'),
      hint: purchasesWithheld
        ? t('copilotAdoption.page.withheldByReportFilter')
        : summary.unassignedCopilotSeats == null
          ? t('copilotAdoption.page.kpi.grantOrganizationReadAll')
          : t('copilotAdoption.page.kpi.unassignedSeats', { count: formatCount(summary.unassignedCopilotSeats) }),
      tone: summary.unassignedCopilotSeats != null && summary.unassignedCopilotSeats > 0 ? 'critical' : undefined,
      info: {
        what: t('copilotAdoption.page.microsoftCopilotSeatsPurchasedTenantGraphSubscribedskusPrepaidunitsSeparate'),
        how: t('copilotAdoption.page.purchasedEnabledWarningSuspendedPrepaidUnitsSkusClassifiedMicrosoft'),
        source: purchasesWithheld
          ? t('copilotAdoption.page.withheldByReportFilter')
          : summary.subscribedSkusAvailable
            ? t('copilotAdoption.page.kpi.purchasedSeatsSourceImported')
            : t('copilotAdoption.page.kpi.purchasedSeatsSourceUnknown'),
      },
    },
    {
      key: 'adoption',
      label: t('copilotAdoption.page.adoptionRate3'),
      value: formatPct(summary.adoptionRatePct),
      hint: t('copilotAdoption.page.ofUsedCopilotPeriod', { v0: formatCount(summary.activeUsers), v1: formatCount(summary.scoredUsers) }),
      tone: bandTone(summary.adoptionRatePct),
      info: {
        what: t('copilotAdoption.page.theShareLicensedUsersUsedCopilotLeastOnceSelected'),
        how: t('copilotAdoption.page.deliberatelyLowBarWeakestNumberPageOneInteractionDays', { v0: formatNumber(o.windowDays) }),
        formula: t('copilotAdoption.page.active2', { v0: formatCount(summary.activeUsers), v1: formatCount(
          summary.scoredUsers,
        ), v2: t(capped ? 'copilotAdoption.page.population.analysed' : 'copilotAdoption.page.population.licensed'), v3: formatPct(summary.adoptionRatePct) }),
        source: t('copilotAdoption.page.activityComesCopilotAuditLogDayPeriodFallingBack', { v0: formatNumber(o.windowDays), v1: denominatorNote }),
      },
    },
    {
      key: 'habit',
      label: t('copilotAdoption.page.habitualUsers'),
      value: summary.habitRatePct === null ? '\u2014' : formatPct(summary.habitRatePct),
      hint: summary.habitualUsers === null
        ? fewPeople
        : t('copilotAdoption.page.haveMadeCopilotPartWorkingWeek', { v0: formatCount(summary.habitualUsers) }),
      tone: summary.habitRatePct === null ? undefined : summary.habitRatePct >= 50 ? 'good' : summary.habitRatePct >= 25 ? 'warning' : 'critical',
      info: {
        what: t('copilotAdoption.page.licensedUsersWhomCopilotRoutinePartWorkingWeekSomething'),
        how: t('copilotAdoption.page.userHabitualWhenEngagementScoreReachesOutEstablishedChampion', { v0: formatNumber(o.establishedScore) }),
        formula: summary.habitualUsers === null || summary.habitRatePct === null ? undefined : t('copilotAdoption.page.usersScoring', { v0: formatCount(summary.habitualUsers), v1: formatNumber(o.establishedScore), v2: formatCount(
          summary.scoredUsers,
        ), v3: t(capped ? 'copilotAdoption.page.population.analysed' : 'copilotAdoption.page.population.licensed'), v4: formatPct(summary.habitRatePct) }),
        source: t('copilotAdoption.page.thisFigureTracksRealisedValueAdoptionRateSitWhile', { v0: denominatorNote }),
      },
    },
    {
      key: 'reclaim',
      label: t('copilotAdoption.page.reclaimableLicences2'),
      value: formatCount(summary.reclaimableSeats),
      hint: t('copilotAdoption.page.certainProbableReviewExcluded', { v0: formatCount(summary.reclaimCertainSeats), v1: formatCount(
        summary.reclaimProbableSeats,
      ), v2: formatCount(summary.reclaimReviewSeats), v3: formatCount(summary.reclaimExcludedUsers) }),
      tone: summary.reclaimableSeats > 0 ? 'critical' : 'good',
      info: {
        what: t('copilotAdoption.page.licencesSafeEnoughIncludeActionableReclaimTotalDisabledAccounts'),
        how: t('copilotAdoption.page.newUserProtectedDaysUsingGraphUserCreateddatetimeAccount', {
          v0: formatNumber(o.reclaimGraceDays),
          v1: reclaimCaveatText(t, summary.reclaimCaveatKey, summary.reclaimCaveat),
        }),
        // Two independent mechanisms hold seats back - confidence tiering and a Microsoft
        // report-period mismatch - so the formula has to state both, or a reader adding up the band
        // breakdown finds a gap nothing on the page accounts for.
        formula: t('copilotAdoption.page.certainProbableReclaimableReviewOnlyExcludedUsersStillRemain', { v0: formatCount(summary.reclaimCertainSeats), v1: formatCount(
          summary.reclaimProbableSeats,
        ), v2: summary.reclaimSeatsHeldBackForWindowMismatch > 0
            ? ` - ${t('copilotAdoption.page.reclaimWindowMismatchDeduction', {
                count: formatCount(summary.reclaimSeatsHeldBackForWindowMismatch),
              })}`
            : '', v3: formatCount(summary.reclaimableSeats), v4: formatCount(
          summary.reclaimReviewSeats,
        ), v5: formatCount(
          summary.reclaimExcludedUsers,
        ), v6: formatCount(
          summary.neverUsedUsers,
        ), v7: formatCount(summary.dormantUsers), v8: formatCount(
          summary.reclaimSeatsFromActiveBands,
        ), v9: formatCount(summary.reclaimableSeats), v10: summary.reclaimSeatsHeldBackForWindowMismatch > 0
            ? ` + ${t('copilotAdoption.page.reclaimWindowMismatchAddBack', {
                count: formatCount(summary.reclaimSeatsHeldBackForWindowMismatch),
              })}`
            : '', v11: formatCount(
          summary.reclaimSeatsHeldBackForReview,
        ), v12: summary.reclaimSeatsNoLongerHeld > 0
            ? ` + ${t('copilotAdoption.page.reclaimNoLongerHeldAddBack', {
                count: formatCount(summary.reclaimSeatsNoLongerHeld),
              })}`
            : '',
        }),
        source:
          t('copilotAdoption.page.drillThroughLicensedUsersTabReclaimTierFilterEach'),
      },
    },
    {
      key: 'disabled-reclaim',
      label: t('copilotAdoption.page.disabledSeats'),
      value: formatCount(summary.disabledLicensedUsers),
      hint: t('copilotAdoption.page.disabledAccountsStillHoldingCopilotLicence'),
      tone: summary.disabledLicensedUsers > 0 ? 'critical' : 'good',
      info: {
        what: t('copilotAdoption.page.copilotSeatsAssignedDisabledEntraAccountsRawInventoryActionable'),
        how: t('copilotAdoption.page.countedLicensedUserRowsAccountenabledFalseIncludingAdminExcluded'),
        formula: t('copilotAdoption.page.disabledLicensedAccountCertainReclaimsDifferenceAdminExcluded', { v0: formatCount(summary.disabledLicensedUsers), v1: formatCount(
          summary.reclaimCertainSeats,
        ) }),
        source: t('copilotAdoption.page.requiresGraphUserMetadataImportPopulatedAccountenabled'),
      },
    },
    {
      key: 'score',
      label: t('copilotAdoption.page.averageEngagement'),
      value: summary.averageAdoptionScore === null ? '\u2014' : Math.round(summary.averageAdoptionScore),
      hint: summary.medianAdoptionScore === null
        ? fewPeople
        : t('copilotAdoption.page.median', { v0: formatNumber(Math.round(summary.medianAdoptionScore)) }),
      info: {
        what: t('copilotAdoption.page.theMeanEngagementScoreAcrossAllLicensedUsersIncluding'),
        how: t('copilotAdoption.page.eachUserScoreOutCombinesFrequencyDepthBreadthUnused', { v0: formatPct(
          weightSharePct(o.frequencyWeight, scoreWeights),
        ), v1: formatPct(weightSharePct(o.depthWeight, scoreWeights)), v2: formatPct(
          weightSharePct(o.breadthWeight, scoreWeights),
        ) }),
        formula: summary.averageAdoptionScore === null || summary.medianAdoptionScore === null ? undefined : t('copilotAdoption.page.meanMedian', { v0: formatNumber(Math.round(summary.averageAdoptionScore)), v1: formatNumber(Math.round(
          summary.medianAdoptionScore,
        )) }),
        source:
          t('copilotAdoption.page.theMedianShownNextMeanHandfulChampionsPullMean'),
      },
    },
  ];

  // Cowork is only claimed as a metric when Cowork was actually seen: on a tenant that has not been
  // enabled for it, "0% Cowork adoption" reads as a failure rather than as "not available here".
  if (summary.coworkDetected && summary.coworkUsers !== null && summary.coworkInteractions !== null) {
    items.push({
      key: 'cowork',
      label: summary.coworkAdoptionPct === null
        ? t('copilotAdoption.page.kpi.coworkUsageObserved')
        : t('copilotAdoption.page.coworkAdoption'),
      value: summary.coworkAdoptionPct === null ? formatCount(summary.coworkUsers) : formatPct(summary.coworkAdoptionPct),
      // Cowork use comes from the Copilot audit log only, and counts interactions, never tasks (#692).
      hint: t('copilotAdoption.page.kpi.coworkAuditHint', { interactions: formatCount(summary.coworkInteractions) }),
      tone: 'opportunity',
      info: {
        what: summary.coworkAdoptionPct === null
          ? t('copilotAdoption.page.kpi.coworkWhatUnknownEligibility')
          : t('copilotAdoption.page.kpi.coworkWhatKnownEligibility'),
        how: t('copilotAdoption.page.kpi.coworkHow'),
        source:
          t('copilotAdoption.page.coworkEligibilityControlledSpendingPolicyScopeDeprecatedCoworkAgent'),
      },
    });
  }

  if (summary.unlicensedActiveUsers > 0) {
    items.push({
      key: 'unlicensed',
      label: t('copilotAdoption.page.usingCopilotUnlicensed'),
      value: formatCount(summary.unlicensedActiveUsers),
      hint: t('copilotAdoption.page.provenDemandAlreadyUsingCopilotChatNoLicence'),
      tone: 'opportunity',
      info: {
        what: t('copilotAdoption.page.peopleNoMicrosoftCopilotLicenceNeverthelessUsedCopilotPeriod'),
        how: t('copilotAdoption.page.countedCopilotAuditLogEveryUserHoldsNoneSkus'),
        source:
          t('copilotAdoption.page.thisInvisibleMicrosoftOwnCopilotUsageReportsCoverLicensed'),
      },
    });
  }

  items.push({
    key: 'candidates',
    label: t('copilotAdoption.page.recommendedLicence'),
    value: formatCount(summary.recommendedForLicence),
    hint: t('copilotAdoption.page.heavyMicrosoftUsersStrongBusinessCase'),
    tone: 'opportunity',
    info: {
      what: t('copilotAdoption.page.unlicensedUsersRecommendedLicenceEitherAlreadyUseCopilotLeast', { v0: formatNumber(o.opportunityProvenDemandMinActiveDays), v1: formatNumber(o.opportunityRecommendScore) }),
      how: t('copilotAdoption.page.fourWeightedSignalsAlreadyUsingCopilotChatLicencePoints', {
        v0: formatNumber(o.opportunityUnlicensedCopilotWeight),
        v1: formatNumber(o.opportunityCollaborationWeight),
        v2: formatNumber(o.opportunityEmailWeight),
        v3: formatNumber(o.opportunityDocumentWeight),
      }),
      formula: t('copilotAdoption.page.recommendedWhenUnlicensedcopilotactivedaysScore', { v0: formatNumber(o.opportunityProvenDemandMinActiveDays), v1: formatNumber(o.opportunityRecommendScore) }),
      source:
        t('copilotAdoption.page.disabledAccountsUsersNoRecordedActivityAllExcludedMicrosoft'),
    },
  });

  // Last: a model follows the measurements it is built on, never leads them.
  items.push(...buildTimeSavedKpis(summary, t, timeSaved, cohorts, onOpenTab, canSeePii));

  return items;
}
