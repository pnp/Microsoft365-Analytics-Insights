import type { LicenceActivityDistribution } from '../../types/licenceActivity';
import type { TFunction, TranslationKey } from '../../i18n';

/** The engagement bands, worst-to-best after the two "active" tiers, with the two non-active tiers
 * kept visually distinct: `zero` (measured, no activity) is red; `unknown` (not measured) is grey. */
export type BandKey = 'high' | 'moderate' | 'low' | 'zero' | 'unknown';

export interface BandDef {
  key: BandKey;
  labelKey: TranslationKey;
  descriptionKey: TranslationKey;
  colour: string;
  /** The badge text colour to use ON `colour`, chosen so the pair clears WCAG AA (>= 4.5:1). The two
   *  light fills (low gold, unknown grey) need dark text; the darker fills read fine against white. */
  foreground: string;
}

// Foregrounds are deliberately per-band rather than a single "on brand" white: white on the low
// (#c19c00, ratio 2.62) and unknown (#8a8886, ratio 3.53) fills fails AA, so those two use near-black
// (ratios ~8.0 and ~5.9). High/Moderate/Zero keep white (ratios ~6.8 / 4.69 / 4.93). See bands.test.ts.
const DARK_FG = '#000000';
const LIGHT_FG = '#ffffff';

export const ACTIVITY_BANDS: BandDef[] = [
  {
    key: 'high',
    labelKey: 'licenceActivity.band.high',
    descriptionKey: 'licenceActivity.band.description.high',
    colour: '#0b6a0b',
    foreground: LIGHT_FG,
  },
  {
    key: 'moderate',
    labelKey: 'licenceActivity.band.moderate',
    descriptionKey: 'licenceActivity.band.description.moderate',
    colour: '#498205',
    foreground: LIGHT_FG,
  },
  {
    key: 'low',
    labelKey: 'licenceActivity.band.low',
    descriptionKey: 'licenceActivity.band.description.low',
    colour: '#c19c00',
    foreground: DARK_FG,
  },
  {
    key: 'zero',
    labelKey: 'licenceActivity.band.zero',
    descriptionKey: 'licenceActivity.band.description.zero',
    colour: '#d13438',
    foreground: LIGHT_FG,
  },
  {
    key: 'unknown',
    labelKey: 'licenceActivity.band.unknown',
    descriptionKey: 'licenceActivity.band.description.unknown',
    colour: '#8a8886',
    foreground: DARK_FG,
  },
];

const BY_KEY: Record<string, BandDef> = Object.fromEntries(ACTIVITY_BANDS.map((b) => [b.key, b]));

/**
 * The official activity-level definitions, mirroring LicenceActivityRules.Method on the backend. They
 * describe how often someone was active across the READINGS taken in the period - deliberately not
 * "active days", which the figures only become if a service's source says so.
 */
export const BAND_DESCRIPTION_KEYS: Record<BandKey, TranslationKey> = {
  high: 'licenceActivity.band.description.high',
  moderate: 'licenceActivity.band.description.moderate',
  low: 'licenceActivity.band.description.low',
  zero: 'licenceActivity.band.description.zero',
  unknown: 'licenceActivity.band.description.unknown',
};

export const COPILOT_COVERAGE_NOTE_KEY: TranslationKey = 'licenceActivity.band.copilotCoverageNote';

/** A one-line summary of how the levels are worked out, for a column tooltip. */
export const BAND_METHOD_KEY: TranslationKey = 'licenceActivity.band.method';

export function bandLabel(t: TFunction, band: string): string {
  return BY_KEY[band] ? t(BY_KEY[band].labelKey) : band;
}

export function bandDescription(t: TFunction, band: string): string | null {
  return (BY_KEY[band] ? t(BY_KEY[band].descriptionKey) : null) ?? null;
}

export function bandColour(band: string): string {
  return BY_KEY[band]?.colour ?? '#8a8886';
}

/** The accessible badge text colour for a band's fill (see BandDef.foreground). Defaults to the
 *  unknown band's dark foreground for any unrecognised band, matching bandColour's grey fallback. */
export function bandForeground(band: string): string {
  return BY_KEY[band]?.foreground ?? BY_KEY.unknown.foreground;
}

/** The active-sample frequency as a percentage, or null when nothing was observed. */
export function frequencyPct(activeSamples: number, observedSamples: number): number | null {
  return observedSamples > 0 ? (activeSamples / observedSamples) * 100 : null;
}

export function bandCount(distribution: LicenceActivityDistribution, key: BandKey): number | null {
  return distribution[key];
}

/** Everyone the distribution accounts for, measured or not. */
export function distributionTotal(distribution: LicenceActivityDistribution): number {
  return measuredCount(distribution) + (distribution.unknown ?? 0);
}

/** Users with any measured activity (high + moderate + low). */
export function activeCount(distribution: LicenceActivityDistribution): number {
  return (distribution.high ?? 0) + (distribution.moderate ?? 0) + (distribution.low ?? 0);
}

/** Users measured at all (everyone except the unknown tier). */
export function measuredCount(distribution: LicenceActivityDistribution): number {
  return activeCount(distribution) + (distribution.zero ?? 0);
}

/**
 * Active users as a percentage of those actually MEASURED, or null when nobody was measured.
 *
 * Deliberately divides by the measured population, not the assigned population: including the
 * unknown tier in the denominator would understate the rate and, worse, let "we didn't measure it"
 * masquerade as "they weren't active".
 */
export function activeRatePct(distribution: LicenceActivityDistribution): number | null {
  const measured = measuredCount(distribution);
  return distribution.withheld || measured <= 0 ? null : (activeCount(distribution) / measured) * 100;
}
