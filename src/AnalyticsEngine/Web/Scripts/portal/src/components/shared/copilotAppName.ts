import type { TFunction } from '../../i18n';

/** Graph's interaction `appClass` names the app after this prefix, for example `IPM.SkypeTeams.Message.Copilot.Word`. */
const APP_CLASS_PREFIX = 'IPM.SkypeTeams.Message.Copilot.';

/**
 * A Copilot app as the source names it: Graph's interaction app class is shortened to the app's own name ("Word").
 * The name is Graph data, so it is never translated; only the wording for an app that was not recorded is.
 */
export function copilotAppName(t: TFunction, app: string | null | undefined): string {
  const trimmed = app?.trim();
  if (!trimmed) return t('copilotSpend.person.usage.unknownApp');
  return trimmed.startsWith(APP_CLASS_PREFIX) && trimmed.length > APP_CLASS_PREFIX.length ? trimmed.slice(APP_CLASS_PREFIX.length) : trimmed;
}
