// =============================================================================
// PERMISOS DE SAP CON EL DÍA Y EL MES INVERTIDOS (2-dic-2026). SOLO LEE: no cambia nada.
//
// Para qué: hasta el 31-jul-2026 la carga del archivo de SAP leía "12/01/2026"
// (12 de enero) como 1 de diciembre. Lo cargado antes se quedó así y pinta una
// V, una S o una incapacidad en un día que no corresponde (caso 32813193 y
// 32813295 el 1-dic). Esto lista TODOS los registros que están en ese caso.
//
// Cómo: entrar a la app con un Super Usuario, F12 -> pestaña "Console", pegar
// TODO este archivo y Enter. (Si Chrome no deja pegar, escribir antes:
// allow pasting). Al terminar, mandar captura o pegar el texto (queda copiado).
//
// Qué lista: registros que llegaron del archivo de SAP cuya fecha, con el día y
// el mes en su lugar, ya había pasado cuando se cargaron, y que como están
// guardados quedaron en una fecha posterior a la carga.
//   - SEGURO: permiso/incapacidad/suspensión guardado más de 45 días adelante.
//   - REVISAR EN SAP: vacaciones (sí se cargan por adelantado) y lo demás.
// =============================================================================
(async () => {
  const API = 'http://slas052a:5050';
  const SOLO_DESDE_HOY = false;   // true = solo los que todavía van a aparecer (de hoy en adelante)

  const h = { 'Content-Type': 'application/json', Authorization: 'Bearer ' + localStorage.getItem('auth_token') };
  const salida = [];
  const di = (t) => { salida.push(t); console.log(t); };
  const iso = (x) => String(x ?? '').slice(0, 10);
  const mx = (x) => { const [a, m, d] = iso(x).split('-'); return `${d}/${m}/${a}`; };
  // Regresa día y mes a su lugar; null si esa fecha no se pudo haber invertido.
  const invertir = (x) => { const [a, m, d] = iso(x).split('-'); return Number(d) > 12 ? null : `${a}-${d}-${m}`; };
  const dias = (a, b) => Math.round((new Date(a + 'T00:00:00') - new Date(b + 'T00:00:00')) / 86400000);

  let permisos = [];
  try {
    const r = await fetch(API + '/api/permisos-incapacidades/consultar', { method: 'POST', headers: h, body: JSON.stringify({}) });
    const j = await r.json();
    if (!r.ok) throw new Error(`${r.status} ${j.errorMsg || ''}`.trim());
    permisos = (j.data ?? j).permisos || [];
  } catch (e) { di('No se pudieron leer los permisos: ' + e.message); return; }

  const d0 = new Date();
  const hoy = `${d0.getFullYear()}-${String(d0.getMonth() + 1).padStart(2, '0')}-${String(d0.getDate()).padStart(2, '0')}`;
  const candidatos = [];
  for (const p of permisos) {
    if (p.esRegistroManual) continue;
    const desde = iso(p.desde), hasta = iso(p.hasta), carga = iso(p.fechaRegistro);
    const desdeReal = invertir(desde), hastaReal = invertir(hasta);
    if (!desdeReal || !hastaReal) continue;
    if (desdeReal === desde && hastaReal === hasta) continue;
    if (hastaReal < desdeReal) continue;
    if (desdeReal > carga || desde <= carga) continue;
    if (SOLO_DESDE_HOY && hasta < hoy) continue;
    const esVacacion = String(p.clAbPre) === '1100';
    const seguro = !esVacacion && dias(desde, carga) > 45;
    candidatos.push({ p, desde, hasta, desdeReal, hastaReal, carga, seguro });
  }
  candidatos.sort((a, b) => (a.desde < b.desde ? 1 : a.desde > b.desde ? -1 : a.p.nomina - b.p.nomina));

  di(`Registros del archivo de SAP revisados: ${permisos.filter((p) => !p.esRegistroManual).length}`);
  di(`Con el día y el mes probablemente invertidos: ${candidatos.length}` +
     ` (seguros: ${candidatos.filter((c) => c.seguro).length}, por revisar en SAP: ${candidatos.filter((c) => !c.seguro).length})`);
  di(`De esos, todavía van a aparecer de hoy en adelante: ${candidatos.filter((c) => c.hasta >= hoy).length}\n`);
  for (const c of candidatos) {
    const hoyEsta = c.desde === c.hasta ? mx(c.desde) : `${mx(c.desde)} al ${mx(c.hasta)}`;
    const real = c.desdeReal === c.hastaReal ? mx(c.desdeReal) : `${mx(c.desdeReal)} al ${mx(c.hastaReal)}`;
    di(`${c.seguro ? 'SEGURO ' : 'REVISAR'} | ${c.p.nomina} ${c.p.nombre || ''} | ${c.p.clAbPre} ${c.p.claseAbsentismo || ''} (${c.p.claveVisualizacion || '?'})` +
       ` | hoy está: ${hoyEsta} | fecha correcta: ${real} | se cargó: ${mx(c.carga)} | id ${c.p.id}`);
  }
  di('\nListo. Copia este texto o manda captura.');
  try { await navigator.clipboard.writeText(salida.join('\n')); console.log('(El resultado ya quedó copiado: pégalo con Ctrl+V)'); } catch { /* sin permiso de portapapeles */ }
})();
