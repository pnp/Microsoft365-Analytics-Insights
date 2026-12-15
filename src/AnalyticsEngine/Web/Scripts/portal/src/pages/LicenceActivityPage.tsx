import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  makeStyles,
  tokens,
  Badge,
  Title3,
  Body1,
  Text,
  Card,
  Select,
  Button,
  Tab,
  TabList,
  Tooltip,
  MessageBar,
  MessageBarBody,
  MessageBarTitle,
  type SelectTabEventHandler,
} from '@fluentui/react-components';
import { ArrowDownload16Regular } from '@fluentui/react-icons';
import { fetchAvailability, fetchLicenceView, fetchOverview, downloadExport, type ExportParams } from '../api/licenceActivityApi';
import { useI18n, useT } from '../i18n';
import type {
  DateRange,
  LicenceActivityAvailability,
  LicenceActivityOverview,
  LicenceActivityTab,
  LicenceActivityUsers,
  LicenceSortKey,
  LicenceViewParams,
  SortDirection,
} from '../types/licenceActivity';
import Spinner from '../components/Spinner';
import DateRangeControl from '../components/licenceActivity/DateRangeControl';
import DataSourceSummary from '../components/licenceActivity/DataSourceSummary';
import OverviewSummary from '../components/licenceActivity/OverviewSummary';
import LicenceComparisonTable from '../components/licenceActivity/LicenceComparisonTable';
import ServiceDetail from '../components/licenceActivity/ServiceDetail';
import LicenceScopePicker from '../components/licenceActivity/LicenceScopePicker';
import DemographicBreakdown from '../components/licenceActivity/DemographicBreakdown';
import { demographicName } from '../components/licenceActivity/DemographicBreakdown';
import UsersDrillDown from '../components/licenceActivity/UsersDrillDown';
import ApiErrorBar, { describeError } from '../components/licenceActivity/ApiErrorBar';
import { pageNotes, serverMessageText } from '../components/licenceActivity/serverNotes';
import { presetRange } from '../components/licenceActivity/dateRange';
import { formatCount } from '../components/licenceActivity/format';
import { ALL_LICENCES, scopeAssignedUsers, scopeLicence, type LicenceScope } from '../components/licenceActivity/scope';
import HidableNotes from '../components/shared/HidableNotes';
import {
  mergeDemographicOptions,
  EMPTY_CATALOGUE,
  DEMOGRAPHIC_OPTION_CAP,
  type DemographicCatalogue,
} from '../components/licenceActivity/demographicOptions';
import { usePortalAccess } from '../access';
import PiiHiddenNote from '../components/shared/PiiHiddenNote';
import GlobalFilterBar from '../components/globalFilter/GlobalFilterBar';
import { useReportSnapshot } from '../components/shared/useReportSnapshot';

const useStyles = makeStyles({
  header: {
    display: 'flex',
    alignItems: 'flex-start',
    justifyContent: 'space-between',
    gap: '12px',
    flexWrap: 'wrap',
  },
  titleRow: {
    display: 'flex',
    alignItems: 'center',
    gap: '8px',
  },
  intro: {
    marginTop: '8px',
    maxWidth: '820px',
  },
  previewNote: {
    marginTop: '6px',
    maxWidth: '820px',
    color: tokens.colorNeutralForeground3,
  },
  controlsCard: {
    display: 'flex',
    flexDirection: 'column',
    gap: '12px',
    marginTop: '16px',
    padding: '14px 16px',
  },
  controlRow: {
    display: 'flex',
    alignItems: 'flex-end',
    gap: '16px',
    flexWrap: 'wrap',
  },
  field: {
    display: 'flex',
    flexDirection: 'column',
    gap: '4px',
  },
  fieldLabel: {
    textTransform: 'uppercase',
    letterSpacing: '0.04em',
    color: tokens.colorNeutralForeground3,
  },
  exportWrap: {
    display: 'flex',
    flexDirection: 'column',
    alignItems: 'flex-end',
    gap: '4px',
  },
  stack: {
    display: 'flex',
    flexDirection: 'column',
    gap: '16px',
    marginTop: '16px',
  },
  // A tab panel's own vertical rhythm. The panel <div> itself carries no `display` override so the
  // `hidden` attribute can hide inactive panels (a `display: flex` on the panel would beat the UA
  // `[hidden] { display: none }` rule and leak every panel onto the page at once).
  panelInner: {
    display: 'flex',
    flexDirection: 'column',
    gap: '16px',
  },
  sectionHead: {
    display: 'flex',
    alignItems: 'baseline',
    gap: '10px',
    marginTop: '8px',
    paddingBottom: '6px',
    borderBottomWidth: '2px',
    borderBottomStyle: 'solid',
    borderBottomColor: tokens.colorBrandStroke1,
  },
  muted: {
    color: tokens.colorNeutralForeground3,
  },
  filterNote: {
    maxWidth: '360px',
    alignSelf: 'center',
  },
  scopeCard: {
    padding: '10px 14px',
  },
  center: {
    textAlign: 'center',
    padding: '32px',
  },
});

/**
 * Licence activity report (issues #436 / #437).
 *
 * Answers, for a business leader or M365 admin: which licences are assigned, how much are the people
 * who hold them actually using each Microsoft 365 service, and how does each licence compare with the
 * others and with everyone holding a licence? It is deliberately an ACTIVITY report - no "productivity"
 * figure, no "remove this licence" button. The adoption score ranks licences by how much their holders
 * use their services; it surfaces the evidence and leaves the decision with the reader.
 *
 * The per-person lists need the portal's See PII permission; everything else is for every reader.
 */
export default function LicenceActivityPage() {
  const styles = useStyles();
  const t = useT();
  const { language } = useI18n();
  const access = usePortalAccess();
  const canSeePii = access.seePii;

  const [availability, setAvailability] = useState<LicenceActivityAvailability | null>(null);
  const [availabilityError, setAvailabilityError] = useState<unknown>(null);
  const [availabilityLoading, setAvailabilityLoading] = useState(true);

  // The reporting window lives here, so it is preserved across demographic-filter and licence
  // changes - only the date control (or a preset click) ever changes it. Defaults to 28 days.
  const [range, setRange] = useState<DateRange>(() => presetRange(28));
  const [chosenDepartmentId, setDepartmentId] = useState<number | null>(null);
  const [chosenCountryId, setCountryId] = useState<number | null>(null);
  // Narrowing to a department or a country needs See PII - the server refuses it - because one department in one
  // country can be a single person. Without it the report always covers everyone.
  const departmentId = canSeePii ? chosenDepartmentId : null;
  const countryId = canSeePii ? chosenCountryId : null;

  const [overviewResult, setOverviewResult] = useState<{
    key: string;
    generation: number;
    data: LicenceActivityOverview | null;
    error: unknown;
  } | null>(null);
  const [overviewReloadKey, setOverviewReloadKey] = useState(0);

  // Filter options are kept across overview reloads AND merged (never replaced) so the drop-downs
  // don't collapse to just the selected group. The backend only returns demographic groups WITHIN the
  // current scope (selecting department X returns just X), so replacing would strand the user unable to
  // switch straight to Y. We keep a union of every id/name seen; the scope-specific COUNTS live in the
  // demographic breakdown, not here, so these options carry names only and never mislabel a count.
  const [departmentOptions, setDepartmentOptions] = useState<DemographicCatalogue>(EMPTY_CATALOGUE);
  const [countryOptions, setCountryOptions] = useState<DemographicCatalogue>(EMPTY_CATALOGUE);

  // Which population the licence detail and the People tab describe: everyone holding a licence by
  // default, or one licence chosen from the table (or either picker). One choice for the whole page, so
  // the licence chosen in the table is the one the People tab lists.
  const [scope, setScope] = useState<LicenceScope>(ALL_LICENCES);
  const [compareWith, setCompareWith] = useState<LicenceScope>(ALL_LICENCES);
  const [comparisonSearch, setComparisonSearch] = useState('');
  const [hideUnassigned, setHideUnassigned] = useState(true);
  const [licenceSort, setLicenceSort] = useState<{ key: LicenceSortKey; direction: SortDirection }>({ key: 'people', direction: 'desc' });
  const [usersSnapshot, setUsersSnapshot] = useState<LicenceActivityUsers | null>(null);
  // Bumped to force the drill-down to re-mint its users snapshot after an expiry, without changing the
  // params (which stay put so the admin's licence/workload/page/filters are preserved).
  const [usersRefreshToken, setUsersRefreshToken] = useState(0);

  const [exporting, setExporting] = useState(false);
  const [exportError, setExportError] = useState<unknown>(null);

  // Which top-level tab is showing. Kept out of the overview scope key so it survives a date/filter
  // change - an admin reading the People tab stays on it when they widen the window.
  const [tab, setTab] = useState<LicenceActivityTab>('licences');
  const onTabSelect: SelectTabEventHandler = (_e: unknown, data: { value: unknown }) => setTab(data.value as LicenceActivityTab);

  useEffect(() => {
    if (!canSeePii && tab === 'people') setTab('licences');
  }, [canSeePii, tab]);

  const overviewSeqRef = useRef(0);

  // --- Availability -------------------------------------------------------------------------------
  useEffect(() => {
    let cancelled = false;
    const controller = new AbortController();
    setAvailabilityLoading(true);
    setAvailabilityError(null);
    fetchAvailability(controller.signal)
      .then((a) => {
        if (!cancelled) setAvailability(a);
      })
      .catch((e) => {
        if (cancelled || controller.signal.aborted) return;
        setAvailabilityError(e);
      })
      .finally(() => {
        if (!cancelled) setAvailabilityLoading(false);
      });
    return () => {
      cancelled = true;
      controller.abort();
    };
  }, []);

  // The scope key identifying the overview request. When it changes (date / department / country) the
  // previous overview and its snapshot id must vanish on the SAME render, so nothing stale can be shown
  // or exported against a scope the user has already moved on from.
  const overviewKey = availability?.available
    ? JSON.stringify({ from: range.from, to: range.to, departmentId, countryId, canSeePii })
    : null;

  // --- Overview (cancellable, stale-safe, request-scope bound) ------------------------------------
  useEffect(() => {
    // Bump on every run so a late/aborted response from a prior scope is dropped.
    const mySeq = (overviewSeqRef.current += 1);
    if (overviewKey === null) return;

    const controller = new AbortController();
    fetchOverview({ from: range.from, to: range.to, departmentId, countryId }, controller.signal)
      .then((o) => {
        if (mySeq === overviewSeqRef.current)
          setOverviewResult({ key: overviewKey, generation: overviewReloadKey, data: o, error: null });
      })
      .catch((err) => {
        if (mySeq !== overviewSeqRef.current || controller.signal.aborted) return;
        if (err instanceof DOMException && err.name === 'AbortError') return;
        setOverviewResult({ key: overviewKey, generation: overviewReloadKey, data: null, error: err });
      });

    return () => controller.abort();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [overviewKey, overviewReloadKey]);

  // Only surface an overview that belongs to the CURRENT scope key. A filter change hides the previous
  // overview (and its export id) on this render, before the new request starts.
  const overviewBelongs = overviewResult !== null && overviewResult.key === overviewKey;
  const overviewCurrent = overviewBelongs && overviewResult.generation === overviewReloadKey;
  const overview = overviewBelongs ? overviewResult!.data : null;
  const overviewError = overviewCurrent ? overviewResult!.error : null;
  // Keep the same-scope drill-down mounted to preserve its page, but do not export a retiring generation.
  const overviewLoading = overviewKey !== null && !overviewCurrent;

  // Refresh persisted filter options and choose/validate the selected licence against a new overview.
  // `overview` is request-scope bound, so when it is present the page's departmentId/countryId are the
  // scope that produced it - which is exactly what tells each dimension whether this reply is its
  // authoritative unfiltered catalogue, and which id to pin so the user can switch away from it.
  useEffect(() => {
    if (!overview) return;
    // The combined row a reader without See PII gets is never a filter option.
    const options = (rows: LicenceActivityOverview['departments']) =>
      rows.filter((row) => !row.other).map((row) => ({ id: row.id, name: row.name ?? '' }));
    setDepartmentOptions((prev) =>
      mergeDemographicOptions(prev, options(overview.departments), {
        unfilteredForDimension: departmentId == null,
        selectedId: departmentId,
      }),
    );
    setCountryOptions((prev) =>
      mergeDemographicOptions(prev, options(overview.countries), {
        unfilteredForDimension: countryId == null,
        selectedId: countryId,
      }),
    );
    // A licence that is no longer in the figures (a new window or filter) falls back to everyone.
    setScope((prev) =>
      prev === ALL_LICENCES || overview.licences.some((s) => s.licenceTypeId === prev) ? prev : ALL_LICENCES,
    );
  }, [overview, departmentId, countryId]);

  // A new tab or overview has its own export state.
  useEffect(() => {
    setExportError(null);
  }, [overview?.snapshotId, tab]);

  const reloadOverview = useCallback(() => setOverviewReloadKey((k) => k + 1), []);

  // The correct response to figures the server no longer holds (an export 410, or a users 410): pull a
  // fresh set in place. We drop the stale users id and error, force the drill-down to re-fetch (its
  // params are unchanged, so the licence/workload/page/filters are preserved), and reload the
  // overview. The overview often comes back under the SAME cached id, which is exactly why clearing is
  // explicit here rather than relying on the id-changed effect. It deliberately does NOT re-export: an
  // export must be an explicit action, never a silent re-query of freshly loaded figures.
  const refreshSnapshots = useCallback(() => {
    setExportError(null);
    setUsersSnapshot(null);
    setUsersRefreshToken((t) => t + 1);
    setOverviewReloadKey((k) => k + 1);
  }, []);

  const selectedLicence = useMemo(() => (overview ? scopeLicence(overview, scope) : null), [overview, scope]);
  const selectedScope = selectedLicence?.licenceTypeId ?? ALL_LICENCES;
  const comparisonLicence = overview && selectedLicence && compareWith !== selectedScope ? scopeLicence(overview, compareWith) : null;
  const comparisonScope = comparisonLicence?.licenceTypeId ?? ALL_LICENCES;
  const selectScope = useCallback((next: LicenceScope) => {
    setScope(next);
    setCompareWith((previous) => previous === next ? ALL_LICENCES : previous);
  }, []);
  const showPeople = useCallback(() => setTab('people'), []);

  const viewParams: LicenceViewParams | null = overview && !overview.suppressed && !overviewLoading && tab === 'licences'
    ? {
        overviewId: overview.snapshotId,
        licenceTypeId: selectedLicence?.licenceTypeId ?? null,
        compareWithId: comparisonLicence?.licenceTypeId ?? null,
        search: comparisonSearch.trim(),
        hideUnassigned,
        sort: licenceSort.key,
        direction: licenceSort.direction,
        language,
      }
    : null;
  const view = useReportSnapshot(viewParams, fetchLicenceView, overviewReloadKey, viewParams?.search ? 150 : 0);
  const visibleLicences = useMemo(() => {
    if (!overview || !view.data) return null;
    const licences = new Map(overview.licences.map((licence) => [licence.licenceTypeId, licence]));
    return view.data.visibleLicenceIds.map((id) => licences.get(id)).filter((licence) => licence != null);
  }, [overview, view.data]);

  let exportParams: ExportParams | null = null;
  if (overview && !overviewLoading) {
    const base = { overviewId: overview.snapshotId, language };
    if (overview.suppressed) exportParams = { ...base, tab: 'licences' };
    else if (tab === 'byDemographic') exportParams = { ...base, tab };
    else if (tab === 'licences' && view.data?.overviewId === overview.snapshotId && !view.loading && !view.error) {
      exportParams = { ...base, tab, viewId: view.data.snapshotId };
    } else if (tab === 'people' && canSeePii && usersSnapshot?.overviewId === overview.snapshotId
      && (usersSnapshot.query.licenceTypeId ?? null) === (selectedLicence?.licenceTypeId ?? null)) {
      exportParams = { ...base, tab, usersId: usersSnapshot.snapshotId };
    }
  }

  const onExport = async (): Promise<void> => {
    if (!exportParams || exporting) return;
    setExporting(true);
    setExportError(null);
    try {
      await downloadExport(exportParams);
    } catch (err) {
      setExportError(err);
    } finally {
      setExporting(false);
    }
  };

  const exportExpired = describeError(exportError, '').kind === 'expired';
  const exportTooltip = exportParams?.tab === 'people'
    ? t('licenceActivity.page.exportPeopleTooltip')
    : exportParams ? t('licenceActivity.page.exportCurrentTabTooltip') : t('licenceActivity.page.exportUnavailableTooltip');

  return (
    <div>
      <div className={styles.header}>
        <div>
          <div className={styles.titleRow}>
            <Title3>{t('licenceActivity.page.title')}</Title3>
            <Badge appearance="tint" color="brand" size="medium">
              {t('licenceActivity.page.preview')}
            </Badge>
          </div>
          <Body1 block className={styles.intro}>{t('licenceActivity.page.intro')}</Body1>
          <Text role="note" block size={200} className={styles.previewNote}>{t('licenceActivity.page.previewNote')}</Text>
        </div>
      </div>

      <GlobalFilterBar />

      {availabilityLoading && (
        <div className={styles.center}>
          <Spinner size={80} label={t('licenceActivity.page.checkingAvailability')} />
        </div>
      )}

      {availabilityError != null && (
        <ApiErrorBar
          error={availabilityError}
          fallback={t('licenceActivity.page.availabilityFailed')}
          onRetry={() => window.location.reload()}
          retryLabel={t('licenceActivity.page.reload')}
        />
      )}

      {availability && !availability.available && (
        <MessageBar intent="info" style={{ marginTop: '16px' }}>
          <MessageBarBody>
            {t('licenceActivity.page.notAvailable')}
            {availability.messages.length > 0 && (
              <ul style={{ margin: '6px 0 0 0', paddingInlineStart: '20px' }}>
                {availability.messages.map((m) => (
                  <li key={m}>{serverMessageText(t, m)}</li>
                ))}
              </ul>
            )}
          </MessageBarBody>
        </MessageBar>
      )}

      {availability?.available && (
        <>
          <Card className={styles.controlsCard}>
            <div className={styles.controlRow}>
              <div className={styles.field}>
                <Text size={200} className={styles.fieldLabel}>
                  {t('licenceActivity.page.reportingWindow')}
                </Text>
                <DateRangeControl
                  value={range}
                  onChange={setRange}
                  minDays={availability.minimumDays}
                  maxDays={availability.maximumDays}
                />
              </div>

              {canSeePii ? (
                <>
                  <div className={styles.field}>
                    <Text size={200} className={styles.fieldLabel}>
                      {t('licenceActivity.common.department')}
                    </Text>
                    <Select
                      value={departmentId == null ? '' : String(departmentId)}
                      aria-label={t('licenceActivity.page.filterByDepartment')}
                      disabled={departmentOptions.options.length === 0}
                      onChange={(_e: unknown, d: { value: string }) => setDepartmentId(d.value === '' ? null : Number(d.value))}
                    >
                      <option value="">{t('licenceActivity.page.allDepartments')}</option>
                      {departmentOptions.options.map((dept) => (
                        <option key={dept.id} value={dept.id}>
                          {demographicName(t, dept)}
                        </option>
                      ))}
                    </Select>
                    {departmentOptions.truncated && (
                      <Text size={100} className={styles.muted}>
                        {t('licenceActivity.page.recentOptionsHidden', { count: formatCount(DEMOGRAPHIC_OPTION_CAP) })}
                      </Text>
                    )}
                  </div>

                  <div className={styles.field}>
                    <Text size={200} className={styles.fieldLabel}>
                      {t('licenceActivity.common.country')}
                    </Text>
                    <Select
                      value={countryId == null ? '' : String(countryId)}
                      aria-label={t('licenceActivity.page.filterByCountry')}
                      disabled={countryOptions.options.length === 0}
                      onChange={(_e: unknown, d: { value: string }) => setCountryId(d.value === '' ? null : Number(d.value))}
                    >
                      <option value="">{t('licenceActivity.page.allCountries')}</option>
                      {countryOptions.options.map((country) => (
                        <option key={country.id} value={country.id}>
                          {demographicName(t, country)}
                        </option>
                      ))}
                    </Select>
                    {countryOptions.truncated && (
                      <Text size={100} className={styles.muted}>
                        {t('licenceActivity.page.recentOptionsHidden', { count: formatCount(DEMOGRAPHIC_OPTION_CAP) })}
                      </Text>
                    )}
                  </div>
                </>
              ) : (
                <Text role="note" size={200} className={`${styles.muted} ${styles.filterNote}`}>
                  {t('licenceActivity.page.demographicFilterNeedsSeePii', { role: access.roles.seePii })}
                </Text>
              )}

              <div style={{ flexGrow: 1 }} />

              <div className={styles.exportWrap}>
                <Tooltip relationship="description" content={exportTooltip}>
                  <Button
                    appearance="primary"
                    icon={<ArrowDownload16Regular />}
                    disabled={!exportParams || exporting}
                    onClick={onExport}
                  >
                    {exporting ? t('licenceActivity.page.exporting') : t('licenceActivity.page.exportToExcel')}
                  </Button>
                </Tooltip>
              </div>
            </div>

            {exportError != null && (
              <ApiErrorBar
                error={exportError}
                fallback={t('licenceActivity.page.exportFailed')}
                onRetry={exportExpired ? refreshSnapshots : onExport}
                retryLabel={exportExpired ? t('licenceActivity.common.refresh') : t('licenceActivity.page.tryAgain')}
              />
            )}
          </Card>

          <HidableNotes
            storageKey="licenceActivity"
            style={{ marginTop: '16px' }}
            notes={pageNotes(t, availability.messages, overview?.messages, overview?.coverage)}
          />

          {overviewLoading && (
            <div className={styles.center}>
              <Spinner size={80} label={t('licenceActivity.page.loading')} />
            </div>
          )}

          {overviewError != null && (
            <div style={{ marginTop: '16px' }}>
              <ApiErrorBar
                error={overviewError}
                fallback={t('licenceActivity.page.overviewFailed')}
                onRetry={reloadOverview}
              />
            </div>
          )}

          {overview?.suppressed && (
            // A reader without See PII, and so few people holding a licence that every figure would be theirs.
            <div className={styles.stack}>
              <DataSourceSummary
                coverage={overview.coverage}
                generatedUtc={overview.generatedUtc}
                expiresUtc={overview.expiresUtc}
              />
              <MessageBar intent="warning" layout="multiline">
                <MessageBarBody>
                  <MessageBarTitle>{t('licenceActivity.suppressed.title')}</MessageBarTitle>
                  {t('licenceActivity.suppressed.body')}
                </MessageBarBody>
              </MessageBar>
            </div>
          )}

          {overview && !overview.suppressed && (
            <div className={styles.stack}>
              <DataSourceSummary
                coverage={overview.coverage}
                generatedUtc={overview.generatedUtc}
                expiresUtc={overview.expiresUtc}
              />

              <TabList selectedValue={tab} onTabSelect={onTabSelect}>
                <Tab id="la-tab-licences" value="licences" aria-controls="la-panel-licences">
                  {t('licenceActivity.page.tabLicences')}
                </Tab>
                {canSeePii && (
                  <Tab id="la-tab-people" value="people" aria-controls="la-panel-people">
                    {t('licenceActivity.page.tabPeople')}
                  </Tab>
                )}
                <Tab id="la-tab-byDemographic" value="byDemographic" aria-controls="la-panel-byDemographic">
                  {t('licenceActivity.page.tabByDemographic')}
                </Tab>
              </TabList>

              {/* Licences: the headline figures, every licence side by side, and the chosen licence's
                  services directly beneath - so choosing a licence shows its detail in place. Panels
                  stay mounted (toggled with `hidden`) so the drill-down keeps its page, workload and
                  search when tabs change. */}
              <div
                role="tabpanel"
                id="la-panel-licences"
                aria-labelledby="la-tab-licences"
                hidden={tab !== 'licences'}
              >
                <div className={styles.panelInner}>
                  <OverviewSummary
                    distinctAssignedUsers={overview.distinctAssignedUsers}
                    licences={overview.licences}
                    allLicences={overview.allLicences ?? null}
                  />
                  <LicenceComparisonTable
                    licences={overview.licences}
                    allLicences={overview.allLicences ?? null}
                    selected={selectedScope}
                    onSelect={selectScope}
                    minimumGroupSize={overview.query.minimumGroupSize ?? null}
                    visible={visibleLicences}
                    truncated={view.data?.truncated}
                    loading={view.loading}
                    filter={comparisonSearch}
                    onFilter={setComparisonSearch}
                    hideEmpty={hideUnassigned}
                    onHideEmpty={setHideUnassigned}
                    sort={licenceSort}
                    onSort={setLicenceSort}
                  />
                  {view.error != null && (
                    <ApiErrorBar
                      error={view.error}
                      fallback={t('licenceActivity.compare.failed')}
                      onRetry={describeError(view.error, '').kind === 'expired' ? refreshSnapshots : view.reload}
                    />
                  )}
                  <div className={styles.sectionHead}>
                    <Text weight="semibold" size={500}>
                      {t('licenceActivity.page.activityByService')}
                    </Text>
                    <Text size={200} className={styles.muted}>
                      {t('licenceActivity.page.activityByServiceSubtitle')}
                    </Text>
                  </div>
                  <ServiceDetail
                    overview={overview}
                    scope={selectedScope}
                    onScopeChange={selectScope}
                    compareWith={comparisonScope}
                    onCompareWithChange={setCompareWith}
                    workloadRanks={view.data?.workloadRanks}
                    scoreRank={view.data?.scoreRank != null && view.data.scoreRankOf != null
                      ? { rank: view.data.scoreRank, of: view.data.scoreRankOf } : null}
                    onShowPeople={canSeePii ? showPeople : undefined}
                  />
                </div>
              </div>

              {/* People: the most and least active, for everyone holding a licence or for one licence. */}
              <div
                role="tabpanel"
                id="la-panel-people"
                aria-labelledby="la-tab-people"
                hidden={tab !== 'people'}
              >
                <div className={styles.panelInner}>
                  <div className={styles.sectionHead}>
                    <Text weight="semibold" size={500}>
                      {t('licenceActivity.page.peopleTitle')}
                    </Text>
                    <Text size={200} className={styles.muted}>
                      {t('licenceActivity.page.peopleSubtitle')}
                    </Text>
                  </div>
                  {/* The panel stays mounted while hidden, so without the See PII permission the
                      drill-down must not be rendered at all - it would request the people straight
                      away, and the server refuses them. */}
                  {!canSeePii ? (
                    <PiiHiddenNote />
                  ) : (
                    <>
                      <Card className={styles.scopeCard}>
                        <LicenceScopePicker
                          licences={overview.licences}
                          allAssignedUsers={scopeAssignedUsers(overview, ALL_LICENCES)}
                          value={selectedScope}
                          onChange={selectScope}
                          label={t('licenceActivity.common.licence')}
                        />
                      </Card>
                      <UsersDrillDown
                        key={selectedLicence?.licenceTypeId ?? ALL_LICENCES}
                        active={tab === 'people' && !overviewLoading}
                        overviewId={overview.snapshotId}
                        overviewScope={overviewKey ?? ''}
                        licence={selectedLicence}
                        allAssignedUsers={scopeAssignedUsers(overview, ALL_LICENCES)}
                        coverage={overview.coverage}
                        onUsersSnapshot={setUsersSnapshot}
                        onRefreshOverview={refreshSnapshots}
                        refreshToken={usersRefreshToken}
                      />
                    </>
                  )}
                </div>
              </div>

              {/* By department & country: the two aggregate demographic breakdowns. */}
              <div
                role="tabpanel"
                id="la-panel-byDemographic"
                aria-labelledby="la-tab-byDemographic"
                hidden={tab !== 'byDemographic'}
              >
                <div className={styles.panelInner}>
                  <div className={styles.sectionHead}>
                    <Text weight="semibold" size={500}>
                      {t('licenceActivity.page.activityByDemographic')}
                    </Text>
                    <Text size={200} className={styles.muted}>
                      {t('licenceActivity.page.activityByDemographicSubtitle')}
                    </Text>
                  </div>
                  {overview.demographicsTruncated && (
                    <Text size={200} className={styles.muted}>
                      {t('licenceActivity.page.demographicCapped')}
                    </Text>
                  )}
                  {overview.departments.length > 0 || overview.countries.length > 0 ? (
                    <div style={{ display: 'flex', flexDirection: 'column', gap: '16px' }}>
                      <DemographicBreakdown
                        title={t('licenceActivity.page.byDepartment')}
                        segmentLabel={t('licenceActivity.common.department')}
                        rows={overview.departments}
                        truncated={overview.demographicsTruncated}
                        otherGroups={overview.otherDepartments ?? 0}
                        minimumGroupSize={overview.query.minimumGroupSize ?? null}
                      />
                      <DemographicBreakdown
                        title={t('licenceActivity.page.byCountry')}
                        segmentLabel={t('licenceActivity.common.country')}
                        rows={overview.countries}
                        truncated={overview.demographicsTruncated}
                        otherGroups={overview.otherCountries ?? 0}
                        minimumGroupSize={overview.query.minimumGroupSize ?? null}
                      />
                    </div>
                  ) : (
                    <Card>
                      <Text className={styles.muted}>
                        {t('licenceActivity.page.noDemographicBreakdown')}
                      </Text>
                    </Card>
                  )}
                </div>
              </div>
            </div>
          )}
        </>
      )}
    </div>
  );
}
