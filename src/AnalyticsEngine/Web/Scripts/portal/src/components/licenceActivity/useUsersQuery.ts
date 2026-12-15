import { fetchUsers } from '../../api/licenceActivityApi';
import type { UsersParams } from '../../types/licenceActivity';
import { useReportSnapshot } from '../shared/useReportSnapshot';

export function useUsersQuery(params: UsersParams | null, refreshToken?: number) {
  return useReportSnapshot(params, fetchUsers, refreshToken);
}
