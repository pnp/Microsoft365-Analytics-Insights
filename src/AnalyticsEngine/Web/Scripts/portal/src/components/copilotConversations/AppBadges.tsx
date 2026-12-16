import { Badge, makeStyles } from '@fluentui/react-components';
import type { ConversationThread } from '../../api/conversationContentApi';
import { useT } from '../../i18n';
import { copilotAppName } from '../shared/copilotAppName';

const useStyles = makeStyles({
  badges: { display: 'flex', flexWrap: 'wrap', gap: '6px', minWidth: 0 },
  badge: { height: 'auto', minHeight: '24px', maxWidth: '100%', whiteSpace: 'normal', overflowWrap: 'anywhere' },
});

export default function AppBadges({ thread }: { thread: ConversationThread }) {
  const t = useT();
  const styles = useStyles();
  const apps = thread.apps?.length ? thread.apps : [thread.app];
  const matched = thread.matchedApp;
  const others = [...new Set(apps.map((app) => copilotAppName(t, app)))].filter(
    (app) => !matched || app !== copilotAppName(t, matched),
  );
  return (
    <div className={styles.badges}>
      {matched && (
        <Badge className={styles.badge} appearance="filled" color="brand" shape="rounded">
          {t('conversationContent.app.matched', { app: copilotAppName(t, matched) })}
        </Badge>
      )}
      {others.map((app) => (
        <Badge key={app} className={styles.badge} appearance="tint" color="informative" shape="rounded">
          {matched ? t('conversationContent.app.alsoContains', { app }) : app}
        </Badge>
      ))}
    </div>
  );
}
