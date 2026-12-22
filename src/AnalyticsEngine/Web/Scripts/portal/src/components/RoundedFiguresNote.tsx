import { MessageBar, MessageBarBody } from '@fluentui/react-components';
import { useT } from '../i18n';

/**
 * Says that the server rounded a report's figures. A reader without See PII gets exact figures for one period only:
 * every period ends today, so one taken from another would give the figures of a group too small to show (#844).
 */
export function RoundedFiguresNote({ rounded, exactPeriod }: {
  rounded?: boolean;
  /** The period that is exact for this reader, worded as the page's own period list words it. */
  exactPeriod: string;
}) {
  const t = useT();
  if (!rounded) return null;
  return (
    <MessageBar intent="info" layout="multiline" style={{ marginTop: '12px' }}>
      <MessageBarBody>{t('common.rounded.note', { period: exactPeriod })}</MessageBarBody>
    </MessageBar>
  );
}
