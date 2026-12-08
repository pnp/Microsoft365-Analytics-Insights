import type { agentProfile as en } from '../en/agentProfile';

/**
 * Spanish (es-ES) text for the Agent profile page.
 *
 * Typed against the English module, so a key added there without a translation here fails the
 * build rather than reaching a customer as English text inside a Spanish page.
 */
const agentProfile: Record<keyof typeof en, string> = {
  'agentProfile.title': 'Perfil del agente',
  'agentProfile.intro':
    'Cómo se usó un agente y qué se facturó por él en el periodo que elija. El agente se identifica por su identificador, no por su nombre, así que un agente al que se cambia el nombre conserva su historial.',
  'agentProfile.period': 'Del {from} al {to} (UTC)',

  'agentProfile.window.ariaLabel': 'Periodo',
  'agentProfile.window.last7Days': 'Últimos 7 días',
  'agentProfile.window.last28Days': 'Últimos 28 días',
  'agentProfile.window.last90Days': 'Últimos 90 días',
  'agentProfile.window.last180Days': 'Últimos 180 días',

  // Lo que dicen las filas guardadas sobre el agente
  'agentProfile.identity.origin': 'Origen',
  'agentProfile.identity.kind': 'Tipo',
  'agentProfile.identity.agentId': 'Identificador del agente',
  'agentProfile.identity.otherNames': 'También registrado como',
  'agentProfile.identity.otherNames.what':
    'Importaciones anteriores guardaron este agente con otros nombres. Comparten su identificador, así que todas las cifras de esta página los incluyen.',

  // Abierto sin nombrar ningún agente
  'agentProfile.noAgent.title': 'No se ha elegido ningún agente',
  'agentProfile.noAgent.body':
    'Un perfil describe un solo agente. Abra uno desde el inventario de agentes de la página {adoption} o desde el desglose por agente de la página {costs}.',

  // Uso
  'agentProfile.usage.title': 'Uso',
  'agentProfile.usage.loading': 'Cargando cómo se usó el agente…',
  'agentProfile.usage.notFound':
    'Ningún registro de interacción de Copilot nombra un agente con este identificador, así que no hay uso que mostrar. La facturación puede llevar un identificador que los registros de interacción no llevan: los créditos de Copilot Studio facturados con este identificador se muestran más abajo.',
  'agentProfile.usage.withheld':
    'Menos de {count} personas usaron este agente en este periodo, o no se pudo asociar ninguna a sus turnos, así que su uso se oculta en lugar de mostrarse: unas cifras de tan pocas personas podrían identificar a alguien. Solo se muestran a quienes tienen el permiso See PII.',
  'agentProfile.usage.none': 'No se importó ningún turno contabilizado de este periodo.',
  'agentProfile.usage.noneScoped': 'No se importó ningún turno contabilizado de este periodo de las personas que selecciona el filtro global.',

  'agentProfile.kpi.turns': 'Turnos contabilizados',
  'agentProfile.kpi.turns.what':
    'Cuántas veces se usó este agente en el periodo. Una petición y la respuesta del agente son un turno.',
  'agentProfile.kpi.turns.how':
    'Registros de interacción de Copilot que nombran este agente, contados como los cuentan todos los informes de agentes: un turno registrado dos veces cuenta una sola vez, y las pruebas de un creador en el panel de pruebas de Copilot Studio no cuentan. El inventario de agentes de Adopción de Copilot cuenta sus Interacciones con las mismas reglas, sobre el periodo del propio inventario. Se incluyen los turnos que no se han podido asociar a ninguna persona.',
  'agentProfile.kpi.people': 'Personas',
  'agentProfile.kpi.people.what': 'Las distintas personas con al menos un turno contabilizado con este agente en el periodo.',
  'agentProfile.kpi.people.how':
    'Cada persona cuenta una vez, tenga los turnos que tenga. Los turnos que no se han podido asociar a ninguna persona cuentan en los turnos, pero no aquí.',
  'agentProfile.kpi.activeDays': 'Días activos',
  'agentProfile.kpi.activeDays.hint': 'de {days} días del periodo',
  'agentProfile.kpi.activeDays.what': 'Las fechas del periodo en las que alguien usó el agente.',
  'agentProfile.kpi.activeDays.how': 'Una fecha cuenta una vez, aunque varias personas usaran el agente ese día. Las fechas están en UTC.',
  'agentProfile.kpi.lastUsed': 'Último uso',
  'agentProfile.kpi.lastUsed.hint': 'Primer uso en el periodo: {date}',
  'agentProfile.kpi.lastUsed.hintWithheld': 'Primer uso en el periodo: oculto',
  'agentProfile.kpi.lastUsed.withheld': 'Oculto',
  'agentProfile.kpi.lastUsed.what': 'La última fecha del periodo en la que alguien usó el agente.',
  'agentProfile.kpi.lastUsed.how':
    'Solo se lee el periodo, así que la primera fecha que se muestra es la primera del periodo, no la primera de todas. Para un lector sin el permiso See PII, una fecha de una semana en la que todos los días en que se usó el agente tuvieron demasiado pocas personas también se oculta aquí; el gráfico muestra en gris los días de esa semana dentro del periodo.',

  'agentProfile.trend.title': 'Turnos contabilizados por día',
  'agentProfile.trend.bar': '{day}: turnos contabilizados: {turns}; personas: {users}',
  'agentProfile.trend.barTurnsOnly': '{day}: turnos contabilizados: {turns}',
  'agentProfile.trend.barWithheld': '{day}: oculto',
  'agentProfile.trend.barNone': '{day}: no se importó ningún turno contabilizado',
  'agentProfile.trend.caption.one': 'Del {from} al {to}. El día de más uso tuvo {peak} turno contabilizado.',
  'agentProfile.trend.caption.other': 'Del {from} al {to}. El día de más uso tuvo {peak} turnos contabilizados.',
  'agentProfile.trend.captionShown.one': 'Del {from} al {to}. El día de más uso de los mostrados tuvo {peak} turno contabilizado.',
  'agentProfile.trend.captionShown.other': 'Del {from} al {to}. El día de más uso de los mostrados tuvo {peak} turnos contabilizados.',
  'agentProfile.trend.withheldNote':
    'Los días en gris están ocultos: menos de {count} personas usaron el agente en ellos, o no se pudo asociar ninguna a sus turnos, o protegen un día así, que el total del periodo, o el de su semana en el informe Agentes de Copilot, menos los días mostrados permitiría deducir. Cuando todos los días de una semana en que se usó el agente tuvieron demasiado pocas personas, toda la semana aparece en gris, incluidos los días sin uso, para que el gráfico no muestre de qué días de esa semana sale su total en el informe Agentes de Copilot.',

  // Departamentos
  'agentProfile.departments.title': 'Departamentos principales',
  'agentProfile.departments.intro':
    'Los departamentos de las personas que usaron el agente, primero los que tienen más personas. Cada persona cuenta en un solo departamento.',
  'agentProfile.departments.col.department': 'Departamento',
  'agentProfile.departments.col.people': 'Personas',
  'agentProfile.departments.col.turns': 'Turnos contabilizados',
  'agentProfile.departments.more': 'Solo se muestran los {count} departamentos con más personas.',
  'agentProfile.departments.turnsWithheld':
    'Los turnos contabilizados por departamento solo se muestran a quienes tienen el permiso See PII: junto a los turnos por día, permitirían deducir los turnos de un día oculto por tener muy pocas personas.',
  'agentProfile.departments.floor':
    'Se omiten los departamentos de menos de {count} personas y también el departamento más pequeño de los mostrados, para que ningún departamento omitido pueda deducirse de los totales. El departamento más pequeño también se omite cuando hay turnos que no se han podido asociar a ninguna persona.',
  'agentProfile.departments.empty': 'Ningún departamento tiene suficientes personas para mostrarlo sin identificar a alguien.',

  // Personas
  'agentProfile.people.title': 'Personas principales',
  'agentProfile.people.intro':
    'Las personas que más usaron el agente en el periodo, por turnos contabilizados. No se muestra ningún coste por persona: Microsoft no factura un agente por persona.',
  'agentProfile.people.loading': 'Cargando las personas que usaron el agente…',
  'agentProfile.people.col.person': 'Persona',
  'agentProfile.people.col.department': 'Departamento',
  'agentProfile.people.col.jobTitle': 'Puesto',
  'agentProfile.people.col.turns': 'Turnos contabilizados',
  'agentProfile.people.col.activeDays': 'Días activos',
  'agentProfile.people.col.lastUsed': 'Último uso',
  'agentProfile.people.more': 'Solo se muestran las {count} personas con más turnos contabilizados.',
  'agentProfile.people.empty':
    'No hay nadie que mostrar: ningún turno contabilizado con este agente en este periodo se ha asociado a una persona.',

  // Costes
  'agentProfile.costs.title': 'Lo que se facturó por este agente',
  'agentProfile.costs.intro':
    'Solo los costes que una fuente de facturación atribuye a este agente por su identificador. Los costes abarcan toda la organización, porque pertenecen al agente y no a las personas.',
  'agentProfile.costs.loading': 'Cargando los costes del agente…',
  'agentProfile.costs.neverPerPerson':
    'Los costes nunca se reparten entre las personas que usaron el agente: Microsoft no factura un agente por persona, y un reparto a partes iguales sería una suposición.',

  'agentProfile.costs.studio.title': 'Créditos de Copilot Studio',
  'agentProfile.costs.studio.matched':
    'De las líneas de facturación de Copilot Studio importadas cuyo identificador de agente es el de este agente. Se asocian por identificador, nunca por nombre.',
  'agentProfile.costs.studio.noMatchingLines':
    'Ninguna línea de facturación de Copilot Studio de este periodo lleva el identificador de este agente. Eso no significa que no costara nada: el uso cubierto por las licencias de Microsoft 365 Copilot no se factura por agente, y las líneas de facturación de un agente pueden llevar un identificador distinto del de sus registros de interacción.',
  'agentProfile.costs.studio.notImported':
    'No se ha importado ninguna facturación de Copilot Studio de este periodo, así que no hay nada con lo que asociar este agente. Un administrador configura la importación en la página {page}.',
  'agentProfile.costs.studio.withheld':
    'Oculto. Todas las líneas de facturación de este agente en este periodo son líneas en las que Microsoft indicó menos de {count} personas, o líneas sin número de personas en un mes que tiene una línea así, de modo que sus cifras podrían identificar a alguien. Solo se muestran a quienes tienen el permiso See PII.',
  'agentProfile.costs.studio.someWithheld':
    'Su acceso no incluye el permiso See PII, así que estas cifras omiten las líneas de facturación de este agente en las que Microsoft indicó menos de {count} personas, y las líneas sin número de personas en un mes que tiene una línea así.',
  'agentProfile.costs.kpi.billed': 'Copilot Credits facturados',
  'agentProfile.costs.kpi.billed.hint': 'Uso facturable, pagado con créditos prepago o con pago por uso',
  'agentProfile.costs.kpi.billed.what': 'Los Copilot Credits que Microsoft facturó por este agente en el periodo.',
  'agentProfile.costs.kpi.billed.howFloored':
    'La suma de los créditos facturados de las líneas de facturación que se le muestran: las líneas de Copilot Studio importadas, de las fechas del periodo, cuyo identificador de agente es el de este agente, menos las líneas ocultas porque podrían identificar a menos de {count} personas.',
  'agentProfile.costs.kpi.billed.how':
    'La suma de los créditos facturados de todas las líneas de facturación de Copilot Studio importadas, de las fechas del periodo, cuyo identificador de agente es el de este agente.',
  'agentProfile.costs.kpi.days': 'Días facturados',
  'agentProfile.costs.kpi.days.what': 'Las fechas del periodo en las que se facturaron más de 0 Copilot Credits por este agente.',
  'agentProfile.costs.kpi.days.whatFloored':
    'Las fechas del periodo en las que las líneas de facturación que se le muestran facturaron más de 0 Copilot Credits por este agente.',
  'agentProfile.costs.trend.title': 'Créditos por día',
  'agentProfile.costs.trend.bar': '{day}: {credits} créditos',
  'agentProfile.costs.trend.barNone': '{day}: no se muestran créditos facturados',
  'agentProfile.costs.environments.title': 'Por entorno',
  'agentProfile.costs.environments.col.environment': 'Entorno',
  'agentProfile.costs.environments.col.credits': 'Créditos facturados',
  'agentProfile.costs.environments.unnamed': 'Nombre no registrado',

  'agentProfile.costs.azure.title': 'Gasto de Azure',
  'agentProfile.costs.azure.notAttributable':
    'No se atribuye a este agente. Ningún coste de Azure importado nombra el identificador de un agente, así que aquí no se muestra ninguna parte de él. La página {page} desglosa el gasto de Azure por recurso y etiqueta.',
};

export default agentProfile;
