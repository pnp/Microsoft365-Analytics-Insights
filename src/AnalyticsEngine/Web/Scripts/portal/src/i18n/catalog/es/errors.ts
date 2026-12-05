import type { errors as en } from '../en/errors';

/**
 * Spanish (es-ES) text for the messages the API layer raises and the pages put on screen.
 *
 * Typed against the English module, so a key added there without a translation here fails the
 * build rather than reaching a customer as English text inside a Spanish page.
 */
const errors: Record<keyof typeof en, string> = {
  // Shared API/session errors
  'errors.http.sessionExpired': 'La sesión ha caducado. Vuelva a cargar la página para iniciar sesión de nuevo.',
  'errors.http.unexpected': 'Se ha producido un error en el servidor. Si el problema continúa, facilite esta referencia de error a su administrador: {errorId}',
  'errors.userLookup.requestFailed': 'La solicitud ha fallado ({status})',
  'errors.userLookup.notFound': "No se encontró ningún usuario con el UPN '{upn}'.",
  'errors.userLookup.missingUpn': "Se requiere el parámetro de consulta 'upn'.",
  'errors.userLookup.unknownCategory': "Categoría desconocida '{category}'.",
  'errors.userLookup.categoryNoDrilldown': "La categoría '{category}' no admite el desglose.",
  'errors.userLookup.unknownReport': 'Ese informe no se puede explicar aquí.',

  // User organisations API
  'errors.userOrgs.requestFailed': 'La solicitud ha fallado ({status})',
  'errors.userFilter.dimensionsFailed': 'No se han podido cargar los atributos para filtrar ({status}).',
  'errors.userFilter.valuesFailed': 'No se han podido cargar los valores de este atributo ({status}).',
  'errors.copilotAdoptionSettings.unavailable':
    'No se ha podido leer la configuración de puntuación de Adopción de Copilot, por lo que este informe no está disponible ahora. Vuelva a intentarlo en breve.',
  'errors.globalFilter.unavailable':
    'No se ha podido leer el filtro de informes que estableció un administrador del portal, por lo que este informe no está disponible ahora. Vuelva a intentarlo en breve.',
  'errors.globalFilter.invalid':
    'Esta versión del portal no puede leer el filtro de informes que estableció un administrador del portal, por lo que este informe no está disponible. Pida a un administrador del portal que lo revise.',
  'errors.globalFilter.directoryUnavailable':
    'No se ha podido leer el directorio de usuarios al que se aplican los filtros de los informes, por lo que este informe filtrado no está disponible ahora. Vuelva a intentarlo en breve.',
  'errors.globalFilter.invalidFilter': 'El servidor rechazó el filtro tal como está escrito. Revise cada condición y vuelva a intentarlo.',
  'errors.globalFilter.revisionConflict':
    'Otra persona cambió el filtro global después de que usted lo abriera. Recargue para ver su cambio antes de guardar el suyo. Se perderán los cambios que no haya guardado.',
  'errors.globalFilter.storageUnavailable':
    'La base de datos no se ha actualizado para guardar un filtro global, por lo que no se ha podido guardar.',
  'errors.globalFilter.saveFailed':
    'No se ha podido guardar el filtro global. El error se ha registrado. Vuelva a intentarlo en breve.',
  'errors.globalFilter.effectiveFailed':
    'No se ha podido comprobar si hay un filtro establecido por un administrador del portal ({status}).',
  'errors.globalFilter.loadFailed': 'No se ha podido cargar el filtro global ({status}).',
  'errors.globalFilter.saveFailedStatus': 'No se ha podido guardar el filtro global ({status}).',
  'errors.globalFilter.previewFailed': 'No se ha podido obtener la vista previa del filtro global ({status}).',
  'errors.userOrgs.fileUnreadable': 'No se ha podido leer el archivo.',
  'errors.userOrgs.importNotStarted': 'No se ha podido iniciar la importaci\u00f3n.',
  'errors.userOrgs.saveFailed': 'No se ha podido guardar el tipo de organizaci\u00f3n.',
  'errors.userOrgs.loadFailed': 'No se han podido cargar los tipos de organizaci\u00f3n.',
  'errors.userOrgs.deleteFailed': 'No se ha podido eliminar el tipo de organizaci\u00f3n.',
  'errors.userOrgs.testFailed': 'No se ha podido probar el atributo.',
  'errors.userOrgs.network':
    'No se ha podido contactar con el servidor. Compruebe la conexi\u00f3n y vuelva a intentarlo. Si eligi\u00f3 un archivo, vuelva a elegirlo por si ha cambiado en el disco.',

  // Agent costs API
  'errors.agentCosts.availabilityFailed': 'No se ha podido cargar la disponibilidad de costes de agentes ({status}).',
  'errors.agentCosts.summaryFailed': 'No se ha podido cargar el resumen de costes de agentes ({status}).',
  'errors.agentCosts.trendFailed': 'No se ha podido cargar la tendencia diaria de créditos ({status}).',
  'errors.agentCosts.breakdownFailed': 'No se ha podido cargar el desglose de créditos ({status}).',
  'errors.agentCosts.detailFailed': 'No se han podido cargar las filas detalladas de créditos ({status}).',
  'errors.agentCosts.azureBreakdownFailed': 'No se ha podido cargar el desglose de costes de Azure ({status}).',
  'errors.agentCosts.filtersFailed': 'No se han podido cargar los filtros disponibles ({status}).',
  'errors.agentCosts.loadFailed': 'No se han podido cargar las cifras de costes de agentes. Si sigue ocurriendo, compruebe que la base de datos sea accesible y que las importaciones de costes de agentes se hayan ejecutado al menos una vez.',

  'errors.agentProfile.summaryFailed': 'No se ha podido cargar el uso del agente ({status}).',
  'errors.agentProfile.peopleFailed': 'No se han podido cargar las personas que usaron el agente ({status}).',
  'errors.agentProfile.costsFailed': 'No se han podido cargar los costes del agente ({status}).',
  'errors.agentProfile.agentNotFound': 'Ningún registro de interacción de Copilot ha nombrado un agente con este identificador.',
  'errors.agentProfile.loadFailed': 'No se ha podido cargar el perfil del agente. Si sigue ocurriendo, compruebe que la base de datos sea accesible.',
  'errors.agentProfile.invalidRequest': 'El servidor no ha aceptado la solicitud de este perfil de agente. Vuelva a abrir el perfil desde una lista de agentes.',

  // Copilot adoption API
  'errors.copilotAdoption.analysisStillRunning': 'El análisis de adopción de Copilot está tardando más de lo esperado y aún no ha finalizado. Sigue ejecutándose en el servidor; vuelva a cargar la página dentro de unos minutos.',
  'errors.copilotAdoption.analysisStillRunningWithReference': 'El análisis de adopción de Copilot está tardando más de lo esperado y aún no ha finalizado. Sigue ejecutándose en el servidor; vuelva a cargar la página dentro de unos minutos. Si sigue ocurriendo, incluya la referencia {runId} al notificarlo.',
  'errors.copilotAdoption.availabilityFailed': 'No se ha podido cargar la disponibilidad de adopción de Copilot ({status}).',
  'errors.copilotAdoption.summaryFailed': 'No se ha podido cargar el resumen de adopción de Copilot ({status}).',
  'errors.copilotAdoption.filtersFailed': 'No se han podido cargar los filtros de adopción de Copilot ({status}).',
  'errors.copilotAdoption.licensedUsersFailed': 'No se han podido cargar los usuarios con licencia de Copilot ({status}).',
  'errors.copilotAdoption.opportunitiesFailed': 'No se han podido cargar las oportunidades de licencias de Copilot ({status}).',
  'errors.copilotAdoption.coworkFailed': 'No se ha podido cargar la lista de preparación de Cowork ({status}).',
  'errors.copilotAdoption.queriesFailed': 'No se han podido cargar las consultas de adopción de Copilot ({status}).',

  // DLP API
  'errors.dlp.availabilityFailed': 'No se ha podido cargar la disponibilidad de DLP ({status}).',
  'errors.dlp.summaryFailed': 'No se ha podido cargar el resumen de DLP ({status}).',
  'errors.dlp.governanceFailed': 'No se han podido cargar las señales de gobernanza de Copilot ({status}).',

  // Health API
  'errors.health.summaryFailed': 'No se ha podido cargar el estado del sistema ({status}).',
  'errors.health.dataFailed': 'No se ha podido cargar la información general de datos ({status}).',
  'errors.health.livenessFailed': 'No se ha podido cargar el estado de actividad de la importación ({status}).',
  'errors.health.exceptionsFailed': 'No se han podido cargar las excepciones ({status}).',
  'errors.health.componentsFailed': 'No se ha podido cargar el estado de los componentes ({status}).',
  'errors.health.configFailed': 'No se ha podido cargar la configuración ({status}).',

  // Install/profiling/status APIs
  'errors.installLog.loadFailed': 'No se ha podido cargar el registro de instalación ({status}).',
  'errors.profiling.statusFailed': 'No se ha podido cargar el estado de generación de perfiles ({status}).',
  'errors.profiling.traceLogsFailed': 'No se han podido cargar los registros de seguimiento de generación de perfiles ({status}).',
  'errors.systemStatus.loadFailed': 'No se ha podido cargar el estado del sistema ({status}).',
  'errors.userImportCheckpoint.loadFailed':
    'No se ha podido cargar el punto de control de la importación de usuarios ({status}).',
  'errors.userImportCheckpoint.clearFailed':
    'No se ha podido borrar el punto de control de la importación de usuarios ({status}).',
  'errors.userImportCheckpoint.storageUnavailable':
    'No se ha podido conectar con Azure Table Storage, donde se guarda el punto de control. Compruebe que esta aplicación web puede conectarse a la cuenta de almacenamiento de la solución y que su identidad en tiempo de ejecución puede leer y escribir tablas, y vuelva a intentarlo.',
  'errors.userImportCheckpoint.storageNotConfigured':
    'Azure Storage no está configurado en esta implementación, así que no hay ningún punto de control que borrar.',
  'errors.userImportCheckpoint.organisationTypesUnavailable':
    'No se han podido leer de la base de datos los tipos de organización de usuarios, que determinan dónde se guarda el punto de control, así que no se puede mostrar ni borrar. No se ha cambiado nada. Compruebe que la base de datos es accesible y vuelva a intentarlo.',
  'errors.userScope.loadFailed': 'No se ha podido cargar el ámbito de usuarios ({status}).',
  'errors.userScope.refreshFailed':
    'No se ha podido actualizar el ámbito de usuarios desde Microsoft Graph ({status}).',
  'errors.userScope.startFailed': 'No se ha podido iniciar la purga del ámbito de usuarios ({status}).',
  'errors.userScope.pollFailed': 'No se ha podido cargar el progreso de la purga ({status}).',
  'errors.userScope.cancelFailed': 'No se ha podido detener la purga ({status}).',
  'errors.userScope.acknowledgementRequired': 'Marque la confirmación antes de iniciar la purga.',
  'errors.userScope.scopeNotFiltered':
    'UserGroupsFilter no está limitando las importaciones, así que no hay población fuera de ámbito que purgar.',
  'errors.userScope.scopeUnavailable':
    'El ámbito de usuarios no está disponible. Resuelva los grupos configurados antes de iniciar una purga.',
  'errors.userScope.scopeEmpty':
    'El filtro configurado no contiene actualmente a nadie, así que la purga está bloqueada hasta que el ámbito se resuelva con al menos una persona.',
  'errors.userScope.nothingToPurge': 'No hay usuarios de la base de datos fuera del ámbito actual.',
  'errors.userScope.purgeAlreadyRunning':
    'Ya se está ejecutando una purga del ámbito de usuarios. Espere a que termine o deténgala antes de iniciar otra.',
  'errors.userScope.jobNotFound': 'Ese trabajo de purga ya no existe.',
  'errors.userScope.jobNotActive': 'Ese trabajo de purga ya no se está ejecutando.',
  'errors.userScope.databaseUnavailable':
    'La base de datos de análisis no está disponible. Compruebe la conexión de base de datos y vuelva a intentarlo.',
  'errors.userScope.storageUnavailable':
    'No se ha podido conectar con Azure Table Storage, donde las purgas guardan su progreso. Compruebe que esta aplicación web puede conectarse a la cuenta de almacenamiento de la solución y que su identidad en tiempo de ejecución puede leer y escribir tablas, y vuelva a intentarlo.',
  'errors.userScope.purgeExceedsConfirmed':
    'Ahora hay más personas fuera del ámbito que el número que confirmó, por lo que la purga no se ha iniciado y no se ha eliminado nada. Revise el nuevo número y vuelva a marcar la casilla para confirmarlo.',
  'errors.userScope.filterChanged':
    'UserGroupsFilter ha cambiado desde que se cargó esta página, por lo que la purga no se ha iniciado y no se ha eliminado nada. Revise el filtro y los nuevos números y vuelva a confirmar.',
  'errors.updateCheck.failed': 'No se han podido buscar actualizaciones ({status}).',

  // Licence activity API
  'errors.licenceActivity.figuresExpired': 'Estas cifras ya no se conservan. Actualice el informe para recuperar un conjunto actualizado.',
  'errors.licenceActivity.figuresExpiredForAction': 'Estas cifras ya no se conservan. Actualice el informe para recuperar un conjunto actualizado antes de continuar o exportar.',
  'errors.licenceActivity.licenceNotOnScreen': 'Esa licencia no forma parte de las cifras que se muestran ahora en pantalla. Actualice el informe e inténtelo de nuevo.',
  'errors.licenceActivity.summaryUsersMismatch': 'El resumen y la lista de usuarios ya no proceden del mismo conjunto de cifras. Actualice el informe antes de exportar.',
  'errors.licenceActivity.userDetailsImportOff': 'La actividad de licencias no está disponible: la importación de detalles de usuario está desactivada en esta implementación.',
  'errors.licenceActivity.userDetailsImportOffSpecific': 'Este informe necesita que la importación de detalles de usuario esté activada para que las licencias puedan emparejarse con las personas que las tienen.',
  'errors.licenceActivity.badRequest': 'Se ha rechazado esa solicitud. Compruebe las fechas y los filtros seleccionados.',
  'errors.licenceActivity.invalidRequest': 'Esa solicitud no es válida. Compruebe las fechas y los filtros seleccionados.',
  'errors.licenceActivity.anotherReportPreparing': 'Se está preparando otro informe de licencias ahora mismo. Inténtelo de nuevo en unos segundos.',
  'errors.licenceActivity.licenceReportingBusy': 'Los informes de licencias están ocupados. Inténtelo de nuevo en unos segundos.',
  'errors.licenceActivity.loadFailed': 'No se pudo cargar la actividad de licencias. Vuelva a intentar la solicitud. Referencia: {reference}',
  'errors.licenceActivity.validation.supplyBothDates': 'Indique las fechas desde y hasta en formato YYYY-MM-DD.',
  'errors.licenceActivity.validation.dateRange': 'Elija fechas UTC inclusivas de 7 a 180 días, que terminen antes de hoy. Los intervalos personalizados nunca se redondean.',
  'errors.licenceActivity.validation.earliestDate': 'La fecha más antigua admitida es 1753-01-01.',
  'errors.licenceActivity.validation.invalidIds': 'Los identificadores de licencia deben ser positivos; los identificadores demográficos deben ser cero (desconocido) o positivos.',
  'errors.licenceActivity.validation.invalidWorkload': 'Elija teams, outlook, onedrive, sharepoint o copilot.',
  'errors.licenceActivity.validation.invalidSort': 'Elija una ordenación admitida y asc o desc.',
  'errors.licenceActivity.validation.invalidPaging': 'Top y pageSize deben ser de 1 a 100; page debe ser de 1 a 10000.',
  'errors.licenceActivity.validation.invalidSearch': 'La búsqueda debe contener como máximo 100 caracteres y ningún carácter de control.',
  'errors.licenceActivity.validation.dateFormat': 'Las fechas deben usar el formato YYYY-MM-DD.',
  'errors.licenceActivity.availabilityBusy': 'El servidor está ocupado o no ha podido preparar la disponibilidad de actividad de licencias. Inténtelo de nuevo en unos instantes.',
  'errors.licenceActivity.availabilityForbidden': 'No tiene permiso para ver la disponibilidad de actividad de licencias.',
  'errors.licenceActivity.availabilityFailed': 'No se ha podido cargar la disponibilidad de actividad de licencias ({status}).',
  'errors.licenceActivity.overviewBusy': 'El servidor está ocupado o no ha podido preparar el resumen de actividad de licencias. Inténtelo de nuevo en unos instantes.',
  'errors.licenceActivity.overviewForbidden': 'No tiene permiso para ver el resumen de actividad de licencias.',
  'errors.licenceActivity.overviewFailed': 'No se ha podido cargar el resumen de actividad de licencias ({status}).',
  'errors.licenceActivity.usersBusy': 'El servidor está ocupado o no ha podido preparar los usuarios con licencia. Inténtelo de nuevo en unos instantes.',
  'errors.licenceActivity.usersForbidden': 'No tiene permiso para ver los usuarios con licencia.',
  'errors.licenceActivity.usersFailed': 'No se han podido cargar los usuarios con licencia ({status}).',
  'errors.licenceActivity.excelExportBusy': 'El servidor está ocupado o no ha podido preparar la exportación de Excel. Inténtelo de nuevo en unos instantes.',
  'errors.licenceActivity.excelExportForbidden': 'No tiene permiso para ver la exportación de Excel.',
  'errors.licenceActivity.excelExportFailed': 'No se ha podido cargar la exportación de Excel ({status}).',

  // Reports API
  'errors.reports.areasFailed': 'No se han podido cargar las áreas de informes ({status}).',
  'errors.reports.copilotReportFailed': 'No se ha podido cargar el informe de Copilot ({status}).',
  'errors.reports.copilotAgentsReportFailed': 'No se ha podido cargar el informe de agentes de Copilot ({status}).',
  'errors.reports.usageReportFailed': 'No se ha podido cargar el informe de uso ({status}).',
  'errors.reports.officeAppsReportFailed': 'No se ha podido cargar el informe de aplicaciones de Office ({status}).',
  'errors.reports.spoAuditReportFailed': 'No se ha podido cargar el informe de auditoría de SharePoint ({status}).',
  'errors.reports.webTrafficReportFailed': 'No se ha podido cargar el informe de tráfico web ({status}).',
  'errors.reports.callsReportFailed': 'No se ha podido cargar el informe de llamadas ({status}).',
  'errors.reports.emailsReportFailed': 'No se ha podido cargar el informe de correos electrónicos ({status}).',

  // Teams Explorer API
  'errors.teamsExplorer.dataSourcesFailed': 'No se han podido cargar los orígenes de datos de Teams ({status}).',
  'errors.teamsExplorer.overviewFailed': 'No se ha podido cargar el resumen de Teams ({status}).',
  'errors.teamsExplorer.adoptionFailed': 'No se ha podido cargar la adopción de Teams ({status}).',
  'errors.teamsExplorer.meetingsFailed': 'No se han podido cargar las reuniones y llamadas de Teams ({status}).',
  'errors.teamsExplorer.collaborationFailed': 'No se han podido cargar los equipos y canales ({status}).',
  'errors.teamsExplorer.conversationsFailed': 'No se ha podido cargar la información de conversaciones ({status}).',
  'errors.teamsExplorer.peopleFailed': 'No se han podido cargar las personas de Teams ({status}).',
  'errors.teamsExplorer.exportPeopleFailed': 'No se han podido exportar las personas ({status}).',
  'errors.teamsExplorer.exportDormantFailed': 'No se han podido exportar los inactivos ({status}).',
  'errors.teamsExplorer.exportTeamsFailed': 'No se han podido exportar los equipos ({status}).',
  'errors.teamsExplorer.exportChannelsFailed': 'No se han podido exportar los canales ({status}).',
  'errors.teamsExplorer.exportAdoptionFailed': 'No se ha podido exportar la adopción ({status}).',

  // Web activity API
  'errors.webActivity.dataSourcesFailed': 'No se han podido cargar los orígenes de datos de tráfico web ({status}).',
  'errors.webActivity.overviewFailed': 'No se ha podido cargar el resumen de actividad web ({status}).',
  'errors.webActivity.visitsFailed': 'No se han podido cargar las visitas ({status}).',
  'errors.webActivity.pagesFailed': 'No se han podido cargar las vistas de página ({status}).',
  'errors.webActivity.journeysFailed': 'No se han podido cargar los recorridos de visitantes ({status}).',
  'errors.webActivity.geographyFailed': 'No se ha podido cargar la geografía ({status}).',
  'errors.webActivity.searchFailed': 'No se han podido cargar las búsquedas web ({status}).',
  'errors.webActivity.technologyFailed': 'No se ha podido cargar la tecnología ({status}).',
  'errors.webActivity.exportPagesFailed': 'No se han podido exportar las páginas ({status}).',
  'errors.webActivity.exportQuietPagesFailed': 'No se han podido exportar las páginas silenciosas ({status}).',
  'errors.webActivity.exportSlowPagesFailed': 'No se han podido exportar las páginas lentas ({status}).',
  'errors.webActivity.exportEntryPagesFailed': 'No se han podido exportar las páginas de entrada ({status}).',
  'errors.webActivity.exportExitPagesFailed': 'No se han podido exportar las páginas de salida ({status}).',
  'errors.webActivity.exportTransitionsFailed': 'No se han podido exportar las transiciones ({status}).',
  'errors.webActivity.exportFlowsFailed': 'No se han podido exportar los flujos ({status}).',
  'errors.webActivity.exportSearchTermsFailed': 'No se han podido exportar los términos de búsqueda ({status}).',
  'errors.webActivity.exportTechnologyFailed': 'No se ha podido exportar la tecnología ({status}).',

  // Consulta de informe que ha fallado: el servidor envía un motivo estable y una referencia de error.
  'errors.reportQuery.failed': '{reason} (referencia de error {reference})',
  'errors.reportQuery.reason.Timeout': 'se ha agotado el tiempo de espera de la consulta',
  'errors.reportQuery.reason.Deadlock': 'un interbloqueo de la base de datos ha detenido la consulta',
  'errors.reportQuery.reason.Throttled': 'la base de datos estaba en su límite de recursos',
  'errors.reportQuery.reason.Unavailable': 'la base de datos no estaba disponible',
  'errors.reportQuery.reason.Connection': 'ha fallado la conexión con la base de datos',
  'errors.reportQuery.reason.Permission': 'la base de datos ha denegado el acceso',
  'errors.reportQuery.reason.SchemaMismatch': 'la base de datos no se ha actualizado a esta versión',
  'errors.reportQuery.reason.SqlError': 'la base de datos ha devuelto un error',
  'errors.reportQuery.reason.Cancelled': 'se ha cancelado la consulta',
  'errors.reportQuery.reason.OutOfMemory': 'el servidor web se ha quedado sin memoria',
  'errors.reportQuery.reason.Other': 'la consulta ha fallado',
};

export default errors;
