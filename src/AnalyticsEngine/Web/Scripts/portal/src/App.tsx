import { Suspense, useCallback, useEffect, useState } from 'react';
import { Navigate, Route, Routes, useLocation, useNavigate } from 'react-router-dom';
import {
  makeStyles,
  tokens,
  Tab,
  TabList,
  Text,
  Button,
  Card,
  Hamburger,
  MessageBar,
  MessageBarBody,
  NavDrawer,
  NavDrawerBody,
  NavDrawerHeader,
  NavItem,
  NavCategory,
  NavCategoryItem,
  NavSubItem,
  NavSubItemGroup,
  NavSectionHeader,
  Tooltip,
  type SelectTabEventHandler,
} from '@fluentui/react-components';
import { Dismiss20Regular, SignOut20Regular } from '@fluentui/react-icons';
import { AppToaster } from './components/toast';
import Spinner from './components/Spinner';
import {
  AREAS,
  DEFAULT_PATH,
  ROUTES,
  areaForPath,
  groupedRoutesForArea,
  missingPermission,
  navRoutesForArea,
  visibleAreas,
  WORKLOADS,
  type PortalRoute,
} from './navigation';
import { PRODUCT_NAME, REPOSITORY_URL, printedBuildText } from './product';
import { LanguageSwitcher, useT, type TranslationKey } from './i18n';
import { roleForPermission, usePortalAccess, type PortalPermission } from './access';
import { postToServer } from './auth/serverPost';
import { useGlobalFilter } from './components/globalFilter/GlobalFilterProvider';
import ReportAreasProvider, { useReportAreas } from './components/ReportAreasProvider';
import RouteErrorBoundary from './components/RouteErrorBoundary';
import { reportMonths, reportPageEnabled, reportPageForPath, reportPath } from './reportNavigation';

const useStyles = makeStyles({
  header: {
    display: 'flex',
    alignItems: 'center',
    justifyContent: 'space-between',
    backgroundColor: tokens.colorBrandBackground,
    color: tokens.colorNeutralForegroundOnBrand,
    paddingInline: '20px',
    height: '48px',
    '@media (max-width: 700px)': {
      height: 'auto',
      minHeight: '64px',
      paddingInline: '12px',
      paddingBlock: '8px',
    },
  },
  brand: {
    color: tokens.colorNeutralForegroundOnBrand,
    fontWeight: tokens.fontWeightSemibold,
    '@media (max-width: 700px)': {
      fontSize: tokens.fontSizeBase300,
      minWidth: 0,
    },
  },
  headerActions: {
    display: 'flex',
    alignItems: 'center',
    gap: '4px',
  },
  signOut: {
    color: tokens.colorNeutralForegroundOnBrand,
  },
  areaBar: {
    display: 'flex',
    alignItems: 'center',
    gap: '4px',
    backgroundColor: tokens.colorNeutralBackground1,
    paddingInline: '12px',
    boxShadow: tokens.shadow4,
  },
  layout: {
    display: 'flex',
    alignItems: 'stretch',
    // Fill the viewport below the 48px header and the ~44px area bar so the nav rail runs the
    // full height of the page rather than only as far as the content happens to reach.
    minHeight: 'calc(100vh - 92px)',
  },
  nav: {
    height: 'auto',
    flexShrink: 0,
  },
  content: {
    // min-width: 0 stops a wide page (tables, charts) forcing the flex row wider than the
    // viewport and pushing the nav rail off-screen.
    flexGrow: 1,
    minWidth: 0,
    padding: '24px',
    '@media (max-width: 700px)': {
      padding: '16px',
    },
  },
  contentInner: {
    maxWidth: '1120px',
    marginInline: 'auto',
  },
  shellMessage: {
    marginBottom: '16px',
  },
  denied: {
    display: 'flex',
    flexDirection: 'column',
    gap: '8px',
  },
});

/**
 * The route the browser's history is on *right now*.
 *
 * `useLocation` reports the last committed render, which lags a navigation that has been pushed
 * but not yet rendered - pages load lazily, so that gap is real. It therefore cannot answer "are
 * we already going there?" for a second click, and using it leads to both duplicate history
 * entries and silently dropped clicks. pushState/replaceState update the URL synchronously, so
 * under HashRouter the hash always can.
 *
 * Parsed the way HashRouter parses it, so a hand-typed `#insights/overview` reads the same as the
 * canonical `#/insights/overview`. Falls back to the committed path only when there is no fragment
 * at all - a host that is not hash-routed, where the committed path is the best available answer.
 */
function currentRoutePath(committedPath: string): string {
  const hash = typeof window === 'undefined' ? '' : window.location.hash;
  if (!hash.startsWith('#')) {
    if (import.meta.env.DEV && typeof window !== 'undefined') {
      // Not hash-routed: the committed path is all there is, which is the lagging value this
      // function exists to avoid. Nav would go back to duplicating history entries and dropping
      // clicks during an in-flight navigation, silently - so say so rather than degrade quietly.
      console.warn('[portal] No hash route found - App expects HashRouter. Nav de-duplication is degraded.');
    }
    return committedPath;
  }

  const path = hash.slice(1).split(/[?#]/)[0];
  if (!path) return '/';
  return path.startsWith('/') ? path : `/${path}`;
}

const PERMISSION_NAME_KEYS: Readonly<Record<PortalPermission, TranslationKey>> = {
  administration: 'access.permission.administration.name',
  seePii: 'access.permission.seePii.name',
  conversationContent: 'access.permission.conversationContent.name',
};

function permissionName(permission: PortalPermission, t: ReturnType<typeof useT>): string {
  return t(PERMISSION_NAME_KEYS[permission]);
}

function AccessDeniedPanel({ permission }: { permission: PortalPermission }) {
  const styles = useStyles();
  const t = useT();
  const access = usePortalAccess();
  const role = roleForPermission(access, permission);
  return (
    <Card className={styles.denied}>
      <Text weight="semibold" size={500}>{t('access.denied.title')}</Text>
      <Text>{t('access.denied.body', { permission: permissionName(permission, t), role })}</Text>
      <Text size={200}>
        {access.applicationId
          ? t('access.denied.applicationId', { applicationId: access.applicationId })
          : t('access.denied.applicationUnknown')}
      </Text>
    </Card>
  );
}

function RouteElement({ route }: { route: PortalRoute }) {
  const access = usePortalAccess();
  const permission = missingPermission(route, access);
  return permission ? <AccessDeniedPanel permission={permission} /> : route.element;
}

/**
 * App shell: an Office 365-style brand header, an area switcher (Insights / Administration) and a
 * per-area left nav. Uses HashRouter so the whole SPA is served by a single MVC action (no IIS /
 * MVC route changes to add pages).
 *
 * Routing and navigation are both driven from the route table in ./navigation, so the two cannot
 * drift and adding a page means adding one entry there.
 *
 * The shell is marked up for print with `data-print` attributes (see the `@media print` block in
 * index.css): the brand bar, area switcher and nav rail are dropped, and the layout wrappers are
 * flattened so the page itself gets the whole sheet instead of a 1120px column beside a menu. The
 * report sits inside a layout table whose `<tfoot>` is the running footer, because that is the
 * only construct a browser repeats on every printed page *and* reserves room for.
 */
export default function App() {
  const location = useLocation();
  const access = usePortalAccess();
  return (
    <ReportAreasProvider enabled={access.status !== 'loading' && areaForPath(location.pathname) === 'insights'}>
      <AppShell />
    </ReportAreasProvider>
  );
}

function AppShell() {
  const styles = useStyles();
  const location = useLocation();
  const navigate = useNavigate();
  const t = useT();
  const access = usePortalAccess();
  const { viewKey } = useGlobalFilter();
  const [compact, setCompact] = useState(() => window.matchMedia('(max-width: 700px)').matches);
  const [navOpen, setNavOpen] = useState(() => !window.matchMedia('(max-width: 700px)').matches);
  const [reportPeriod, setReportPeriod] = useState(() => reportMonths(location.search));
  const reportAvailability = useReportAreas();
  const activeWorkload = ROUTES.find(route => route.path === location.pathname)?.workload;
  const [expansion, setExpansion] = useState<{ path: string; open: string[] }>({
    path: location.pathname,
    open: activeWorkload ? [activeWorkload] : [],
  });
  const openCategories = expansion.path === location.pathname ? expansion.open : activeWorkload ? [activeWorkload] : [];
  const build = printedBuildText();

  useEffect(() => {
    const query = window.matchMedia('(max-width: 700px)');
    const changed = (event: MediaQueryListEvent) => {
      setCompact(event.matches);
      setNavOpen(!event.matches);
    };
    query.addEventListener('change', changed);
    return () => query.removeEventListener('change', changed);
  }, []);

  useEffect(() => {
    if (location.pathname === '/insights/reports' || reportPageForPath(location.pathname)) {
      setReportPeriod(reportMonths(location.search));
    }
  }, [location.pathname, location.search]);

  const currentArea = areaForPath(location.pathname);
  const routesKey = currentArea === 'insights' ? `insights-${viewKey}` : 'admin';
  const areas = visibleAreas(access);
  // A bookmarked address in an area this user cannot see still needs a way out, so the navigation
  // falls back to the first area they can see while the page itself explains what is missing.
  const navArea = areas.some((a) => a.id === currentArea) ? currentArea : (areas[0]?.id ?? currentArea);
  const navGroups = groupedRoutesForArea(navArea, navRoutesForArea(navArea, access));
  const insightRoutes = navRoutesForArea('insights', access).filter(route =>
    !route.reportPage || route.path === location.pathname ||
    (reportAvailability.areas !== null && reportPageEnabled(route.reportPage, reportAvailability.areas)),
  );
  const inAdministration = currentArea === 'admin';
  // Role checks off give everyone conversation text too, so the warning shows wherever that text is read.
  const showsConversationText = ROUTES.find(route => route.path === location.pathname)?.requires === 'conversationContent';

  const goTo = useCallback(
    (target: string) => {
      if (compact) setNavOpen(false);
      // Navigating to the entry history is already on would push an identical entry, so the
      // browser's Back button would look like it is doing nothing. Anything else navigates: a
      // click must never be silently dropped, however fast it follows the previous one.
      if (target === currentRoutePath(location.pathname)) return;
      if (target === '/insights/reports' || reportPageForPath(target)) {
        const livePath = currentRoutePath(location.pathname);
        const liveSearch = window.location.hash.includes('?') ? window.location.hash.slice(window.location.hash.indexOf('?')) : location.search;
        const months = livePath === '/insights/reports' || reportPageForPath(livePath) ? reportMonths(liveSearch) : reportPeriod;
        navigate(reportPath(target, months));
      } else {
        navigate(target);
      }
    },
    [navigate, location.pathname, location.search, reportPeriod, compact],
  );

  const onAreaSelect: SelectTabEventHandler = (_event: unknown, data: { value: unknown }) => {
    const area = areas.find((a) => a.id === data.value);
    // TabList fires for the already-selected tab too, and re-navigating would bounce the user off
    // the page they are reading back to the area's home page. Compare against where history
    // actually is, so a tab click during an in-flight navigation is not discarded.
    const liveArea = areaForPath(currentRoutePath(location.pathname));
    if (area && area.id !== liveArea) goTo(area.homePath);
  };

  const header = (
    <header className={styles.header} data-print="hide">
      <Text size={400} className={styles.brand}>
        {/* The product's own name. Microsoft does not translate it, and neither do we: a
            customer searching for it, or matching it against their licence, needs the same
            string in every language. */}
        Microsoft 365 Advanced Analytics
      </Text>
      <div className={styles.headerActions}>
        <LanguageSwitcher />
        <Button
          appearance="transparent"
          className={styles.signOut}
          icon={<SignOut20Regular />}
          onClick={() => {
            // Server-side OIDC sign-out: a POST from this page, which the server requires (#853)
            postToServer('/Account/SignOut');
          }}
        >
          {t('app.signOut')}
        </Button>
      </div>
    </header>
  );

  if (access.status === 'loading') {
    // No area switcher or navigation until the user's permissions are known, so the Administration
    // tab never flashes up for someone who cannot open it.
    return (
      <>
        <AppToaster />
        {header}
        <main className={styles.content}>
          <div className={styles.contentInner} style={{ textAlign: 'center', padding: '32px' }}>
            <Spinner size={80} label={t('access.loading')} />
          </div>
        </main>
      </>
    );
  }

  return (
    <>
      <AppToaster />
      {header}

      <div className={styles.areaBar} data-print="hide">
        <Tooltip
          content={navOpen ? t('app.nav.collapse') : t('app.nav.expand')}
          relationship="label"
        >
          <Hamburger onClick={() => setNavOpen(!navOpen)} />
        </Tooltip>
        <TabList selectedValue={currentArea} onTabSelect={onAreaSelect} size="large">
          {areas.map((area) => (
            <Tab key={area.id} value={area.id}>
              {t(area.labelKey)}
            </Tab>
          ))}
        </TabList>
      </div>

      {/* The printed report's running footer is a <tfoot>, which is why the shell is a table: it is
          the only construct a browser both repeats on every printed page and reserves the space
          for, so the last line of a full page cannot print through it. On screen index.css
          flattens the whole thing back to block flow, so this is layout-neutral there.
          `role="presentation"` because it is a layout table and has nothing to say to a screen
          reader; the footer's own text and link stay in the accessibility tree. */}
      <table role="presentation" data-print="shell">
        <tbody>
          <tr>
            <td>
              <div className={styles.layout} data-print="content">
                <NavDrawer
                  open={navOpen}
                  type={compact ? 'overlay' : 'inline'}
                  onOpenChange={(_event, data) => setNavOpen(data.open)}
                  className={styles.nav}
                  data-print="hide"
                  selectedValue={location.pathname}
                  selectedCategoryValue={activeWorkload ?? ''}
                  openCategories={openCategories}
                  onNavCategoryItemToggle={(_event, data) => {
                    const value = String(data.categoryValue ?? data.value);
                    setExpansion({
                      path: location.pathname,
                      open: openCategories.includes(value) ? openCategories.filter(id => id !== value) : [...openCategories, value],
                    });
                  }}
                  onNavItemSelect={(_event: unknown, data: { value: unknown }) => goTo(String(data.value))}
                  aria-label={t('app.nav.ariaLabel', {
                    area: t(AREAS.find((a) => a.id === navArea)?.labelKey ?? AREAS[0].labelKey),
                  })}
                >
                  {compact && (
                    <NavDrawerHeader>
                      <Button appearance="subtle" icon={<Dismiss20Regular />} onClick={() => setNavOpen(false)}>
                        {t('app.nav.collapse')}
                      </Button>
                    </NavDrawerHeader>
                  )}
                  <NavDrawerBody>
                    {navArea === 'insights' ? (
                      <>
                        {insightRoutes.filter(route => route.path === '/insights/overview' || route.path === '/insights/reports').map(route => (
                          <NavItem key={route.path} value={route.path} icon={route.icon}>{t(route.labelKey)}</NavItem>
                        ))}
                        {WORKLOADS.map(workload => {
                          const children = insightRoutes.filter(route => route.workload === workload.id);
                          if (children.length === 0) return null;
                          return (
                            <NavCategory key={workload.id} value={workload.id}>
                              <NavCategoryItem icon={workload.icon}>{t(workload.labelKey)}</NavCategoryItem>
                              <NavSubItemGroup>
                                {children.map(route => (
                                  <NavSubItem key={route.path} value={route.path}>{t(route.labelKey)}</NavSubItem>
                                ))}
                              </NavSubItemGroup>
                            </NavCategory>
                          );
                        })}
                        {insightRoutes.filter(route => !route.workload && route.path !== '/insights/overview' && route.path !== '/insights/reports').map(route => (
                          <NavItem key={route.path} value={route.path} icon={route.icon}>{t(route.labelKey)}</NavItem>
                        ))}
                      </>
                    ) : navGroups.map((bucket, i) => (
                      <div key={bucket.groupKey ?? `ungrouped-${i}`}>
                        {bucket.groupKey && <NavSectionHeader>{t(bucket.groupKey)}</NavSectionHeader>}
                        {bucket.routes.map((route) => (
                          <NavItem key={route.path} value={route.path} icon={route.icon}>
                            {t(route.labelKey)}
                          </NavItem>
                        ))}
                      </div>
                    ))}
                  </NavDrawerBody>
                </NavDrawer>

                <main className={styles.content} data-print="content">
                  <div className={styles.contentInner} data-print="content">
                    {access.status === 'error' && (
                      <MessageBar intent="warning" className={styles.shellMessage}>
                        <MessageBarBody>{t('access.checkFailed')}</MessageBarBody>
                      </MessageBar>
                    )}
                    {!access.enforced && (inAdministration || showsConversationText) && (
                      <MessageBar intent="warning" className={styles.shellMessage}>
                        <MessageBarBody>{t('access.enforcementOff')}</MessageBarBody>
                      </MessageBar>
                    )}
                    {navArea === 'insights' && reportAvailability.error && !location.pathname.startsWith('/insights/reports') && (
                      <MessageBar intent="warning" className={styles.shellMessage}>
                        <MessageBarBody>{reportAvailability.error}</MessageBarBody>
                        <Button onClick={reportAvailability.retry}>{t('common.action.refresh')}</Button>
                      </MessageBar>
                    )}
                    {/* A page that throws, or whose code chunk still cannot be loaded after the automatic
                        reload, is caught here, inside the shell, so the header and navigation stay usable
                        and the failure is said on screen rather than as a blank portal. */}
                    <RouteErrorBoundary resetKey={`${location.pathname}|${routesKey}`}>
                      <Suspense
                        fallback={
                          <div style={{ textAlign: 'center', padding: '32px' }}>
                            <Spinner size={80} label={t('common.state.loading')} />
                          </div>
                        }
                      >
                        {/* Keyed on the global filter's view in Insights, so switching it off or on - or an
                            administrator replacing it - remounts the report and every figure is fetched
                            again, rather than old figures sitting under a bar describing the new filter.
                            Administration pages are never remounted by it: an editor there would lose its
                            draft. */}
                        <Routes key={routesKey}>
                          <Route path="/" element={<Navigate to={DEFAULT_PATH} replace />} />
                          {ROUTES.map((route) => (
                            <Route key={route.path} path={route.path} element={<RouteElement route={route} />} />
                          ))}
                          <Route path="*" element={<Navigate to={DEFAULT_PATH} replace />} />
                        </Routes>
                      </Suspense>
                    </RouteErrorBoundary>
                  </div>
                </main>
              </div>
            </td>
          </tr>
        </tbody>
        {/* The repository URL is a real link so it stays clickable in a PDF, and is spelled out in
            full rather than hidden behind link text, because on paper an href is not recoverable. */}
        <tfoot data-print="footer">
          <tr>
            <td>
              {`${PRODUCT_NAME} (${build}) \u00b7 `}
              <a href={REPOSITORY_URL}>{REPOSITORY_URL}</a>
            </td>
          </tr>
        </tfoot>
      </table>
    </>
  );
}
