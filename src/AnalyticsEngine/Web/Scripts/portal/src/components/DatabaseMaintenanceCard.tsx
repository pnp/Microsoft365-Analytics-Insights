import { useEffect, useState } from 'react';
import {
  Body1, Button, Card, CardHeader, Checkbox, Field, Input, MessageBar, MessageBarBody,
  Subtitle2, Switch, makeStyles, tokens,
} from '@fluentui/react-components';
import { fetchMaintenance, saveMaintenance, type MaintenanceStatus } from '../api/databaseMaintenanceApi';
import { formatNumber, useT, type TranslationKey } from '../i18n';
import { formatUtc } from './health/healthShared';

const useStyles = makeStyles({
  actions: { display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: tokens.spacingHorizontalM },
  days: { maxWidth: '24rem' },
});

const results: Record<string, TranslationKey> = {
  completed: 'admin.maintenance.completed',
  disabled: 'admin.maintenance.disabled',
  partial: 'admin.maintenance.partial',
  failed: 'admin.maintenance.failed',
  running: 'admin.maintenance.running',
};

export default function DatabaseMaintenanceCard() {
  const t = useT();
  const styles = useStyles();
  const [status, setStatus] = useState<MaintenanceStatus | null>(null);
  const [enabled, setEnabled] = useState(false);
  const [days, setDays] = useState('');
  const [confirmed, setConfirmed] = useState(false);
  const [saving, setSaving] = useState(false);
  const [message, setMessage] = useState<TranslationKey | null>(null);
  const [reload, setReload] = useState(0);

  function reset(value: MaintenanceStatus) {
    setStatus(value);
    setEnabled(value.cleanupEnabled);
    setDays(String(value.retentionDays));
    setConfirmed(false);
  }

  useEffect(() => {
    let cancelled = false;
    setStatus(null);
    setMessage(null);
    fetchMaintenance().then(
      value => { if (!cancelled) reset(value); },
      () => { if (!cancelled) setMessage('admin.maintenance.loadError'); },
    );
    return () => { cancelled = true; };
  }, [reload]);

  const retentionDays = Number(days);
  const invalid = !/^\d+$/.test(days) || retentionDays < 30 || retentionDays > 3650;
  const changed = enabled !== status?.cleanupEnabled || retentionDays !== status?.retentionDays;
  const destructive = enabled && (!status?.cleanupEnabled || retentionDays < status.retentionDays);
  const conflict = message === 'admin.maintenance.conflict';
  const saved = message === 'admin.maintenance.saved';

  async function save() {
    if (!status || saving || invalid || conflict || (destructive && !confirmed)) return;
    setSaving(true);
    setMessage(null);
    try {
      const updated = await saveMaintenance({ cleanupEnabled: enabled, retentionDays, revision: status.revision });
      if (updated) reset(updated);
      setMessage(updated ? 'admin.maintenance.saved' : 'admin.maintenance.conflict');
    } catch {
      setMessage('admin.maintenance.saveError');
    } finally {
      setSaving(false);
    }
  }

  return (
    <Card>
      <CardHeader header={<Subtitle2>{t('admin.maintenance.title')}</Subtitle2>} />
      <Body1>{t('admin.maintenance.schedule')}</Body1>
      {!status && !message && <Body1 role="status">{t('common.state.loading')}</Body1>}
      {status && (
        <>
          <Body1>
            {status.lastStartedUtc
              ? t('admin.maintenance.lastRun', {
                  when: formatUtc(status.lastStartedUtc),
                  result: t(results[status.lastResult ?? ''] ?? 'admin.maintenance.unknown'),
                })
              : t('admin.maintenance.never')}
          </Body1>
          {status.lastCompletedUtc && <Body1>{t('admin.maintenance.lastSuccess', { when: formatUtc(status.lastCompletedUtc) })}</Body1>}
          {status.prunedBefore && <Body1>{t('admin.maintenance.cutoff', { when: formatUtc(status.prunedBefore) })}</Body1>}
          <Switch
            label={t('admin.maintenance.enable')}
            checked={enabled}
            disabled={saving || conflict}
            onChange={(_, data) => { setEnabled(data.checked); setConfirmed(false); setMessage(null); }}
          />
          <Field
            className={styles.days}
            label={t('admin.maintenance.days')}
            validationMessage={invalid ? t('admin.maintenance.range', { min: formatNumber(30), max: formatNumber(3650) }) : undefined}
            validationState={invalid ? 'error' : 'none'}
          >
            <Input
              type="number" min={30} max={3650} step={1} value={days} disabled={saving || conflict}
              onChange={(_, data) => { setDays(data.value); setConfirmed(false); setMessage(null); }}
            />
          </Field>
          <Body1>{t('admin.maintenance.scope')}</Body1>
          {destructive && !invalid && (
            <Checkbox
              label={t('admin.maintenance.confirm', { days: formatNumber(retentionDays) })}
              checked={confirmed} disabled={saving || conflict}
              onChange={(_, data) => setConfirmed(data.checked === true)}
            />
          )}
        </>
      )}
      {message && (
        <MessageBar intent={saved ? 'success' : 'error'} role={saved ? 'status' : 'alert'}>
          <MessageBarBody>{t(message)}</MessageBarBody>
        </MessageBar>
      )}
      <div className={styles.actions}>
        {status && !conflict && (
          <Button appearance="primary" onClick={save} disabled={!changed || invalid || saving || (destructive && !confirmed)}>
            {saving ? t('admin.maintenance.saving') : t('admin.maintenance.save')}
          </Button>
        )}
        {(status || message) && (
          <Button disabled={saving} onClick={() => setReload(n => n + 1)}>
            {status ? t('admin.maintenance.reload') : t('common.action.retry')}
          </Button>
        )}
      </div>
    </Card>
  );
}
