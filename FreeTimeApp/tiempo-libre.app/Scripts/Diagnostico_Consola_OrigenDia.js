// =============================================================================
// ¿DE DÓNDE SALE LA MARCA DE UN DÍA? (2-dic-2026). SOLO LEE: no guarda ni cambia nada.
//
// Para qué: un operador tiene una "V", "S" u otra marca en su calendario y no se
// sabe de dónde viene (no está en el archivo de SAP ni en reprogramaciones).
//
// Cómo: entrar a la app con un Super Usuario, F12 -> pestaña "Console", pegar
// TODO este archivo y Enter. (Si Chrome no deja pegar, escribir antes:
// allow pasting). Al terminar, mandar captura o pegar el texto (queda copiado).
//
// Qué revisa por cada nómina, para la fecha indicada:
//   1) Vacaciones registradas en la app ese día (activas, canceladas o
//      intercambiadas): tipo, cómo se asignó, cuándo y la observación.
//   2) Permisos/incapacidades que cubren ese día: clase, si llegó del archivo de
//      SAP o se capturó a mano en la app, cuándo se registró y la observación.
//   3) Reprogramaciones del operador que salen de ese día o llegan a él.
//   4) Lo último que se le movió (vacaciones registradas en los últimos días).
// =============================================================================
(async () => {
  const API = 'http://slas052a:5050';
  const NOMINAS = [32813193, 32813295];
  const FECHA = '2026-12-01';        // año-mes-día
  const DIAS_RECIENTES = 15;         // "lo último que se le movió"

  const h = { 'Content-Type': 'application/json', Authorization: 'Bearer ' + localStorage.getItem('auth_token') };
  const pedir = async (url, body) => {
    const r = await fetch(API + url, body ? { method: 'POST', headers: h, body: JSON.stringify(body) } : { headers: h });
    const j = await r.json().catch(() => ({}));
    if (!r.ok && !j.data) throw new Error(`${r.status} ${j.errorMsg || j.message || ''}`.trim());
    return j.data ?? j;
  };
  const salida = [];
  const di = (t) => { salida.push(t); console.log(t); };
  const dia = (x) => String(x ?? '').slice(0, 10);
  const cuando = (x) => (x ? String(x).replace('T', ' ').slice(0, 16) : 's/f');
  const anio = Number(FECHA.slice(0, 4));

  // Nómina -> id de usuario (la plantilla viene por páginas).
  const porNomina = new Map();
  try {
    for (let pagina = 1; pagina <= 20; pagina++) {
      const p = await pedir('/api/User/empleados-sindicalizados', { Page: pagina, PageSize: 1000 });
      (p.usuarios || []).forEach((u) => porNomina.set(Number(u.nomina), u));
      if (!p.hasNextPage) break;
    }
  } catch (e) { di('No se pudo leer la plantilla: ' + e.message); }

  for (const nomina of NOMINAS) {
    const u = porNomina.get(Number(nomina));
    di(`\n===== ${nomina} ${u ? u.fullName : '(no está en Plantilla)'} — día ${FECHA} =====`);
    let hallazgos = 0;

    // 1) Vacaciones de la app
    if (u) {
      try {
        const v = await pedir(`/api/vacaciones/empleado/${u.id}/asignadas?anio=${anio}`);
        const todas = v.vacaciones || [];
        const delDia = todas.filter((x) => dia(x.fechaVacacion) === FECHA);
        if (delDia.length === 0) di('  1) Vacaciones en la app ese día: NINGUNA.');
        delDia.forEach((x) => {
          hallazgos++;
          di(`  1) VACACIÓN EN LA APP: tipo ${x.tipoVacacion}, estado ${x.estadoVacacion}, asignación ${x.origenAsignacion},` +
             ` periodo ${x.periodoProgramacion || 's/d'}, registrada el ${cuando(x.fechaProgramacion)}` +
             (x.observaciones ? `, observación: "${x.observaciones}"` : ', sin observación') + ` (id ${x.id})`);
        });
        const desde = Date.now() - DIAS_RECIENTES * 86400000;
        const recientes = todas.filter((x) => x.fechaProgramacion && new Date(x.fechaProgramacion).getTime() >= desde);
        if (recientes.length) {
          di(`  4) Registradas en los últimos ${DIAS_RECIENTES} días (${recientes.length}):`);
          recientes.forEach((x) => di(`       ${dia(x.fechaVacacion)} ${x.tipoVacacion} ${x.estadoVacacion} (${x.origenAsignacion}) el ${cuando(x.fechaProgramacion)}` +
             (x.observaciones ? ` — "${x.observaciones}"` : '')));
        }
      } catch (e) { di(`  1) No se pudieron leer las vacaciones (${e.message}).`); }
    }

    // 2) Permisos / incapacidades (archivo de SAP o captura en la app)
    try {
      const p = await pedir(`/api/permisos-incapacidades/empleado/${nomina}?fechaInicio=${FECHA}&fechaFin=${FECHA}`);
      const lista = p.permisos || [];
      if (lista.length === 0) di('  2) Permisos/incapacidades que cubran ese día: NINGUNO.');
      lista.forEach((x) => {
        hallazgos++;
        di(`  2) PERMISO: clase ${x.clAbPre} ${x.claseAbsentismo || ''} (se pinta "${x.claveVisualizacion || '?'}"), del ${dia(x.desde)} al ${dia(x.hasta)},` +
           ` días ${x.dias}. ${x.esRegistroManual ? 'CAPTURADO A MANO EN LA APP' : 'Llegó del archivo de SAP'}, registrado el ${cuando(x.fechaRegistro)}` +
           (x.observaciones ? `, observación: "${x.observaciones}"` : ', sin observación') + ` (id ${x.id})`);
      });
    } catch (e) { di(`  2) No se pudieron leer los permisos (${e.message}).`); }

    // 3) Reprogramaciones que tocan ese día
    if (u) {
      try {
        const r = await pedir(`/api/reprogramacion/historial/${u.id}?anio=${anio}`);
        const lista = (r.solicitudes || r || []).filter((x) => dia(x.fechaOriginal) === FECHA || dia(x.fechaNueva) === FECHA);
        if (lista.length === 0) di('  3) Reprogramaciones que salgan de ese día o lleguen a él: NINGUNA.');
        lista.forEach((x) => {
          hallazgos++;
          di(`  3) REPROGRAMACIÓN ${x.estadoSolicitud}: ${dia(x.fechaOriginal)} -> ${dia(x.fechaNueva)}, solicitada el ${cuando(x.fechaSolicitud)}` +
             ` por ${x.solicitadoPor || 's/d'}, resolvió ${x.aprobadoPor || 's/d'} el ${cuando(x.fechaAprobacion)}` +
             (x.motivo ? `, motivo: "${x.motivo}"` : '') + ` (id ${x.id})`);
        });
      } catch (e) { di(`  3) No se pudo leer el historial de reprogramación (${e.message}).`); }
    }

    if (hallazgos === 0) di('  >>> Ningún registro explica la marca de ese día. Mandar este resultado completo.');
  }

  di('\nListo. Copia este texto o manda captura.');
  try { await navigator.clipboard.writeText(salida.join('\n')); console.log('(El resultado ya quedó copiado: pégalo con Ctrl+V)'); } catch { /* sin permiso de portapapeles */ }
})();
