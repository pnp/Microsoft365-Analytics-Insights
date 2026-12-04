import type { agentCosts as en } from '../en/agentCosts';

/**
 * Spanish (es-ES) text for the Agent costs page.
 *
 * Typed against the English module, so a key added there without a translation here fails the
 * build rather than reaching a customer as English text inside a Spanish page.
 */
const agentCosts: Record<keyof typeof en, string> = {
  // Estados y unidades compartidos
  'agentCosts.state.notReported': 'No informado',
  'agentCosts.state.loadFailed': 'No se han podido cargar estas cifras, así que no se muestra ninguna. Actualice para volver a intentarlo.',
  'agentCosts.unit.credits': 'créditos',
  'agentCosts.state.withheld': 'Oculto',

  // El umbral de privacidad para quien no tiene See PII (#844)
  'agentCosts.floor.note':
    'Su acceso no incluye el permiso See PII, así que las cifras de Copilot Studio de esta página excluyen cada línea facturada en la que Microsoft informó de menos de {count} personas: una cifra sobre tan pocas personas podría identificar a alguien. Solo las líneas importadas antes de los informes de uso de Copilot Credits de Microsoft indican un número de personas. En un mes que tenga una línea así, también se excluyen las líneas sin número de personas, para que no pueda deducirse del total mensual del inquilino. Todas las demás líneas se muestran, incluidas las de los informes de uso. Las tarjetas de capacidad siguen mostrando el consumo de todo el inquilino.',
  'agentCosts.floor.allWithheld':
    'Oculto. Cada línea facturada de esta selección es una línea en la que Microsoft informó de menos de {count} personas, o una línea sin número de personas en un mes que tiene una línea así, así que sus cifras podrían identificar a alguien. Solo se muestran a quienes tienen el permiso See PII.',

  // Valores de arnés
  'agentCosts.harness.standardOrCopilotChat': 'Estándar / Copilot Chat',
  'agentCosts.harness.unrecognisedFeature': 'Característica no reconocida',
  'agentCosts.harness.noFeatureReported': 'No se informó ninguna característica',

  // Dimensiones
  'agentCosts.dimension.credit.agent.label': 'Agente',
  'agentCosts.dimension.credit.agent.hint': 'Agente al que se facturaron los créditos.',
  'agentCosts.dimension.credit.environment.label': 'Entorno',
  'agentCosts.dimension.credit.environment.hint': 'Entorno de Power Platform donde reside el agente.',
  'agentCosts.dimension.credit.harness.label': 'Arnés',
  'agentCosts.dimension.credit.harness.hint': 'Standard / Copilot Chat o GitHub Copilot. Se deduce de la característica de facturación, porque Microsoft no lo informa directamente.',
  'agentCosts.dimension.credit.feature.label': 'Característica de facturación',
  'agentCosts.dimension.credit.feature.hint': 'Qué se cobró: una respuesta generativa, fundamentación con grafo del inquilino o una acción de agente.',
  'agentCosts.dimension.azure.meter': 'Medidor',
  'agentCosts.dimension.azure.service': 'Servicio',
  'agentCosts.dimension.azure.category': 'Categoría de medidor',
  'agentCosts.dimension.azure.resource': 'Recurso',
  'agentCosts.dimension.azure.resourceGroup': 'Grupo de recursos',
  'agentCosts.dimension.azure.subscription': 'Suscripción',
  'agentCosts.dimension.azure.tag': 'Valor de etiqueta',

  // Marco de la página
  'agentCosts.title': 'Costes de agentes',
  'agentCosts.intro': 'Lo que Microsoft cobró por los agentes de Copilot Studio, desglosado hasta donde permiten los datos de facturación: por agente, entorno, arnés y característica de facturación, además del gasto de Azure de las suscripciones que se importan. Los desgloses solo aparecen cuando Microsoft informa realmente de la dimensión correspondiente.',
  'agentCosts.loading': 'Cargando costes de agentes...',
  'agentCosts.window.ariaLabel': 'Periodo de informe',
  'agentCosts.window.last7Days': 'Últimos 7 días',
  'agentCosts.window.last30Days': 'Últimos 30 días',
  'agentCosts.window.last60Days': 'Últimos 60 días',
  'agentCosts.window.last90Days': 'Últimos 90 días',
  'agentCosts.window.last180Days': 'Últimos 180 días',

  // Errores y avisos
  'agentCosts.error.summary': 'No se han podido cargar las cifras de coste de agentes.',
  'agentCosts.error.breakdown': 'No se ha podido cargar el desglose de créditos. Cambie el periodo o actualice.',
  'agentCosts.error.detail': 'No se han podido cargar las líneas facturadas. Cambie el periodo o actualice.',
  'agentCosts.error.azure': 'No se ha podido cargar el desglose de costes de Azure. Cambie el periodo o actualice.',
  'agentCosts.error.export': 'No se han podido exportar las líneas facturadas.',
  'agentCosts.notice.exportedTruncated': 'Se han exportado las primeras {rows} de {totalRows} líneas facturadas. Acote los filtros o reduzca el periodo para exportar el resto.',
  'agentCosts.notice.exportedRows': 'Se han exportado {rows} línea(s) facturada(s).',
  'agentCosts.warning.copilotStudioImportFailing': 'La importación de créditos de Copilot Studio está fallando.',
  'agentCosts.warning.azureCostImportFailing': 'La importación de costes de Azure está fallando.',
  'agentCosts.import.reconnectNeeded': 'El administrador de facturación tiene que volver a conectar: Microsoft ya no acepta el inicio de sesión de la cuenta. En Administración > Conexión de facturación de Copilot Studio, compruebe que la cuenta no está deshabilitada ni bloqueada, tampoco por el acceso condicional; después, vuelva a conectar. Los costes de Azure y las cifras de capacidad no se ven afectados.',
  'agentCosts.import.adminRoleRequired': 'Microsoft rechazó el informe de uso de Copilot Credits (HTTP 403): el administrador de facturación conectado debe ser administrador global, administrador de Power Platform o administrador de Dynamics 365. Asigne a la cuenta uno de esos roles o vuelva a conectar en Administración > Conexión de facturación de Copilot Studio con una cuenta que lo tenga. La capacidad de Copilot Credits y los costes de Azure no se ven afectados.',
  'agentCosts.import.reportsBusy': 'La protección del servicio de Microsoft rechazó la solicitud de un informe de uso de Copilot Credits (HTTP 429), así que no se inició ningún informe. La importación espera al menos el tiempo que indicó Microsoft antes de solicitar otro; no hay que hacer nada.',
  'agentCosts.import.reportsUnavailable': 'Microsoft indica que los informes de uso de Copilot Credits no están disponibles para este inquilino (HTTP 404), así que no se pudo importar el uso de Copilot Studio. La API de informes está en versión preliminar y no se ofrece en las nubes soberanas. La importación se volverá a intentar en la próxima ejecución programada.',
  'agentCosts.import.routeRefused':
    'Microsoft rechazó las rutas de uso de Copilot Studio que leían las versiones anteriores de este producto (HTTP 403). Microsoft ha marcado estas rutas como obsoletas y, donde se probaron, rechazaron todas las identidades que se intentaron, incluidas cuentas con el rol de administrador de Power Platform y la propia CLI de Azure de Microsoft; otros clientes informan del mismo rechazo en una ruta relacionada. Añadir roles o volver a conectar no las recupera. Esta versión lee en su lugar los informes de uso de Copilot Credits de Microsoft, y la próxima importación sustituirá este mensaje. La capacidad de Copilot Credits y los costes de Azure no se ven afectados.',
  'agentCosts.import.tokenUnavailable': 'El inicio de sesión de Microsoft no estaba disponible temporalmente, así que no se pudo leer el uso de Copilot Studio. Se volverá a intentar en la próxima ejecución programada; la conexión se conserva.',
  'agentCosts.import.connectionRequired': 'El uso de Copilot Studio no se está importando porque no hay ningún administrador de facturación conectado. Conecte uno en Administración > Conexión de facturación de Copilot Studio. Las cifras de capacidad no se ven afectadas.',


  // Server-authored availability messages
  'agentCosts.availability.message.noImports': 'Ninguna importación de costes de agente está activada. Pida a quien instaló el producto que marque "Copilot Studio credits" y/o "Azure costs" en el instalador.',
  'agentCosts.availability.message.copilotImportFailing': 'La importación de créditos de Copilot Studio está activada, pero produce errores. Si el error indica que se denegó el acceso, vuelva a conectar al administrador en Administración > Conexión de facturación de Copilot Studio. El error fue: {error}',
  'agentCosts.availability.message.copilotNoUsage': 'La importación de créditos de Copilot Studio se ejecutó correctamente, pero no encontró uso facturado de agentes. Es el resultado esperado para un inquilino sin agentes de Copilot Studio, o sin agentes que hayan consumido créditos todavía.',
  'agentCosts.availability.message.copilotNotStoredYet': 'La importación de créditos de Copilot Studio está activada, pero aún no ha almacenado nada. Se ejecuta una vez al día, así que espere un ciclo antes de esperar cifras.',
  'agentCosts.availability.message.azureImportFailing': 'La importación de costes de Azure está activada, pero produce errores: {error}',
  'agentCosts.availability.message.azureNoSpend': 'La importación de costes de Azure se ejecutó correctamente, pero la consulta no encontró gasto. Compare el filtro de medidor con una exportación de costes del mismo ámbito: un filtro que no coincide con nada tiene exactamente el mismo aspecto que no tener gasto.',
  'agentCosts.availability.message.azureNotStoredYet': 'La importación de costes de Azure está activada, pero aún no ha almacenado nada. Compruebe que se ha establecido un ámbito y espere un ciclo antes de esperar cifras.',
  'agentCosts.availability.message.capacityNotUpdating': 'La instantánea de capacidad de Copilot Credits no se está actualizando: {error} Cualquier cifra de capacidad restante mostrada puede estar obsoleta.',
  'agentCosts.availability.message.perAgentFromUsageReport': 'Las cifras por agente de Copilot Studio proceden de los informes de uso de Copilot Credits de Microsoft (una API en versión preliminar), los mismos datos que muestra el Centro de administración de Power Platform. Cada importación actualiza las últimas cuatro semanas con las cifras más recientes de Microsoft (un día del que Microsoft no informa nada conserva lo almacenado), así que los días recientes aún pueden cambiar y el total del mes hasta la fecha de la tarjeta de capacidad puede diferir ligeramente. Los informes no desglosan por persona, así que nada de esta página es por persona.',
  'agentCosts.availability.message.connectionRequired': 'El uso de Copilot Studio no se está importando porque no hay ningún administrador de facturación conectado. Microsoft solo permite leerlo a un administrador que haya iniciado sesión. Conecte uno en Administración > Conexión de facturación de Copilot Studio. Las cifras de capacidad no se ven afectadas.',
  'agentCosts.availability.message.azureNoPeople': 'Los costes de Azure no se pueden atribuir a personas individuales. Azure factura por recurso y ningún informe de facturación de Azure, incluida la exportación completa de costes, registra quién causó un cargo.',
  'agentCosts.availability.message.azureEstimates': 'Los costes de Azure son estimaciones hasta que Microsoft cierra el periodo de facturación, lo que puede tardar unos días después del fin de mes. Las cifras marcadas como estimaciones todavía pueden cambiar.',

  // Resumen de gasto
  'agentCosts.spend.title': 'Gasto en el periodo seleccionado',
  'agentCosts.spend.importedUtc': 'Importado el {when} UTC',
  'agentCosts.kpi.creditsBilled': 'Copilot Credits facturados',
  'agentCosts.kpi.creditsBilled.hint': 'Uso facturable, pagado con créditos prepagados o mediante pago por uso; no es el total de cargos de Azure',
  'agentCosts.kpi.creditsNotCharged': 'Créditos no cobrados',
  'agentCosts.kpi.creditsNotCharged.hint': 'Usados, pero cubiertos por una asignación',
  'agentCosts.kpi.agentsWithSpend': 'Agentes con gasto',
  'agentCosts.kpi.environments': 'Entornos',
  'agentCosts.kpi.unclassifiedHarness': 'Arnés sin clasificar',
  'agentCosts.kpi.unclassifiedHarness.hint': 'Microsoft informó de una característica que no reconocemos',
  'agentCosts.capacity.availableNow': 'Créditos disponibles ahora',
  'agentCosts.capacity.prepaidUsed': 'Copilot Credits prepagados usados',
  'agentCosts.capacity.usedOfEntitled': '{consumed} de {entitled} usados',
  'agentCosts.capacity.status': 'Estado de capacidad',
  'agentCosts.capacity.status.monthToDate': 'Mes hasta la fecha',
  'agentCosts.capacity.status.withinCapacity': 'Dentro de la capacidad',
  'agentCosts.capacity.status.overage': 'Exceso',
  'agentCosts.capacity.status.coveredOverage': 'Exceso cubierto',
  'agentCosts.capacity.consumptionType.monthToDate': 'Mes hasta la fecha',
  'agentCosts.capacity.asAt': 'A fecha de {day}',
  'agentCosts.capacity.payAsYouGo': 'Créditos de pago por uso',
  'agentCosts.capacity.payAsYouGo.hint': 'Facturados además de la capacidad comprada previamente',
  'agentCosts.import.overlappingAzureScopes': 'No se han importado los costes de Azure porque los ámbitos de AzureCostScopes se solapan o no se puede demostrar que sean independientes. Configure suscripciones o grupos de recursos sin solapamientos, o un único ámbito de facturación o grupo de administración. No se ha modificado ningún dato de facturación.',
  'agentCosts.azureSpend.scopesWithheld': 'Los costes de Azure se ocultan porque los ámbitos de facturación podrían solaparse. Un administrador debe revisar AzureCostScopes y el historial de facturación almacenado. No se ha eliminado ningún dato de facturación. Las cifras de Copilot Studio no se ven afectadas.',
  'agentCosts.azureSpend.title': 'Gasto de Azure',
  'agentCosts.azureSpend.dimension.ariaLabel': 'Desglosar el gasto de Azure por',
  'agentCosts.azureSpend.meteredUnitsBilled': '{quantity} unidades medidas facturadas',
  'agentCosts.azureSpend.includesEstimates': 'Incluye estimaciones que aún pueden cambiar',

  // Tendencia
  'agentCosts.trend.title': 'Créditos por día',
  'agentCosts.trend.empty': 'No hay consumo de créditos en este periodo.',
  'agentCosts.trend.barTitle': '{day}: {credits} créditos',
  'agentCosts.trend.caption': '{from} a {to}, pico de {peak} créditos en un día',
  'agentCosts.trend.smallDaysLeftOut':
    'No se muestran los días en los que se excluyeron todas las líneas facturadas: las líneas en las que Microsoft informó de menos de {count} personas y las líneas sin número de personas del mismo mes.',

  // Filtros
  'agentCosts.filters.title': 'Acotar las cifras por agente',
  'agentCosts.filter.agent': 'Agente',
  'agentCosts.filter.agent.all': 'Todos los agentes',
  'agentCosts.filter.environment': 'Entorno',
  'agentCosts.filter.environment.all': 'Todos los entornos',
  'agentCosts.filter.harness': 'Arnés',
  'agentCosts.filter.harness.all': 'Todos los arneses',
  'agentCosts.filter.billingFeature': 'Característica de facturación',
  'agentCosts.filter.billingFeature.all': 'Todas las características',
  'agentCosts.filter.searchAgentName': 'Buscar nombre de agente',
  'agentCosts.filter.searchAgentName.placeholder': 'Nombre o identificador de agente',

  // Desglose de créditos
  'agentCosts.breakdown.title': 'Dónde se consumieron los créditos',
  'agentCosts.breakdown.hiddenRows': 'Se muestran los {count} principales del gasto de este periodo. Los porcentajes son sobre el total de {credits} créditos, por lo que no sumarán el 100 %.',
  'agentCosts.breakdown.withheldRow.one':
    'Uno más, con todas sus líneas facturadas excluidas (menos de {min} personas, o sin número de personas en un mes con una línea así)',
  'agentCosts.breakdown.withheldRow.other':
    '{count} más, cada uno con todas sus líneas facturadas excluidas (menos de {min} personas, o sin número de personas en un mes con una línea así)',

  // Detalle de líneas facturadas
  'agentCosts.detail.title': 'Cada línea facturada',
  'agentCosts.detail.description': 'Una fila por día, agente y dimensión de facturación: la vista más detallada que permiten los datos de facturación de Microsoft. Haga clic en un encabezado de columna para ordenar.',
  'agentCosts.detail.exportPage': 'Exportar esta página',
  'agentCosts.detail.exporting': 'Exportando...',
  'agentCosts.detail.exportAllRows': 'Exportar las {rows} filas',
  'agentCosts.detail.empty': 'No hay líneas facturadas que coincidan con los filtros actuales.',
  'agentCosts.detail.smallLinesLeftOut':
    'Las líneas facturadas en las que Microsoft informó de menos de {count} personas, y las líneas sin número de personas del mismo mes, no se muestran, no se cuentan y no se exportan.',
  'agentCosts.export.pageFilename': 'creditos-agentes-{from}-a-{to}-pagina{page}.csv',
  'agentCosts.export.filteredFilename': 'creditos-agentes-{from}-a-{to}-filtrado.csv',

  // Tablas y paginación
  'agentCosts.table.value': 'Valor',
  'agentCosts.table.creditsBilled': 'Créditos facturados',
  'agentCosts.table.share': 'Porcentaje',
  'agentCosts.table.notCharged': 'No cobrado',
  'agentCosts.table.daysWithUsage': 'Días con uso',
  'agentCosts.table.daysWithUsageWhat': 'Número de días en los que Microsoft informó de algún uso de créditos de Copilot Studio, incluidos los días en los que no se facturó nada.',
  'agentCosts.table.day': 'Día',
  'agentCosts.table.agent': 'Agente',
  'agentCosts.table.environment': 'Entorno',
  'agentCosts.table.harness': 'Arnés',
  'agentCosts.table.billingFeature': 'Característica de facturación',
  'agentCosts.table.credits': 'Créditos',
  'agentCosts.table.cost': 'Coste',
  'agentCosts.table.quantity': 'Cantidad',
  'agentCosts.table.final': '¿Final?',
  'agentCosts.pager.previous': 'Anterior',
  'agentCosts.pager.next': 'Siguiente',
  'agentCosts.pager.pageOfBilledLines': 'Página {page} de {totalPages} · {rows} líneas facturadas',

  // Gasto de Azure
  'agentCosts.azureSpend.description': 'Costes diarios de Microsoft Cost Management para los ámbitos que esta implementación está configurada para leer. Aquí solo se aplica el intervalo de fechas; los filtros de Copilot anteriores no. Azure factura por recurso, por lo que estas cifras no pueden atribuirse a personas concretas.',
  'agentCosts.azureSpend.empty.noCosts': 'No hay costes de Azure almacenados para este periodo.',
  'agentCosts.azureSpend.empty.importOff': 'La importación de costes de Azure está desactivada.',
  'agentCosts.azureSpend.estimate': 'Estimación: aún puede cambiar',
  'agentCosts.azureSpend.final': 'Final: periodo de facturación cerrado',
};

export default agentCosts;
