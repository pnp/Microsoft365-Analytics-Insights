import type { licenceActivity as en } from '../en/licenceActivity';

/**
 * Spanish (es-ES) text for the Licence activity page and its panels.
 *
 * Typed against the English module, so a key added there without a translation here fails the
 * build rather than reaching a customer as English text inside a Spanish page.
 */
const licenceActivity: Record<keyof typeof en, string> = {
  'licenceActivity.users.workloadActivity': 'Actividad de {workload}',
  'licenceActivity.licenceFallbackName': 'Licencia {id}',
  // Shared vocabulary
  'licenceActivity.common.unknown': 'Desconocido',
  'licenceActivity.common.notMeasured': 'No medido',
  'licenceActivity.common.source': 'Origen:',
  'licenceActivity.common.lastImported': 'Última importación: {date}',
  'licenceActivity.common.dataFrom': 'Datos de {from} \u2013 {to}',
  'licenceActivity.common.measurementsTaken': '{observed} de {expected} mediciones realizadas',
  'licenceActivity.common.peopleCouldNotBeMatched': 'No se pudieron emparejar {count} personas',
  'licenceActivity.common.service': 'Servicio',
  'licenceActivity.common.licence': 'Licencia',
  'licenceActivity.common.peopleAssigned': 'Personas asignadas',
  'licenceActivity.common.people': 'Personas',
  'licenceActivity.common.department': 'Departamento',
  'licenceActivity.common.country': 'País',
  'licenceActivity.common.average': 'Media',
  'licenceActivity.common.lastActive': 'Última actividad',
  'licenceActivity.common.activity': 'Actividad',
  'licenceActivity.common.data': 'Datos',
  'licenceActivity.common.apply': 'Aplicar',
  'licenceActivity.common.refresh': 'Actualizar',
  'licenceActivity.common.search': 'Buscar',
  'licenceActivity.common.previous': 'Anterior',
  'licenceActivity.common.next': 'Siguiente',
  'licenceActivity.note.userMetadataRequired': 'Este informe necesita que la importación de detalles de usuario esté activada para poder emparejar las licencias con las personas que las tienen. Pida a quien instaló el producto que marque "User Entra ID extended metadata" en el instalador. Mientras tanto, la pestaña permanece visible.',
  'licenceActivity.note.privacy': 'Las personas se identifican por su dirección de inicio de sesión. No se recopilan los nombres del personal, por lo que la búsqueda y las listas de usuarios muestran la dirección de inicio de sesión. El departamento y el país proceden del directorio.',
  'licenceActivity.note.assignmentCaveat': 'La actividad anterior se atribuye a quien tiene cada licencia hoy, no a quien la tenía en ese momento. Una persona puede tener varias licencias, por lo que sumar las cifras de asignación contará a algunas personas dos veces. Las licencias asignadas no son lo mismo que el número de licencias compradas.',
  'licenceActivity.note.interpretationCaveat': 'La actividad de alguien que tiene una licencia no demuestra que esa licencia sea lo que la habilitó. Estas cifras no miden productividad, retorno de la inversión ni cumplimiento, y por sí solas no bastan para justificar quitar la licencia a nadie.',
  'licenceActivity.note.activityMethod': 'Los niveles de actividad describen en cuántas semanas del periodo alguien estuvo activo: Sin actividad = ninguna, Baja = menos de una cuarta parte, Moderada = entre una cuarta parte y menos de tres cuartas partes, Alta = tres cuartas partes o más. Una semana solo se cuenta cuando se importaron todos sus días; cuando una semana no pudo medirse completa, el nivel es «Desconocida», no cero. Copilot se mide con el informe de Copilot de 7 días de Microsoft, leído al final de cada semana de lunes a domingo, por lo que necesita fechas que vayan de un lunes a un domingo, como las de los intervalos predefinidos de 7 y 28 días. Cuando esas lecturas no cubren las fechas, 28 días que coincidan exactamente con el informe de Copilot de 28 días de Microsoft se miden con ese informe: cuenta días en lugar de semanas, por lo que sus niveles comparan los días en que se usó Copilot con los días laborables del periodo (20 de cada 28). Con otras fechas, incluidos los intervalos predefinidos de 90 y 180 días, Copilot queda como «Desconocida».',
  'licenceActivity.note.noLicences': 'Todavía no se ha importado ninguna licencia.',
  'licenceActivity.note.nobodyHoldsALicence': 'Se han importado licencias, pero actualmente nadie de esta selección tiene una.',
  'licenceActivity.note.noDisplayNames': 'Este producto no recopila los nombres del personal, por lo que las personas aparecen por su dirección de inicio de sesión. La búsqueda también comprueba su dirección de correo electrónico almacenada.',
  'licenceActivity.note.demographicsCapped': 'Los desgloses por departamento y por país solo muestran los 50 más grandes de cada uno.',
  'licenceActivity.note.usageReportsGroupFiltered': 'Esta implementación solo recopila el uso de Microsoft 365 de las personas de determinados grupos de Entra, pero su lista de licencias aún puede incluir a personas ajenas a ellos que se importaron antes de aplicar la restricción. Quien no tenga actividad registrada aparece como «Desconocida» en lugar de sin actividad, porque puede que nunca se haya medido.',
  'licenceActivity.note.rankingMethod': 'Las listas de más y menos activos ordenan a las personas por la frecuencia con la que estuvieron activas en el servicio elegido, después por su actividad media y después por cuándo estuvieron activas por última vez. En la lista de más activos aparecen primero las personas con actividad registrada en un periodo medido por completo, después las personas con actividad registrada cuyo periodo solo se midió en parte y, por último, las personas medidas durante todo el periodo sin ninguna actividad. Quien no haya podido medirse queda fuera de la lista de menos activos en lugar de darse por inactivo.',
  'licenceActivity.note.nobodyRankable': 'No se pudo clasificar a nadie para este servicio e intervalo de fechas: no hay actividad registrada ni ninguna medición completa que demuestre que no la hubo.',
  'licenceActivity.note.forService': '{service}: {message}',

  // Activity bands and coverage statuses
  'licenceActivity.band.high': 'Alta',
  'licenceActivity.band.moderate': 'Moderada',
  'licenceActivity.band.low': 'Baja',
  'licenceActivity.band.zero': 'Sin actividad',
  'licenceActivity.band.unknown': 'Desconocida',
  'licenceActivity.band.description.high': 'Activo en tres cuartas partes o más de las semanas medidas.',
  'licenceActivity.band.description.moderate': 'Activo entre una cuarta parte y menos de tres cuartas partes de las semanas medidas.',
  'licenceActivity.band.description.low': 'Activo en menos de una cuarta parte de las semanas medidas, pero activo al menos en una.',
  'licenceActivity.band.description.zero': 'Los datos de informe completos no muestran actividad en ninguna semana para este usuario y periodo. Todas las semanas se midieron por completo.',
  'licenceActivity.band.description.unknown':
    'Al menos una semana no se pudo medir por completo, por lo que no hay suficientes datos de informe para determinar la actividad de este usuario y periodo. Es posible que falten informes o filas de usuario, que la cobertura sea incompleta o que los contadores de uso no estén disponibles. Esto no es evidencia de ausencia de actividad.',
  'licenceActivity.band.copilotCoverageNote':
    'El informe oficial de uso de Copilot solo cubre a usuarios con licencia de Copilot. Estos gráficos también pueden incluir personas con otras licencias, por lo que una persona sin licencia de Copilot puede aparecer como «Desconocida» en lugar de inactiva. El nivel «Desconocida» por sí solo no indica si una persona tiene licencia de Copilot.',
  'licenceActivity.band.method':
    'Los niveles de actividad describen en cuántas semanas del periodo estuvo activa una persona: Alta = tres cuartas partes o más, Moderada = entre una cuarta parte y menos de tres cuartas partes, Baja = menos de una cuarta parte, Sin actividad = ninguna. Una semana solo cuenta cuando se importaron todos sus días; si una semana no se pudo medir por completo, el nivel es «Desconocida», no cero. Copilot se lee del informe de 7 días de Microsoft al final de cada semana de lunes a domingo, por lo que necesita fechas que vayan de un lunes a un domingo; cuando solo su informe de 28 días coincide con las fechas, el nivel de Copilot compara los días en que se usó con los días laborables del periodo (20 de cada 28).',
  'licenceActivity.status.available.label': 'Disponible',
  'licenceActivity.status.available.explanation': 'Medido durante todo el periodo.',
  'licenceActivity.status.partial.label': 'Parcial',
  'licenceActivity.status.partial.explanation': 'Parte de este periodo no se pudo medir por completo, por lo que la actividad aquí puede estar infravalorada.',
  'licenceActivity.status.missingCoverage.label': 'Falta cobertura',
  'licenceActivity.status.missingCoverage.explanation':
    'Parte del periodo elegido no tiene medición detrás, por lo que no se puede mostrar a nadie como inactivo para este servicio.',
  'licenceActivity.status.unmatchableIdentity.label': 'No se pudieron emparejar las identidades',
  'licenceActivity.status.unmatchableIdentity.explanation':
    'Microsoft ocultó las identidades en este informe, por lo que su actividad no se puede vincular a las personas que tienen la licencia.',
  'licenceActivity.status.notImported.label': 'No importado',
  'licenceActivity.status.notImported.explanation': 'Los datos de uso de este servicio nunca se han recopilado en esta implementación.',
  'licenceActivity.status.disabled.label': 'Importación desactivada',
  'licenceActivity.status.disabled.explanation': 'La recopilación de este servicio está desactivada en el instalador.',
  'licenceActivity.status.unknown.label': 'Desconocido',
  'licenceActivity.status.unknown.explanation': 'No medido para esta persona, lo que no equivale a medido como sin actividad.',

  // Source and sampling labels
  'licenceActivity.source.microsoftGraphUsageReport': 'Informes de uso de Microsoft 365',
  'licenceActivity.source.microsoftGraphCopilotUsageReport': 'Informe de uso de Microsoft 365 Copilot',
  'licenceActivity.source.copilotAudit': 'Registro de auditoría de Copilot',
  'licenceActivity.source.copilotInteractions': 'Historial de chats de Copilot',
  'licenceActivity.granularity.weeklySupportingSnapshot': 'una lectura por semana',
  'licenceActivity.granularity.singleRollingWindow': 'un único informe móvil',
  'licenceActivity.granularity.weeklySampleOfRolling7DayReport': 'un informe de 7 días leído por semana',
  'licenceActivity.granularity.eventPositiveOnly': 'solo actividad registrada',
  'licenceActivity.granularity.unknown': 'no aplicable',
  'licenceActivity.measure.m365.teams': 'mensajes y reuniones de Teams contados por Microsoft, promediados entre las lecturas',
  'licenceActivity.measure.m365.outlook': 'correos enviados y leídos contados por Microsoft, promediados entre las lecturas',
  'licenceActivity.measure.m365.files': 'archivos vistos o editados contados por Microsoft, promediados entre las lecturas',
  'licenceActivity.measure.m365.published': 'recuentos publicados por Microsoft',
  'licenceActivity.measure.copilot.microsoftReportPrompts': 'indicaciones de Copilot contadas por Microsoft, promediadas entre las lecturas',
  'licenceActivity.measure.copilot.singleRollingReport': 'indicaciones de Copilot y días de uso, de un único informe móvil',
  'licenceActivity.measure.copilot.recordedActivity': 'solo actividad de Copilot registrada',
  'licenceActivity.measure.copilot.auditActiveWeeks': 'uso de Copilot contado por semana activa',
  'licenceActivity.measure.copilot.interactionActiveWeeks': 'actividad de Copilot contada por semana activa',
  'licenceActivity.coverageMessage.m365.disabled': 'La importación del informe de uso de Microsoft 365 está desactivada, por lo que no se puede medir nada para este servicio. Eso no significa que nadie lo use.',
  'licenceActivity.coverageMessage.m365.available': 'Todos los días de todas las semanas del periodo se importaron desde los informes publicados de Microsoft. Alguien cuenta como activo en una semana si Microsoft registró actividad suya en esa semana. Como esos informes solo enumeran a las personas activas, una semana completamente medida sin nada registrado para alguien significa que no hizo nada, no que no pudiera medirse. Los recuentos publicados se promedian entre las semanas; nunca se suman ni se presentan como total diario.',
  'licenceActivity.coverageMessage.m365.partial': 'Al menos a una semana del periodo le falta un día de informes de Microsoft. Esas semanas no pueden demostrar actividad ni inactividad, por lo que los niveles de actividad permanecen como «Desconocida» y nadie se lista como menos activo para este servicio.',
  'licenceActivity.coverageMessage.m365.unsettled': 'El final del periodo seleccionado aún está dentro del plazo de consolidación de los informes. Las semanas que terminan dentro de ese plazo todavía no se utilizan, aunque hayan llegado todos sus informes diarios. Esto no indica un error de importación. Los niveles de actividad permanecen como «Desconocida» y nadie se lista como menos activo para este servicio.',
  'licenceActivity.coverageMessage.m365.partialUnsettled': 'Falta al menos un día de informes fuera del plazo de consolidación, y el final del periodo seleccionado aún está dentro de ese plazo. Las semanas incompletas o sin consolidar no permiten establecer los niveles de actividad de todo el periodo, por lo que los niveles de actividad permanecen como «Desconocida» y nadie se lista como menos activo para este servicio.',
  'licenceActivity.coverageMessage.m365.notImported': 'La recopilación está activada para este servicio, pero aún no ha llegado ningún informe.',
  'licenceActivity.coverageMessage.m365.missingCoverage': 'Ninguna semana de las fechas seleccionadas se importó por completo.',
  'licenceActivity.coverageMessage.copilotReport.available': 'El informe de Copilot de 7 días más reciente de Microsoft se leyó una vez por semana; cuando esos informes se solapan, los recuentos se promedian, nunca se suman. Las personas que Microsoft no enumeró y los informes antiguos anteriores a los contadores actuales permanecen como «Desconocida». Microsoft solo informa sobre personas que tienen una licencia de Copilot.',
  'licenceActivity.coverageMessage.copilotReport.partial': 'Al menos una semana del periodo no tiene lectura de Copilot en su fecha de finalización. Las lecturas anteriores se siguen mostrando como evidencia, pero los niveles de actividad permanecen como «Desconocida» y nadie se lista como menos activo para Copilot.',
  'licenceActivity.coverageMessage.copilotReport.partialWeekStart': 'Todas las semanas completas tienen su lectura de Copilot, pero las fechas seleccionadas empiezan a mitad de semana. Cada informe de Copilot de 7 días de Microsoft abarca una semana completa de lunes a domingo, por lo que los días anteriores al primer lunes no se pueden medir. Las lecturas se siguen mostrando como evidencia, pero los niveles de actividad permanecen como «Desconocida» y nadie se lista como menos activo para Copilot. Las fechas que empiezan en lunes se pueden medir por completo.',
  'licenceActivity.coverageMessage.copilotReport.singleWindowAvailable': 'Las fechas seleccionadas coinciden exactamente con uno de los informes móviles de Copilot de Microsoft. Ese informe cuenta los días en que se usó Copilot, no las semanas, por lo que los niveles de actividad comparan esos días con los días laborables del periodo (20 de cada 28 días; si hay más, cuentan como 20). Las personas que Microsoft no enumeró y los informes que no registran los días de uso permanecen como «Desconocida». Microsoft solo informa sobre personas que tienen una licencia de Copilot.',
  'licenceActivity.coverageMessage.copilotReport.singleWindowLonger': 'Microsoft solo publicó un informe móvil más largo dentro de las fechas seleccionadas. Se muestra aquí con las fechas que abarca realmente, pero los niveles de actividad permanecen como «Desconocida» para su intervalo personalizado.',
  'licenceActivity.coverageMessage.copilotReport.unmatchableIdentity': "El informe de uso de Copilot de Microsoft ocultó la identidad de todas las personas, por lo que su actividad no puede vincularse a quienes tienen la licencia. Para corregirlo, desactive 'Display concealed user, group and site names in all reports' en el centro de administración de Microsoft 365 (Settings > Org settings > Reports).",
  'licenceActivity.coverageMessage.copilotReport.notImported': 'El informe de uso de Copilot por persona de Microsoft nunca se ha recopilado en esta implementación.',
  'licenceActivity.coverageMessage.copilotReport.failed': 'El último intento de recopilar el informe de uso de Copilot por persona de Microsoft produjo un error, por lo que la actividad de Copilot es desconocida en lugar de cero.',
  'licenceActivity.coverageMessage.copilotReport.missingCoverage': 'Ninguno de los informes de uso de Copilot de Microsoft encaja completamente dentro de las fechas seleccionadas.',
  'licenceActivity.coverageMessage.copilotAudit.unmatchableIdentity': 'El informe de Copilot de Microsoft ocultó la identidad de todas las personas, así que se usan en su lugar los registros de auditoría de Copilot. Demuestran quién SÍ usó Copilot, pero no pueden demostrar que los demás no lo usaran.',
  'licenceActivity.coverageMessage.copilotAudit.partial': 'Los registros de auditoría de Copilot demuestran quién SÍ usó Copilot, pero nada confirma que se capturaran todos los eventos de Copilot, por lo que quien no aparece permanece como «Desconocida» en lugar de inactivo.',
  'licenceActivity.coverageMessage.copilotAudit.missingCoverage': 'Hay registros de auditoría de Copilot, pero ninguno queda dentro de las fechas seleccionadas. Eso no significa que nadie use Copilot.',
  'licenceActivity.coverageMessage.copilotInteractions.unmatchableIdentity': 'El informe de Copilot de Microsoft ocultó la identidad de todas las personas, así que se usa en su lugar el historial de chats de Copilot. Demuestra quién SÍ usó Copilot, pero no puede demostrar que los demás no lo usaran.',
  'licenceActivity.coverageMessage.copilotInteractions.partial': 'El historial de chats de Copilot demuestra quién SÍ usó Copilot, pero nada confirma que el historial esté completo para todo el mundo, por lo que quien no aparece permanece como «Desconocida» en lugar de inactivo.',
  'licenceActivity.coverageMessage.copilotInteractions.missingCoverage': 'Hay historial de chats de Copilot, pero ninguna conversación queda dentro de las fechas seleccionadas. Eso no significa que nadie use Copilot.',
  'licenceActivity.coverageMessage.copilot.notImported': 'La recopilación está activada para Copilot, pero aún no ha llegado ninguna actividad de Copilot para estas fechas.',
  'licenceActivity.coverageMessage.copilot.disabled': 'La recopilación de Copilot está desactivada en esta implementación, por lo que no se puede medir nada. Eso no significa que nadie use Copilot.',

  // ActivityCoverageHelp
  'licenceActivity.activityCoverage.summary':
    '«Desconocida» significa datos insuficientes, no ausencia de actividad. Sin actividad significa que los datos de informe completos no muestran uso.',
  'licenceActivity.activityCoverage.whyUnknown': '¿Por qué la actividad es «Desconocida»?',
  'licenceActivity.activityCoverage.recordedEventsOnly':
    'Cuando el origen contiene solo eventos registrados, no encontrar eventos no demuestra que la persona estuviera inactiva.',
  'licenceActivity.activityCoverage.showSourcesHelp':
    'En De dónde proceden estas cifras, seleccione Mostrar orígenes de datos para ver el origen, las fechas de informe y el estado de importación de cada servicio.',

  // Coverage and data sources
  'licenceActivity.coverage.title': 'De dónde proceden estas cifras',
  'licenceActivity.coverage.preparedHeld': 'Preparado {prepared} ({age}); conservado hasta {expires}',
  'licenceActivity.coverage.noSourceInfo': 'No se notificó información de origen para estas cifras.',
  'licenceActivity.coverage.mostRecentDataDaysOld': 'los datos más recientes tienen {days} días',
  'licenceActivity.coverage.coversDays': 'cubre {days} días',
  'licenceActivity.dataSource.servicesMeasuredAria': '{available} de {total} servicios medidos por completo',
  'licenceActivity.dataSource.prepared': '\u00b7 preparado {age}',
  'licenceActivity.dataSource.hide': 'Ocultar orígenes de datos',
  'licenceActivity.dataSource.show': 'Mostrar orígenes de datos',

  // Date range
  'licenceActivity.dateRange.preset.lastSettledWeek': 'Última semana asentada',
  'licenceActivity.dateRange.preset.last4FullySettledWeeks': 'Últimas 4 semanas completamente asentadas',
  'licenceActivity.dateRange.preset.last90SettledDays': 'Últimos 90 días asentados',
  'licenceActivity.dateRange.preset.last180SettledDays': 'Últimos 180 días asentados',
  'licenceActivity.dateRange.customRange': 'Intervalo personalizado',
  'licenceActivity.dateRange.daysEnding': '{days} días hasta {date}',
  'licenceActivity.dateRange.from': 'Desde',
  'licenceActivity.dateRange.startDate': 'Fecha de inicio',
  'licenceActivity.dateRange.to': 'Hasta',
  'licenceActivity.dateRange.endDate': 'Fecha de finalización',
  'licenceActivity.dateRange.error.enterBothDates': 'Especifique una fecha de inicio y una fecha de finalización.',
  'licenceActivity.dateRange.error.earliestSupportedDate': 'La fecha mínima admitida es {date}.',
  'licenceActivity.dateRange.error.startOnOrBeforeEnd': 'La fecha de inicio debe ser igual o anterior a la fecha de finalización.',
  'licenceActivity.dateRange.error.endBeforeToday':
    'La fecha de finalización debe ser anterior a hoy (los informes cubren días pasados completos).',
  'licenceActivity.dateRange.error.rangeAtLeastDays': 'El intervalo debe ser de al menos {days} días.',
  'licenceActivity.dateRange.error.rangeNoLongerThanDays': 'El intervalo no puede ser de más de {days} días.',

  // Overview headline figures
  'licenceActivity.overview.peopleWithLicence': 'Personas con licencia',
  'licenceActivity.overview.countingEachPersonOnce': 'en esta selección, contando cada persona una vez',
  'licenceActivity.overview.assignedMany': 'asignadas, cada una medida por separado',
  'licenceActivity.overview.licencesHeld': 'Licencias asignadas',
  'licenceActivity.overview.licencesNobodyHolds': 'más {count} que nadie tiene',
  'licenceActivity.overview.scoreAcrossEveryone': 'entre todas las personas con licencia',

  // Assignments and demographic breakdowns
  'licenceActivity.assignments.empty': 'No se encontraron asignaciones de licencias para esta selección.',
  'licenceActivity.assignments.showingOf': 'Mostrando {shown} de {total}.',
  'licenceActivity.assignments.filterPlaceholder': 'Filtrar por nombre o código de licencia',
  'licenceActivity.assignments.filterAria': 'Filtrar licencias',
  'licenceActivity.assignments.noMatches': 'Ninguna licencia coincide con “{filter}”.',
  'licenceActivity.demographics.description':
    'Personas con alguna licencia importada, no necesariamente una licencia para todos los servicios, por {segment}, de mayor a menor.',
  'licenceActivity.demographics.capped':
    'Se muestran solo los {count} grupos más grandes por número de personas asignadas; esta no es la lista completa.',
  'licenceActivity.demographics.unknownBucket': 'Desconocido',
  'licenceActivity.demographics.otherRow.one': '1 grupo más pequeño, combinado',
  'licenceActivity.demographics.otherRow.other': '{count} grupos más pequeños, combinados',
  'licenceActivity.demographics.otherNote':
    'Los grupos de menos de {count} personas se combinan en una sola fila para que no se pueda identificar a nadie.',

  // Lo que ve un lector sin See PII en lugar de la actividad de unas pocas personas
  'licenceActivity.withheld.cell': 'Oculto: menos de {count} personas tienen esta licencia',
  'licenceActivity.withheld.detail':
    'Menos de {count} personas tienen esta licencia, así que su uso de los servicios se oculta para proteger su privacidad.',
  'licenceActivity.withheld.revealsFewPeople.cell':
    'Oculto: junto con las demás cifras de esta tabla, revelaría la actividad de menos de {count} personas',
  'licenceActivity.withheld.revealsFewPeople.detail':
    'Suficientes personas tienen esta licencia, pero junto con las demás cifras de este informe sus cifras revelarían cuánto usan sus servicios menos de {count} personas, así que se ocultan para proteger la privacidad de esas personas.',
  'licenceActivity.withheld.other.cell': 'Oculto para proteger la privacidad de las personas que la tienen',
  'licenceActivity.withheld.other.detail':
    'El uso que hacen de sus servicios las personas con esta licencia se oculta para proteger su privacidad.',
  'licenceActivity.suppressed.title': 'Cifras ocultas',
  'licenceActivity.suppressed.body':
    'Tan pocas personas tienen una licencia en esta selección que cada cifra describiría a individuos, así que las cifras se ocultan para proteger su privacidad.',

  // Workload distributions
  'licenceActivity.distribution.activeOfMeasured': '{active} de {measured} activos ({rate})',
  'licenceActivity.distribution.aria': 'Distribución de actividad de {label}',
  'licenceActivity.distribution.noActivity': 'No hay actividad disponible para esta licencia.',
  'licenceActivity.distribution.activeCountExplanation':
    'El recuento "activo" incluye a todas las personas con cualquier actividad medida, entre las personas cuyo periodo completo se pudo medir.',
  'licenceActivity.distribution.bandTitle': '{label}: {count}. {description}',
  'licenceActivity.distribution.bandLegendLabel': '{label} {count}',

  // Users drill-down and table
  'licenceActivity.users.sort.mostActive': 'Más activos primero',
  'licenceActivity.users.sort.leastActive': 'Menos activos primero',
  'licenceActivity.users.sort.mostRecentlyActive': 'Actividad más reciente',
  'licenceActivity.users.sort.longestSinceActive': 'Más tiempo desde la actividad',
  'licenceActivity.users.sort.upnAsc': 'Dirección de inicio de sesión (A-Z)',
  'licenceActivity.users.sort.upnDesc': 'Dirección de inicio de sesión (Z-A)',
  'licenceActivity.users.topCountAria': 'Número de personas en cada lista',
  'licenceActivity.users.holdLicenceChooseService':
    '{count} personas tienen esta licencia. Elija un servicio para clasificarlas por cuánto lo usan.',
  'licenceActivity.users.holdAnyLicenceChooseService':
    '{count} personas tienen al menos una licencia. Elija un servicio para encontrar a las personas con más y menos actividad, tengan la licencia que tengan.',
  'licenceActivity.users.showTop': 'Mostrar los primeros',
  'licenceActivity.users.ofEach': 'de cada uno',
  'licenceActivity.users.refreshAria': 'Actualizar la lista',
  'licenceActivity.users.clearSearch': 'Borrar la búsqueda e intentarlo de nuevo',
  'licenceActivity.users.incompleteWarning':
    'Las personas con actividad registrada siguen apareciendo como más activas; nadie se muestra como menos activo para este servicio.',
  'licenceActivity.users.loading': 'Cargando personas...',
  'licenceActivity.users.mostActive': 'Más activos',
  'licenceActivity.users.topN': 'primeros {count}',
  'licenceActivity.users.leastActive': 'Menos activos',
  'licenceActivity.users.bottomN': 'últimos {count}',
  'licenceActivity.users.everyoneWithLicence': 'Todos con esta licencia',
  'licenceActivity.users.everyoneWithAnyLicence': 'Todas las personas con licencia',
  'licenceActivity.users.peopleCount': '{count} personas',
  'licenceActivity.users.noStaffNames':
    'Este producto no recopila los nombres del personal, por lo que las personas se muestran y se buscan por su dirección de inicio de sesión.',
  'licenceActivity.users.searchPlaceholder': 'Buscar por dirección de inicio de sesión',
  'licenceActivity.users.searchAria': 'Buscar usuarios',
  'licenceActivity.users.sortAria': 'Ordenar usuarios',
  'licenceActivity.users.showingRange': 'Mostrando {from}\u2013{to} de {total} personas',
  'licenceActivity.users.pageOf': 'Página {page} de {totalPages}',
  'licenceActivity.users.rankUnavailableIncomplete':
    'La actividad de {workload} no está medida por completo, por lo que no se puede clasificar a las personas aquí; consulte la nota anterior.',
  'licenceActivity.users.rankUnavailableEmpty': 'No se puede clasificar a nadie para este servicio.',
  'licenceActivity.users.noSearchMatches': 'Nadie coincide con la búsqueda.',
  'licenceActivity.users.nobodyToShow': 'No hay nadie que mostrar para esta selección.',
  'licenceActivity.users.couldNotLoad': 'No se pudieron cargar las personas que tienen esta licencia.',
  'licenceActivity.users.expandAria': 'Expandir',
  'licenceActivity.users.everyServiceFor': 'Todos los servicios de {user}',
  'licenceActivity.users.whereItComesFrom': 'De dónde procede',
  'licenceActivity.users.activeMeasuredExpected': 'Activo / medido (esperado)',
  'licenceActivity.users.person': 'Persona',
  'licenceActivity.users.averageActions': 'Acciones medias',
  'licenceActivity.users.activeMeasured': 'Activo / medido',
  'licenceActivity.users.showAllServicesFor': 'Mostrar todos los servicios de {user}',
  'licenceActivity.users.accountDisabled': 'Cuenta deshabilitada',
  'licenceActivity.users.samplesMeasured': '{observed} de {expected} medidos',
  'licenceActivity.users.activeObservedOfExpected': '{base} de {expected}',

  // Page
  'licenceActivity.page.title': 'Actividad de licencias',
  'licenceActivity.page.preview': 'Versión preliminar',
  'licenceActivity.page.intro':
    'Qué licencias están asignadas y cuánto usan realmente las personas que las tienen cada servicio de Microsoft 365. Compare las licencias entre sí por su puntuación de adopción y servicio a servicio, y encuentre a las personas con más y menos actividad. Los datos de informe que faltan o están incompletos se muestran como "Desconocido", no como prueba de ausencia de actividad.',
  'licenceActivity.page.previewNote':
    'Este informe está en versión preliminar. Las cifras se conservan hasta 5 minutos antes de volver a calcularse, por lo que una importación muy reciente puede no aparecer inmediatamente y la primera vista de un intervalo de fechas nuevo tarda más. Nada de esto es un juicio sobre la productividad de nadie ni una recomendación para quitar una licencia: solo es evidencia de actividad.',
  'licenceActivity.page.checkingAvailability': 'Comprobando disponibilidad...',
  'licenceActivity.page.availabilityFailed': 'No se pudo comprobar la disponibilidad de la actividad de licencias.',
  'licenceActivity.page.reload': 'Volver a cargar',
  'licenceActivity.page.notAvailable': 'Los informes de actividad de licencias no están disponibles en esta implementación.',
  'licenceActivity.page.reportingWindow': 'Ventana de informe',
  'licenceActivity.page.filterByDepartment': 'Filtrar por departamento',
  'licenceActivity.page.allDepartments': 'Todos los departamentos',
  'licenceActivity.page.recentOptionsHidden': 'Mostrando hasta {count} opciones recientes; algunas pueden estar ocultas.',
  'licenceActivity.page.filterByCountry': 'Filtrar por país',
  'licenceActivity.page.allCountries': 'Todos los países',
  'licenceActivity.page.demographicFilterNeedsSeePii':
    'Para filtrar por departamento o país se necesita el rol de aplicación {role}, porque un filtro puede reducir las cifras a una sola persona.',
  'licenceActivity.page.exportSummaryAndPeopleTooltip':
    'Una copia de Excel del resumen más las personas exactas que aparecen actualmente en la pestaña Personas. Se genera a partir de las cifras ya visibles en pantalla, por lo que coincide con lo que puede ver.',
  'licenceActivity.page.exportSummaryTooltip':
    'Una copia de Excel del resumen de licencias y servicios (solo totales). Se genera a partir de las cifras ya visibles en pantalla.',
  'licenceActivity.page.exportUnavailableTooltip': 'Disponible cuando se haya cargado el informe.',
  'licenceActivity.page.exporting': 'Exportando...',
  'licenceActivity.page.exportToExcel': 'Exportar a Excel',
  'licenceActivity.page.exportFailed': 'No se pudo exportar el libro.',
  'licenceActivity.page.tryAgain': 'Intentarlo de nuevo',
  'licenceActivity.page.loading': 'Cargando actividad de licencias...',
  'licenceActivity.page.overviewFailed': 'No se pudo cargar la información general de actividad de licencias.',
  'licenceActivity.page.tabLicences': 'Licencias',
  'licenceActivity.page.tabByDemographic': 'Por departamento y país',
  'licenceActivity.page.tabPeople': 'Personas',
  'licenceActivity.page.activityByService': 'Actividad por servicio',
  'licenceActivity.page.activityByServiceSubtitle':
    'Cada servicio de Microsoft 365 por separado, comparado con todas las personas con licencia o con otra licencia',
  'licenceActivity.page.activityByDemographic': 'Actividad por departamento y país',
  'licenceActivity.page.activityByDemographicSubtitle':
    'Dónde están las licencias en la organización y cuánto se están usando',
  'licenceActivity.page.demographicCapped':
    'Las listas de departamentos y países están limitadas, por lo que puede que no los muestren todos.',
  'licenceActivity.page.byDepartment': 'Por departamento',
  'licenceActivity.page.byCountry': 'Por país',
  'licenceActivity.page.noDemographicBreakdown':
    'No hay desglose por departamento o país disponible para esta selección.',
  'licenceActivity.page.peopleTitle': 'Personas con más y menos actividad',
  'licenceActivity.page.peopleSubtitle':
    'Quién usa y quién no usa sus licencias, entre todas las personas con licencia o para una sola licencia',

  // Ámbito de licencia: todas las personas con licencia o una sola licencia
  'licenceActivity.scope.allLicensedUsers': 'Todas las personas con licencia',
  'licenceActivity.scope.allLicensedUsersCaption': 'Cada persona se cuenta una vez, tenga las licencias que tenga',
  'licenceActivity.scope.optionWithCount': '{name} ({count})',

  // Tabla comparativa de licencias y puntuación de adopción
  'licenceActivity.compare.title': 'Comparar licencias',
  'licenceActivity.compare.description':
    'Ordene por cualquier columna para encontrar las licencias cuyos titulares más y menos usan cada servicio. Seleccione una licencia para ver sus servicios debajo.',
  'licenceActivity.compare.sortBy': 'Ordenar por {column}',
  'licenceActivity.compare.hideEmpty': 'Ocultar las licencias que nadie tiene ({count})',
  'licenceActivity.compare.rateTitle': 'El {rate} de los titulares medidos en {service} tuvo actividad',
  'licenceActivity.compare.adoptionScore': 'Puntuación de adopción',
  'licenceActivity.compare.adoptionScoreWhat':
    'Cuánto usan sus servicios de Microsoft 365 las personas que tienen una licencia, de 0 a 100, para poder comparar entre sí licencias de tamaños muy distintos.',
  'licenceActivity.compare.adoptionScoreHow':
    'La proporción media de semanas medidas en las que los titulares tuvieron actividad, en todos los servicios que se pudieron medir para ellos, con el mismo peso para cada servicio. 100 significa que todos los titulares usaron todos los servicios medidos todas las semanas del periodo; 0 significa que no hay ninguna actividad registrada. Un servicio que no se pudo medir para alguien se deja fuera de su puntuación en lugar de contarse como no usado. Mide el uso, no el valor ni la productividad.',
  'licenceActivity.compare.adoptionScoreFormula':
    'Puntuación de adopción = 100 \u00d7 media de (semanas con actividad \u00f7 semanas medidas)\n(para todos los titulares y todos los servicios que se pudieron medir, contando cada servicio una vez)',
  'licenceActivity.compare.scoreAria': 'Puntuación de adopción de {score} sobre 100',
  'licenceActivity.compare.scoreWithBaselineAria':
    'Puntuación de adopción de {score} sobre 100; todas las personas con licencia obtienen {baseline}',
  'licenceActivity.compare.compareWith': 'Comparar con',
  'licenceActivity.compare.comparisonBarAria': 'Distribución de la actividad de {label} para {comparison}',
  'licenceActivity.compare.comparisonRate': '{comparison}: {rate} con actividad',
  'licenceActivity.compare.comparisonNotMeasured': '{comparison}: no medido',
  'licenceActivity.compare.points': '{points} p. p.',
  'licenceActivity.compare.rank': 'Puesto {rank} de {of} licencias en {service}',

  // Detalle de la licencia seleccionada (o de todas las personas)
  'licenceActivity.detail.showPeople': 'Ver quién la tiene',
  'licenceActivity.detail.showChampions': 'Ver las personas con más actividad',
  'licenceActivity.detail.holdThisLicence': 'tienen esta licencia',
  'licenceActivity.detail.holdAnyLicence': 'tienen al menos una licencia',
  'licenceActivity.detail.scoreAgainstEveryone': 'Todas las personas con licencia: {score}',
  'licenceActivity.detail.scoreOutOf100': 'sobre 100',
  'licenceActivity.detail.scoreRank': 'puesto {rank} de {of} licencias',
  'licenceActivity.detail.servicesFor': 'Cada servicio para {name}',
};

export default licenceActivity;
