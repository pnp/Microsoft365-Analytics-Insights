import { Button, Card, makeStyles, Text, tokens } from '@fluentui/react-components';
import { formatDateParts, formatNumber, parseApiDate, useT, type TranslationKey } from '../../i18n';
import type { MeetingProfileMetric, MeetingWorkloadEvidence } from '../../types/copilotAdoption';

const useStyles = makeStyles({
  group: { display: 'flex', flexWrap: 'wrap', gap: tokens.spacingHorizontalL },
  cohort: { flex: '1 1 16rem', minWidth: 0 },
  detail: { marginTop: tokens.spacingVerticalS },
  toggle: { cursor: 'pointer', minHeight: '44px', alignContent: 'center' },
  profile: { display: 'grid', gridTemplateColumns: 'minmax(0, 1fr) auto', gap: tokens.spacingVerticalXS },
  number: { margin: 0, textAlign: 'end', fontVariantNumeric: 'tabular-nums' },
  muted: { color: tokens.colorNeutralForeground2 },
  action: { alignSelf: 'flex-start', minHeight: '44px', maxWidth: '100%', textAlign: 'start', whiteSpace: 'normal' },
});

const statusKeys: Record<Exclude<MeetingWorkloadEvidence['status'], 'available'>, TranslationKey> = {
  noSettledDays: 'copilotAdoption.meetings.noSettledDays',
  teamsUnverified: 'copilotAdoption.meetings.teamsUnverified',
  populationCapped: 'copilotAdoption.meetings.populationCapped',
  populationUnknown: 'copilotAdoption.meetings.populationUnknown',
  queryFailed: 'copilotAdoption.meetings.queryFailed',
  withheld: 'copilotAdoption.meetings.withheld',
  noQualifiers: 'copilotAdoption.meetings.noQualifiers',
};

const metricKeys = {
  adHocAttended: 'copilotAdoption.meetings.adHocAttended',
  adHocOrganised: 'copilotAdoption.meetings.adHocOrganised',
  oneTimeAttended: 'copilotAdoption.meetings.oneTimeAttended',
  oneTimeOrganised: 'copilotAdoption.meetings.oneTimeOrganised',
  recurringAttended: 'copilotAdoption.meetings.recurringAttended',
  recurringOrganised: 'copilotAdoption.meetings.recurringOrganised',
  audioSeconds: 'copilotAdoption.meetings.audioSeconds',
  videoSeconds: 'copilotAdoption.meetings.videoSeconds',
  screenShareSeconds: 'copilotAdoption.meetings.screenShareSeconds',
} satisfies Record<MeetingProfileMetric, TranslationKey>;

const profileMetrics = Object.keys(metricKeys) as MeetingProfileMetric[];
const utcDate: Intl.DateTimeFormatOptions = { dateStyle: 'medium', timeZone: 'UTC' };

export default function MeetingWorkload({ evidence, showProfile = false, onCoach }: {
  evidence?: MeetingWorkloadEvidence | null;
  showProfile?: boolean;
  onCoach?: () => void;
}) {
  const styles = useStyles();
  const t = useT();
  if (!evidence) return null;
  return (
    <Card>
      <Text as="h3" weight="semibold" size={400}>{t('copilotAdoption.meetings.title')}</Text>
      {evidence.status !== 'noSettledDays' && <Text block className={styles.muted}>
        {t('copilotAdoption.meetings.window', {
          from: formatDateParts(parseApiDate(evidence.fromUtc), utcDate),
          through: formatDateParts(parseApiDate(evidence.throughUtc), utcDate),
        })}
      </Text>}
      {evidence.status === 'available' || evidence.status === 'noQualifiers' ? <Text block>
        {t('copilotAdoption.meetings.thresholds', {
          organised: formatNumber(evidence.organisedMinimum),
          attended: formatNumber(evidence.attendedMinimum),
        })}
      </Text> : null}
      {evidence.status !== 'available' ? <Text block>{t(statusKeys[evidence.status])}</Text> : <>
        <div className={styles.group}>
          {evidence.cohorts?.map(cohort => (
            <section key={cohort.kind} className={styles.cohort}>
              <Text as="h4" block weight="semibold">{cohort.kind === 'organisers'
                ? t('copilotAdoption.meetings.organisers')
                : t('copilotAdoption.meetings.attendees')}</Text>
              <Text block>{t('copilotAdoption.meetings.assessed', { people: formatNumber(cohort.people) })}</Text>
              {cohort.people > 0 && <Text block>{cohort.observationWithheld
                ? t('copilotAdoption.meetings.withheld')
                : cohort.observedPeople == null
                  ? t('copilotAdoption.meetings.noEvidence')
                  : t('copilotAdoption.meetings.observed', {
                    people: formatNumber(cohort.observedPeople),
                    share: formatNumber(cohort.observedPeople / cohort.people, { style: 'percent', maximumFractionDigits: 1 }),
                  })}</Text>}
              {showProfile && cohort.people > 0 && <details className={styles.detail}>
                <summary className={styles.toggle}>{t('copilotAdoption.meetings.profile')}</summary>
                <dl className={styles.profile}>
                  {profileMetrics.map(metric => {
                    const value = cohort.profile[metric];
                    return <ProfileItem key={metric} label={t(metricKeys[metric])}
                      value={value == null ? t('copilotAdoption.meetings.unreported') : formatNumber(value)} />;
                  })}
                </dl>
                <Text size={200} className={styles.muted}>{t('copilotAdoption.meetings.modalities')}</Text>
              </details>}
            </section>
          ))}
        </div>
        <Text block size={200} className={styles.muted}>{t('copilotAdoption.meetings.contextLimit')}</Text>
        {showProfile && <Text block size={200} className={styles.muted}>{t('copilotAdoption.meetings.seatScope')}</Text>}
        {onCoach && <Button appearance="subtle" className={styles.action} onClick={onCoach}>{t('copilotAdoption.meetings.coach')}</Button>}
      </>}
    </Card>
  );
}

function ProfileItem({ label, value }: { label: string; value: string }) {
  const styles = useStyles();
  return <><dt>{label}</dt><dd className={styles.number}>{value}</dd></>;
}
