import { apiFetch } from './http';
import { translateActive } from '../i18n/runtime';

export interface MaintenancePolicy {
  cleanupEnabled: boolean;
  retentionDays: number;
  revision: number;
}

export interface MaintenanceStatus extends MaintenancePolicy {
  lastStartedUtc: string | null;
  lastCompletedUtc: string | null;
  lastResult: string | null;
  prunedBefore: string | null;
}

const url = '/api/DatabaseMaintenance';

export async function fetchMaintenance(): Promise<MaintenanceStatus> {
  const response = await apiFetch(url, { headers: { Accept: 'application/json' } });
  if (!response.ok) throw new Error(translateActive('admin.maintenance.loadError'));
  return response.json();
}

export async function saveMaintenance(policy: MaintenancePolicy): Promise<MaintenanceStatus | null> {
  const response = await apiFetch(url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Accept: 'application/json' },
    body: JSON.stringify(policy),
  });
  if (response.status === 409) return null;
  if (!response.ok) throw new Error(translateActive('admin.maintenance.saveError'));
  return response.json();
}
