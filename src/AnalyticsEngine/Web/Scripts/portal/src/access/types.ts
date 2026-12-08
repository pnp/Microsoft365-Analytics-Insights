export type PortalPermission = 'administration' | 'seePii' | 'conversationContent';

export type PortalAccessRoles = Record<PortalPermission, string>;

export interface PortalAccessValue {
  status: 'loading' | 'ready' | 'error';
  enforced: boolean;
  administration: boolean;
  seePii: boolean;
  /**
   * Copilot conversation text. The server reads this from the app role even when role checks are
   * switched off, so unlike the other two it is never granted to everyone.
   */
  conversationContent: boolean;
  roles: PortalAccessRoles;
  applicationId: string | null;
}

export const PORTAL_PERMISSION_ERROR_CODE = 'portalPermissionRequired';

export const DEFAULT_PORTAL_ACCESS_ROLES: PortalAccessRoles = {
  administration: 'Portal.Administration',
  seePii: 'Portal.SeePII',
  conversationContent: 'Portal.ConversationContent',
};

export const FAIL_CLOSED_PORTAL_ACCESS: PortalAccessValue = {
  status: 'error',
  enforced: true,
  administration: false,
  seePii: false,
  conversationContent: false,
  roles: DEFAULT_PORTAL_ACCESS_ROLES,
  applicationId: null,
};

export const LOADING_PORTAL_ACCESS: PortalAccessValue = {
  ...FAIL_CLOSED_PORTAL_ACCESS,
  status: 'loading',
};

/**
 * Every permission a blanket grant gives. Like the server's, it never includes conversation content,
 * which only its app role grants.
 */
export const ALL_GRANTED_PORTAL_ACCESS: PortalAccessValue = {
  status: 'ready',
  enforced: true,
  administration: true,
  seePii: true,
  conversationContent: false,
  roles: DEFAULT_PORTAL_ACCESS_ROLES,
  applicationId: null,
};

/**
 * What a route check needs to know. `conversationContent` is optional so code that never shows
 * conversation text need not mention it; a missing flag is read as not granted.
 */
export type PortalPermissionFlags = Pick<PortalAccessValue, 'administration' | 'seePii'>
  & Partial<Pick<PortalAccessValue, 'conversationContent'>>;

export function permissionGranted(access: PortalPermissionFlags, permission: PortalPermission): boolean {
  return access[permission] === true;
}

export function roleForPermission(access: Pick<PortalAccessValue, 'roles'>, permission: PortalPermission): string {
  return access.roles[permission];
}
