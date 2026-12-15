import type { app as en } from '../en/app';

/**
 * Spanish (es-ES) text for the application shell.
 *
 * Typed against the English module, so a key added there without a translation here fails the
 * build rather than reaching a customer as English text inside a Spanish page.
 *
 * Product and feature names Microsoft ships untranslated in Spanish - "Copilot", "Teams", "DLP" -
 * are deliberately left as they are. A Spanish-speaking M365 administrator sees those words in
 * their own admin centre, so translating them here would make the portal harder to follow, not
 * easier.
 */
const app: Record<keyof typeof en, string> = {
  'app.route.agentCostConnection': 'Conexión de facturación de Copilot Studio',
  'app.route.copilotCostConnection': 'Historial de créditos de Copilot (versión preliminar)',
  'app.signOut': 'Cerrar sesi\u00f3n',
  'app.signIn.title': 'No hemos podido verificar su inicio de sesión',
  'app.signIn.help': 'Compruebe que su navegador permite las cookies de este sitio y vuelva a intentarlo.',
  'app.signIn.retry': 'Volver a iniciar sesión',
  'app.signIn.support': 'Si el problema continúa, cierre y vuelva a abrir el navegador. Si sigue sin poder iniciar sesión, póngase en contacto con su administrador.',
  'app.nav.collapse': 'Contraer la navegaci\u00f3n',
  'app.nav.expand': 'Expandir la navegaci\u00f3n',
  'app.nav.ariaLabel': 'Navegaci\u00f3n de {area}',

  'app.routeError.title': 'No se ha podido mostrar esta página',
  'app.routeError.body': 'Algo ha fallado al abrirla. Vuelva a cargarla para intentarlo de nuevo o elija otra página en la navegación. Si sigue ocurriendo, facilite al administrador los detalles que aparecen a continuación.',
  'app.routeError.detail': 'Detalles: {message}',
  'app.routeError.reload': 'Volver a cargar',

  'app.language.label': 'Idioma',
  'app.language.choose': 'Cambiar idioma',
  'app.language.current': 'Idioma: {language}',
  'app.print.buildLabel': 'compilación {build}',
  'app.print.developmentBuild': 'compilación de desarrollo',
  'app.buildLabel': 'Compilación {build}',
  'app.stableBuildLabel': 'Compilación estable {build}',

  'app.area.insights': 'An\u00e1lisis',
  'app.area.admin': 'Administraci\u00f3n',

  'app.navGroup.service': 'Servicio',
  'app.navGroup.connections': 'Conexiones',
  'app.navGroup.users': 'Usuarios y ámbito',
  'app.navGroup.reporting': 'Copilot e informes',
  'app.workload.copilot': 'Copilot',
  'app.workload.agents': 'Agentes',
  'app.workload.apps': 'Aplicaciones y licencias',
  'app.workload.sharepoint': 'SharePoint y OneDrive',
  'app.workload.teams': 'Teams',

  'app.route.overview': 'Resumen',
  'app.route.reports': 'Informes',
  'app.route.teamsExplorer': 'Explorador de Teams',
  'app.route.webActivity': 'Actividad web',
  'app.route.copilotAdoption': 'Adopci\u00f3n de Copilot',
  'app.route.licenceActivity': 'Actividad de licencias',
  'app.route.activityAnalysis': 'Análisis de actividad',
  'app.route.agentCosts': 'Costes de agentes',
  'app.route.agentProfile': 'Perfil del agente',
  'app.route.copilotInvestment': 'Inversión en Copilot',
  'app.route.copilotSpend': 'Gasto en Copilot',
  'app.route.copilotConversations': 'Conversaciones de Copilot',
  'app.route.copilotInvestmentAssumptions': 'Supuestos de inversión en Copilot',
  'app.route.dlp': 'Impacto de DLP',
  'app.route.health': 'Estado del servicio',
  'app.route.installLog': 'Registro de instalaci\u00f3n',
  'app.route.profiling': 'Generaci\u00f3n de perfiles',
  'app.route.teamsPermissions': 'Permisos de Teams',
  'app.route.userLookup': 'Consulta de datos de usuario',
  'app.route.userOrgs': 'Organizaciones de usuario',
  'app.route.userImport': 'Importación de usuarios',
  'app.route.userScope': 'Ámbito de usuarios',
  'app.route.globalFilter': 'Filtro de informes',
  'app.route.copilotAuditBackfill': 'Relleno de auditoría de Copilot',
  'app.route.leadershipCohort': 'Grupo directivo',
  'app.route.copilotAdoptionSettings': 'Configuración de adopción de Copilot',
  'app.route.configuration': 'Configuraci\u00f3n del servicio',
  'app.route.agent365Catalog': 'Catálogo de Agent 365',
};

export default app;
