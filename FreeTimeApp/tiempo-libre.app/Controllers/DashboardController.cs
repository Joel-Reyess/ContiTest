using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using tiempo_libre.Models;
using tiempo_libre.DTOs;
using tiempo_libre.Helpers;

namespace tiempo_libre.Controllers
{
    [ApiController]
    [Route("api/dashboard")]
    [Authorize(Roles = "SuperUsuario,Super Usuario,Jefe De Area,JefeArea,JefeDeArea,Ingeniero Industrial,IngenieroIndustrial,Gerente BT,GerenteBT,RH")]
    public class DashboardController : ControllerBase
    {
        private readonly FreeTimeDbContext _db;
        private readonly tiempo_libre.Services.RolSemanalCalculoService _rolSemanal;

        public DashboardController(
            FreeTimeDbContext db,
            tiempo_libre.Services.RolSemanalCalculoService rolSemanal)
        {
            _db = db;
            _rolSemanal = rolSemanal;
        }

        // ─── Helpers de autorización ──────────────────────────────────────────

        private int? GetUserId()
        {
            var claim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return int.TryParse(claim, out var id) ? id : (int?)null;
        }

        private bool EsSuperUsuario() =>
            User.IsInRole("SuperUsuario") || User.IsInRole("Super Usuario");

        /// <summary>
        /// Roles con visibilidad a toda la planta. Antes incluía Gerente BT y
        /// RH, pero ahora esos roles quedan restringidos a las áreas donde han
        /// sido asignados vía AreaAsignaciones (igual que Jefe de Área).
        /// SuperUsuario sigue siendo el único con visibilidad total.
        /// </summary>
        private bool EsRolPlanta() => EsSuperUsuario();

        /// <summary>
        /// Devuelve los IDs de áreas que el usuario puede ver.
        /// SuperUsuario → null (todas).
        /// Jefe de Área (Area.Jefes) / Ingeniero Industrial (M:N AreaIngeniero) /
        /// Gerente BT / RH (M:N AreaAsignaciones) → áreas asignadas.
        /// </summary>
        private async Task<List<int>?> GetAreasPermitidasAsync()
        {
            if (EsRolPlanta()) return null;

            var userId = GetUserId();
            if (userId == null) return new List<int>();

            // Mismo cálculo que el selector de áreas del frontend
            // (BuildConsolidatedAreas) y que las consultas de solicitudes:
            // AreaJefes ∪ legacy (solo áreas sin filas AreaJefes) ∪
            // AreaAsignaciones ∪ líder de grupo ∪ AreaIngenieros activos.
            // Antes esta lista omitía líder de grupo y el flag Activo de
            // ingenieros, y el dashboard devolvía vacío para áreas que el
            // selector sí mostraba.
            return await AreasVisiblesHelper.AreasVisiblesAsync(_db, userId.Value);
        }

        /// <summary>
        /// Resuelve los IDs de área que se aplicarán a la consulta. Acepta tanto
        /// el legacy `areaId` (singular) como `areaIds` (multi). Cuando se
        /// proveen ambos, gana `areaIds`. Reglas:
        /// - Si SuperUsuario y no pidió nada → null = todas.
        /// - Si SuperUsuario y pidió ids → exactamente esos.
        /// - Si jefe/ingeniero y no pidió nada → todas sus permitidas.
        /// - Si jefe/ingeniero y pidió ids → intersección con sus permitidas.
        /// - Si la intersección queda vacía (ningún id pedido es permitido) →
        ///   lista vacía y el endpoint responde sin datos.
        /// </summary>
        private async Task<List<int>?> ResolverAreasAsync(int? areaIdRequest, int[]? areaIdsRequest = null)
        {
            // Normalizar el request a una sola lista (o null si nada se pidió).
            List<int>? idsPedidos = null;
            if (areaIdsRequest != null && areaIdsRequest.Length > 0)
                idsPedidos = areaIdsRequest.Distinct().ToList();
            else if (areaIdRequest.HasValue)
                idsPedidos = new List<int> { areaIdRequest.Value };

            var permitidas = await GetAreasPermitidasAsync();

            if (permitidas == null)
            {
                // SuperUsuario / Gerente BT / RH — visibilidad a toda la planta.
                return idsPedidos;
            }

            if (idsPedidos == null)
                return permitidas;

            return idsPedidos.Intersect(permitidas).ToList();
        }

        // ─── Helpers de cálculo ───────────────────────────────────────────────

        private record SemanaRango(int Semana, DateOnly Inicio, DateOnly Fin);

        /// <summary>
        /// Devuelve las semanas lunes→domingo que contienen al menos un día del mes.
        /// La semana se numera 1..N en orden cronológico. Si una semana cruza meses
        /// (típico en bordes de mes), se devuelven los 7 días reales — el consumidor
        /// decide si recortar al mes o usarla completa.
        /// </summary>
        private static List<SemanaRango> CalcularSemanasLunesDomingo(int anio, int mes)
        {
            static DateOnly LunesDe(DateOnly d)
            {
                int diff = ((int)d.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
                return d.AddDays(-diff);
            }

            var primero = new DateOnly(anio, mes, 1);
            var ultimo = new DateOnly(anio, mes, DateTime.DaysInMonth(anio, mes));

            var lunes = LunesDe(primero);
            var ultimoLunes = LunesDe(ultimo);

            var resultado = new List<SemanaRango>();
            int idx = 1;
            for (var l = lunes; l <= ultimoLunes; l = l.AddDays(7))
            {
                resultado.Add(new SemanaRango(idx++, l, l.AddDays(6)));
            }
            return resultado;
        }

        // ─── Ausencias ────────────────────────────────────────────────────────

        /// <summary>
        /// Ausencias agrupadas por mes para un año dado.
        /// Cuenta personas únicas (no días-persona) por mes y por categoría.
        /// </summary>
        [HttpGet("ausencias-anuales")]
        public async Task<IActionResult> GetAusenciasAnuales(
            [FromQuery] int anio = 0,
            [FromQuery] int? areaId = null,
            [FromQuery] int[]? areaIds = null)
        {
            if (anio == 0) anio = DateTime.Today.Year;
            var areasIds = await ResolverAreasAsync(areaId, areaIds);
            if (areasIds != null && areasIds.Count == 0)
                return Ok(new ApiResponse<object>(true, EmptyAusenciasAnuales()));

            var inicio = new DateOnly(anio, 1, 1);
            var fin = new DateOnly(anio, 12, 31);

            var empleados = await CargarEmpleadosAsync(areasIds);
            var totalEmpleados = empleados.Count;
            if (totalEmpleados == 0)
                return Ok(new ApiResponse<object>(true, EmptyAusenciasAnuales()));

            var empleadoIds = empleados.Select(e => e.Id).ToList();
            var nominasActivas = empleados.Where(e => e.Nomina.HasValue)
                .Select(e => e.Nomina!.Value).ToHashSet();

            var diasInhabiles = await CargarDiasInhabilesAsync(inicio, fin);

            var vacaciones = await _db.VacacionesProgramadas
                .Where(v => empleadoIds.Contains(v.EmpleadoId) &&
                            v.FechaVacacion >= inicio && v.FechaVacacion <= fin &&
                            v.EstadoVacacion == "Activa")
                .Select(v => new { v.EmpleadoId, v.FechaVacacion, v.TipoVacacion, v.PeriodoProgramacion })
                .ToListAsync();

            var permisosRaw = await _db.PermisosEIncapacidadesSAP
                .Where(p => p.Desde <= fin && p.Hasta >= inicio &&
                            (p.FechaSolicitud == null || p.EstadoSolicitud == "Aprobada"))
                .Select(p => new { p.Nomina, p.Desde, p.Hasta, p.ClaseAbsentismo })
                .ToListAsync();

            var permisos = permisosRaw.Where(p => nominasActivas.Contains(p.Nomina)).ToList();
            var nominaToEmpId = empleados.Where(e => e.Nomina.HasValue)
                .ToDictionary(e => e.Nomina!.Value, e => e.Id);

            // Manning para turnosDisponibles
            var manningPorArea = await _db.Areas
                .Where(a => areasIds == null || areasIds.Contains(a.AreaId))
                .Select(a => new { a.AreaId, a.Manning })
                .ToListAsync();
            var manningTotal = manningPorArea.Sum(m => (int)m.Manning);

            var resultado = Enumerable.Range(1, 12).Select(mes =>
            {
                var mesInicio = new DateOnly(anio, mes, 1);
                var mesFin = new DateOnly(anio, mes, DateTime.DaysInMonth(anio, mes));

                int turnosDisponibles = 0;
                for (var f = mesInicio; f <= mesFin; f = f.AddDays(1))
                {
                    if (!diasInhabiles.Contains(f))
                        turnosDisponibles += manningTotal;
                }

                // Personas únicas por categoría en el mes
                var setVac = new HashSet<int>();
                var setRep = new HashSet<int>();
                var setFest = new HashSet<int>();
                var setPerm = new HashSet<int>();
                var setInc = new HashSet<int>();

                var setOtros = new HashSet<int>();

                foreach (var v in vacaciones.Where(v => v.FechaVacacion.Month == mes))
                {
                    // Reprogramación tiene prioridad: una vacación con PeriodoProgramacion == "Reprogramacion"
                    // se cuenta como reprogramada aunque su TipoVacacion aún diga "Anual".
                    var tipoEfectivo = v.PeriodoProgramacion == "Reprogramacion"
                        ? "Reprogramacion"
                        : v.TipoVacacion;
                    CategorizarVacacion(tipoEfectivo, v.EmpleadoId, setVac, setRep, setFest);
                }

                foreach (var p in permisos)
                {
                    var pIni = p.Desde > mesInicio ? p.Desde : mesInicio;
                    var pFin = p.Hasta < mesFin ? p.Hasta : mesFin;
                    if (pIni > pFin) continue;
                    if (!nominaToEmpId.TryGetValue(p.Nomina, out var empId)) continue;

                    CategorizarPermiso(p.ClaseAbsentismo, empId, setPerm, setInc, setOtros);
                }

                return new
                {
                    mes,
                    totalEmpleados,
                    turnosDisponibles,
                    vacacion = setVac.Count,
                    reprogramacion = setRep.Count,
                    festivoTrabajado = setFest.Count,
                    permiso = setPerm.Count,
                    incapacidad = setInc.Count,
                    otros = setOtros.Count,
                };
            }).ToList<object>();

            return Ok(new ApiResponse<object>(true, resultado));
        }

        // ─── Categorización compartida ───────────────────────────────────────
        // Centraliza las reglas de clasificación de tipos de vacación / permiso
        // para que ausencias-anuales y ausencias-semanales se comporten igual.

        private static void CategorizarVacacion(
            string? tipoVacacion, int empleadoId,
            HashSet<int> setVac, HashSet<int> setRep, HashSet<int> setFest)
        {
            switch (tipoVacacion)
            {
                case "Reprogramacion":
                    setRep.Add(empleadoId);
                    break;
                case "FestivoTrabajado":
                    setFest.Add(empleadoId);
                    break;
                case "Anual":
                case "Automatica":
                case "Programable":
                default:
                    // Cualquier otro tipo de vacación (incluyendo NULL/vacío) cuenta como vacación.
                    setVac.Add(empleadoId);
                    break;
            }
        }

        private static void CategorizarPermiso(
            string? claseAbsentismo, int empleadoId,
            HashSet<int> setPerm, HashSet<int> setInc, HashSet<int> setOtros)
        {
            var clase = claseAbsentismo ?? "";

            // Orden importa: "Inc." gana sobre "Enfermedad" para no clasificar
            // "Inc. Enfermedad General" como permiso. Cubre también
            // "Inc. Pble. Riesgo Trabajo" y similares.
            if (clase.Contains("Incapacidad") || clase.StartsWith("Inc.") || clase.Contains(" Inc.") ||
                clase.Contains("Accidente") || clase.Contains("Maternidad"))
            {
                setInc.Add(empleadoId);
            }
            else if (clase.Contains("Permiso") || clase.Contains("Enfermedad"))
            {
                setPerm.Add(empleadoId);
            }
            else
            {
                // Suspensión y cualquier otra clase no reconocida.
                setOtros.Add(empleadoId);
            }
        }

        /// <summary>
        /// Ausencias por semana del mes — personas únicas por categoría.
        /// </summary>
        [HttpGet("ausencias-semanales")]
        public async Task<IActionResult> GetAusenciasSemanales(
            [FromQuery] int anio = 0,
            [FromQuery] int mes = 0,
            [FromQuery] int? areaId = null,
            [FromQuery] int[]? areaIds = null)
        {
            if (anio == 0) anio = DateTime.Today.Year;
            if (mes == 0) mes = DateTime.Today.Month;

            var areasIds = await ResolverAreasAsync(areaId, areaIds);
            if (areasIds != null && areasIds.Count == 0)
                return Ok(new ApiResponse<object>(true, new List<object>()));

            var semanas = CalcularSemanasLunesDomingo(anio, mes);
            var rangoInicio = semanas.First().Inicio;
            var rangoFin = semanas.Last().Fin;

            var empleados = await CargarEmpleadosAsync(areasIds);
            var totalEmpleados = empleados.Count;
            if (totalEmpleados == 0)
                return Ok(new ApiResponse<object>(true, new List<object>()));

            var empleadoIds = empleados.Select(e => e.Id).ToList();
            var nominasActivasList = empleados.Where(e => e.Nomina.HasValue)
                .Select(e => e.Nomina!.Value).Distinct().ToList();
            var nominaToEmpId = empleados.Where(e => e.Nomina.HasValue)
                .ToDictionary(e => e.Nomina!.Value, e => e.Id);

            var vacaciones = await _db.VacacionesProgramadas
                .Where(v => empleadoIds.Contains(v.EmpleadoId) &&
                            v.FechaVacacion >= rangoInicio && v.FechaVacacion <= rangoFin &&
                            v.EstadoVacacion == "Activa")
                .Select(v => new { v.EmpleadoId, v.FechaVacacion, v.TipoVacacion, v.PeriodoProgramacion })
                .ToListAsync();

            var permisos = await _db.PermisosEIncapacidadesSAP
                .Where(p => p.Desde <= rangoFin && p.Hasta >= rangoInicio &&
                            nominasActivasList.Contains(p.Nomina) &&
                            (p.FechaSolicitud == null || p.EstadoSolicitud == "Aprobada"))
                .Select(p => new { p.Nomina, p.Desde, p.Hasta, p.ClaseAbsentismo })
                .ToListAsync();

            var resultado = semanas.Select(s =>
            {
                var semInicio = s.Inicio;
                var semFin = s.Fin;

                var setVac = new HashSet<int>();
                var setRep = new HashSet<int>();
                var setFest = new HashSet<int>();
                var setPerm = new HashSet<int>();
                var setInc = new HashSet<int>();
                var setOtros = new HashSet<int>();

                foreach (var v in vacaciones.Where(v => v.FechaVacacion >= semInicio && v.FechaVacacion <= semFin))
                {
                    // Reprogramación tiene prioridad: una vacación con PeriodoProgramacion == "Reprogramacion"
                    // se cuenta como reprogramada aunque su TipoVacacion aún diga "Anual".
                    var tipoEfectivo = v.PeriodoProgramacion == "Reprogramacion"
                        ? "Reprogramacion"
                        : v.TipoVacacion;
                    CategorizarVacacion(tipoEfectivo, v.EmpleadoId, setVac, setRep, setFest);
                }

                foreach (var p in permisos)
                {
                    var pIni = p.Desde > semInicio ? p.Desde : semInicio;
                    var pFin = p.Hasta < semFin ? p.Hasta : semFin;
                    if (pIni > pFin) continue;
                    if (!nominaToEmpId.TryGetValue(p.Nomina, out var empId)) continue;

                    CategorizarPermiso(p.ClaseAbsentismo, empId, setPerm, setInc, setOtros);
                }

                return (object)new
                {
                    semana = s.Semana,
                    semanaInicio = s.Inicio.ToString("yyyy-MM-dd"),
                    semanaFin = s.Fin.ToString("yyyy-MM-dd"),
                    totalEmpleados,
                    turnosDisponibles = 7 * totalEmpleados,
                    vacacion = setVac.Count,
                    reprogramacion = setRep.Count,
                    festivoTrabajado = setFest.Count,
                    permiso = setPerm.Count,
                    incapacidad = setInc.Count,
                    otros = setOtros.Count,
                };
            }).ToList();

            return Ok(new ApiResponse<object>(true, resultado));
        }

        /// <summary>
        /// Distribución de motivos de ausencia para un rango de fechas.
        /// Cuenta personas únicas por motivo (una persona con varios motivos cuenta en cada uno).
        /// </summary>
        [HttpGet("ausencias-motivos")]
        public async Task<IActionResult> GetAusenciasMotivos(
            [FromQuery] string? fecha = null,
            [FromQuery] string? fechaFin = null,
            [FromQuery] int? areaId = null,
            [FromQuery] int[]? areaIds = null)
        {
            var dia = fecha != null && DateOnly.TryParse(fecha, out var d) ? d : DateOnly.FromDateTime(DateTime.Today);
            var diaFin = fechaFin != null && DateOnly.TryParse(fechaFin, out var df) ? df : dia;

            var areasIds = await ResolverAreasAsync(areaId, areaIds);
            if (areasIds != null && areasIds.Count == 0)
                return Ok(new ApiResponse<object>(true, new List<object>()));

            var empleados = await CargarEmpleadosAsync(areasIds);
            var empleadoIds = empleados.Select(e => e.Id).ToList();
            var nominasActivasList = empleados.Where(e => e.Nomina.HasValue)
                .Select(e => e.Nomina!.Value).Distinct().ToList();
            var nominaToEmpId = empleados.Where(e => e.Nomina.HasValue)
                .ToDictionary(e => e.Nomina!.Value, e => e.Id);

            var vacaciones = await _db.VacacionesProgramadas
                .Where(v => empleadoIds.Contains(v.EmpleadoId) &&
                            v.FechaVacacion >= dia && v.FechaVacacion <= diaFin &&
                            v.EstadoVacacion == "Activa")
                .Select(v => new { v.EmpleadoId, v.TipoVacacion, v.PeriodoProgramacion })
                .ToListAsync();

            var permisos = await _db.PermisosEIncapacidadesSAP
                .Where(p => p.Desde <= diaFin && p.Hasta >= dia &&
                            nominasActivasList.Contains(p.Nomina) &&
                            (p.FechaSolicitud == null || p.EstadoSolicitud == "Aprobada"))
                .Select(p => new { p.Nomina, p.ClaseAbsentismo })
                .ToListAsync();

            var motivoSets = new Dictionary<string, HashSet<int>>();
            void AddMotivo(string motivo, int empId)
            {
                if (!motivoSets.TryGetValue(motivo, out var set))
                {
                    set = new HashSet<int>();
                    motivoSets[motivo] = set;
                }
                set.Add(empId);
            }

            foreach (var v in vacaciones)
            {
                var motivo = v.PeriodoProgramacion == "Reprogramacion"
                    ? "Reprogramacion"
                    : (v.TipoVacacion ?? "Vacaciones");
                AddMotivo(motivo, v.EmpleadoId);
            }

            foreach (var p in permisos)
            {
                if (!nominaToEmpId.TryGetValue(p.Nomina, out var empId)) continue;
                AddMotivo(p.ClaseAbsentismo ?? "Permiso", empId);
            }

            var resultado = motivoSets.Select(kv => new { motivo = kv.Key, total = kv.Value.Count }).ToList<object>();
            return Ok(new ApiResponse<object>(true, resultado));
        }

        // ─── Tiempo extra ─────────────────────────────────────────────────────

        [HttpGet("resumen-tiempo-extra")]
        public async Task<IActionResult> GetResumenTiempoExtra(
            [FromQuery] int anio = 0,
            [FromQuery] int mes = 0,
            [FromQuery] int? areaId = null,
            [FromQuery] int[]? areaIds = null)
        {
            if (anio == 0) anio = DateTime.Today.Year;
            if (mes == 0) mes = DateTime.Today.Month;

            var areasIds = await ResolverAreasAsync(areaId, areaIds);
            if (areasIds != null && areasIds.Count == 0)
                return Ok(new ApiResponse<object>(true, new List<object>()));

            var resumen = await CalcularResumenTiempoExtraMes(anio, mes, areasIds);
            var response = resumen.Select(r => new
            {
                semana = r.Semana,
                horasExtra = Math.Round(r.HorasExtra, 1),
                horasNormales = Math.Round(r.HorasNormales, 1),
                pctExtra = r.HorasNormales > 0
                    ? Math.Round(r.HorasExtra / r.HorasNormales * 100, 1)
                    : 0.0
            }).ToList<object>();

            return Ok(new ApiResponse<object>(true, response));
        }

        [HttpGet("resumen-tiempo-extra-anual")]
        public async Task<IActionResult> GetResumenTiempoExtraAnual(
            [FromQuery] int anio = 0,
            [FromQuery] int? areaId = null,
            [FromQuery] int[]? areaIds = null)
        {
            if (anio == 0) anio = DateTime.Today.Year;

            var areasIds = await ResolverAreasAsync(areaId, areaIds);
            if (areasIds != null && areasIds.Count == 0)
                return Ok(new ApiResponse<object>(true, new List<object>()));

            // El rol de cada grupo se calcula UNA vez para todo el año (16-dic-2026).
            // Antes se recalculaba mes por mes —12 veces cada grupo— y la gráfica
            // tardaba minutos. Y cada mes suma solo SUS días: antes sumaba semanas
            // completas de lunes a domingo, así que enero traía días de diciembre
            // del año anterior y las semanas de cambio de mes contaban en los dos.
            var inicioAnio = new DateOnly(anio, 1, 1);
            var finAnio = new DateOnly(anio, 12, 31);
            var datos = await CargarGruposTiempoExtraAsync(inicioAnio, finAnio, areasIds);
            var codigos = datos == null
                ? new Dictionary<int, Dictionary<DateOnly, List<string>>>()
                : await CodigosPorGrupoAsync(datos.Grupos, inicioAnio, finAnio);

            var resultado = new List<object>();
            for (int mes = 1; mes <= 12; mes++)
            {
                double totalExtra = 0, totalNormal = 0;
                if (datos != null)
                {
                    var mesInicio = new DateOnly(anio, mes, 1);
                    var mesFin = mesInicio.AddMonths(1).AddDays(-1);
                    (totalNormal, totalExtra) = HorasDelRango(datos, codigos, mesInicio, mesFin);
                }
                resultado.Add(new
                {
                    mes,
                    horasExtra = Math.Round(totalExtra, 1),
                    horasNormales = Math.Round(totalNormal, 1),
                    pctExtra = totalNormal > 0
                        ? Math.Round(totalExtra / totalNormal * 100, 1)
                        : 0.0
                });
            }

            return Ok(new ApiResponse<object>(true, resultado));
        }

        /// <summary>
        /// Debug: desglose por grupo y por día de cómo se compone una semana del
        /// tiempo extra. Útil para comparar contra WeeklyRoles cuando los totales
        /// no cuadran. NO consumido por la UI normal.
        /// </summary>
        [HttpGet("resumen-tiempo-extra-debug")]
        public async Task<IActionResult> GetResumenTiempoExtraDebug(
            [FromQuery] int anio = 0,
            [FromQuery] int mes = 0,
            [FromQuery] int semana = 0,
            [FromQuery] int? areaId = null,
            [FromQuery] int[]? areaIds = null)
        {
            if (anio == 0) anio = DateTime.Today.Year;
            if (mes == 0) mes = DateTime.Today.Month;

            var areasIds = await ResolverAreasAsync(areaId, areaIds);
            if (areasIds != null && areasIds.Count == 0)
                return Ok(new ApiResponse<object>(true, new { error = "Sin áreas resueltas" }));

            var semanas = CalcularSemanasLunesDomingo(anio, mes);
            var semanaSel = semana > 0
                ? semanas.FirstOrDefault(x => x.Semana == semana)
                : semanas.FirstOrDefault();
            if (semanaSel == null)
                return Ok(new ApiResponse<object>(true, new { error = "Semana no encontrada" }));

            var gruposQuery = _db.Grupos.Include(g => g.Area).AsQueryable();
            if (areasIds != null)
                gruposQuery = gruposQuery.Where(g => areasIds.Contains(g.AreaId));
            var grupos = await gruposQuery.ToListAsync();

            var excepcionesManning = await _db.ExcepcionesManning
                .Where(e => grupos.Select(g => g.AreaId).Contains(e.AreaId) &&
                            e.Anio == anio && e.Mes == mes && e.Activa)
                .ToListAsync();

            var diasSemana = Enumerable.Range(0, 7).Select(i => semanaSel.Inicio.AddDays(i)).ToList();
            var detalle = new List<object>();
            double totalNormal = 0, totalExtra = 0;

            foreach (var grupo in grupos)
            {
                // Grupo primero, luego la de toda el área (GrupoId null): con manning
                // por grupo, la excepción de otro grupo ya no se toma como la del área.
                var excManning = excepcionesManning.FirstOrDefault(e => e.GrupoId == grupo.GrupoId)
                    ?? excepcionesManning.FirstOrDefault(e => e.AreaId == grupo.AreaId && e.GrupoId == null);
                var manningBase = grupo.Area?.Manning ?? 0;
                var manningExc = excManning?.ManningRequeridoExcepcion;
                var manning = (double)(manningExc ?? manningBase);

                var codigos = await _rolSemanal.CalcularCodigosTurnoGrupoAsync(
                    grupo.GrupoId, semanaSel.Inicio, semanaSel.Fin);

                var dias = new List<object>();
                foreach (var dia in diasSemana)
                {
                    var codigosDia = codigos.Where(kv => kv.Key.Item2 == dia)
                        .Select(kv => kv.Value).ToList();

                    bool trabaja = codigosDia.Any(EsTurnoTrabajo);
                    int ausentes = codigosDia.Count(EsAusente);
                    int descanso = codigosDia.Count(c => c == "D");
                    int personalNormal = Math.Max(0, codigosDia.Count - ausentes - descanso);
                    // Horas normales se cuentan SIEMPRE (igual que WeeklyRoles).
                    // Horas extra solo cuando el grupo trabaja el día.
                    double hNormal = personalNormal * 8.0;
                    double hExtra = (trabaja && manning > personalNormal) ? (manning - personalNormal) * 8.0 : 0;

                    totalNormal += hNormal;
                    if (trabaja) totalExtra += hExtra;

                    var conteoPorCodigo = codigosDia
                        .GroupBy(c => string.IsNullOrEmpty(c) ? "(vacío)" : c)
                        .OrderBy(g => g.Key)
                        .ToDictionary(g => g.Key, g => g.Count());

                    dias.Add(new
                    {
                        fecha = dia.ToString("yyyy-MM-dd"),
                        diaSemana = dia.DayOfWeek.ToString(),
                        totalEmpleados = codigosDia.Count,
                        trabajaDia = trabaja,
                        ausentes,
                        descanso,
                        personalTiempoNormal = personalNormal,
                        manningAplicado = manning,
                        deficit = trabaja ? Math.Max(0, manning - personalNormal) : 0,
                        horasNormales = hNormal,
                        horasExtra = hExtra,
                        conteoPorCodigo
                    });
                }

                detalle.Add(new
                {
                    grupoId = grupo.GrupoId,
                    rol = grupo.Rol,
                    areaId = grupo.AreaId,
                    area = grupo.Area?.NombreGeneral,
                    manningBase,
                    manningExcepcion = manningExc,
                    manningAplicado = manning,
                    dias
                });
            }

            return Ok(new ApiResponse<object>(true, new
            {
                anio,
                mes,
                semanaLocal = semanaSel.Semana,
                semanaInicio = semanaSel.Inicio.ToString("yyyy-MM-dd"),
                semanaFin = semanaSel.Fin.ToString("yyyy-MM-dd"),
                totalHorasNormales = Math.Round(totalNormal, 1),
                totalHorasExtra = Math.Round(totalExtra, 1),
                detalle
            }));
        }

        [HttpGet("resumen-tiempo-extra-semanal-v2")]
        public async Task<IActionResult> GetResumenTiempoExtraSemanalV2(
            [FromQuery] int anio = 0,
            [FromQuery] int mes = 0,
            [FromQuery] int? areaId = null,
            [FromQuery] int[]? areaIds = null)
        {
            if (anio == 0) anio = DateTime.Today.Year;
            if (mes == 0) mes = DateTime.Today.Month;

            var areasIds = await ResolverAreasAsync(areaId, areaIds);
            if (areasIds != null && areasIds.Count == 0)
                return Ok(new ApiResponse<object>(true, new List<object>()));

            var resumen = await CalcularResumenTiempoExtraMes(anio, mes, areasIds);
            var semanas = CalcularSemanasLunesDomingo(anio, mes);
            var cal = System.Globalization.CultureInfo.InvariantCulture.Calendar;

            var resultado = resumen.Select(r =>
            {
                var s = semanas.First(x => x.Semana == r.Semana);
                int semanaAnual = cal.GetWeekOfYear(
                    s.Inicio.ToDateTime(TimeOnly.MinValue),
                    System.Globalization.CalendarWeekRule.FirstFourDayWeek,
                    DayOfWeek.Monday);
                return (object)new
                {
                    semana = r.Semana,
                    semanaAnual,
                    semanaInicio = s.Inicio.ToString("yyyy-MM-dd"),
                    semanaFin = s.Fin.ToString("yyyy-MM-dd"),
                    horasNormales = Math.Round(r.HorasNormales, 1),
                    horasExtra = Math.Round(r.HorasExtra, 1),
                    pctExtra = r.HorasNormales > 0
                        ? Math.Round(r.HorasExtra / r.HorasNormales * 100, 1)
                        : 0.0
                };
            }).ToList();

            return Ok(new ApiResponse<object>(true, resultado));
        }

        // ─── Permutas (métrica informativa) ───────────────────────────────────

        /// <summary>
        /// Resumen de permutas aprobadas por mes para un año (informativo).
        /// </summary>
        [HttpGet("permutas-resumen")]
        public async Task<IActionResult> GetPermutasResumen(
            [FromQuery] int anio = 0,
            [FromQuery] int? areaId = null,
            [FromQuery] int[]? areaIds = null)
        {
            if (anio == 0) anio = DateTime.Today.Year;

            var areasIds = await ResolverAreasAsync(areaId, areaIds);
            if (areasIds != null && areasIds.Count == 0)
                return Ok(new ApiResponse<object>(true, new List<object>()));

            var inicio = new DateOnly(anio, 1, 1);
            var fin = new DateOnly(anio, 12, 31);

            var empleados = await CargarEmpleadosAsync(areasIds);
            var empleadoIds = empleados.Select(e => e.Id).ToHashSet();

            var permutas = await _db.Permutas
                .Where(p => p.EstadoSolicitud == "Aprobada" &&
                            p.FechaPermuta >= inicio && p.FechaPermuta <= fin)
                .Select(p => new { p.EmpleadoOrigenId, p.EmpleadoDestinoId, p.FechaPermuta })
                .ToListAsync();

            var permutasArea = permutas
                .Where(p => empleadoIds.Contains(p.EmpleadoOrigenId) ||
                            (p.EmpleadoDestinoId.HasValue && empleadoIds.Contains(p.EmpleadoDestinoId.Value)))
                .ToList();

            var resultado = Enumerable.Range(1, 12).Select(mes => new
            {
                mes,
                permutas = permutasArea.Count(p => p.FechaPermuta.Month == mes),
                intercambios = permutasArea.Count(p => p.FechaPermuta.Month == mes && p.EmpleadoDestinoId.HasValue),
                cambiosIndividuales = permutasArea.Count(p => p.FechaPermuta.Month == mes && !p.EmpleadoDestinoId.HasValue),
            }).ToList<object>();

            return Ok(new ApiResponse<object>(true, resultado));
        }

        // ─── Implementación cálculo TE ────────────────────────────────────────

        private record ResumenSemanaDto(int Semana, double HorasExtra, double HorasNormales);

        /// <summary>
        /// Horas normales y extra por semana (lunes a domingo) de las semanas que
        /// tocan el mes, con la fórmula del rol semanal (WeeklyRoles.tsx):
        /// horasNormales = personalTiempoNormal × 8  (sin cap por manning)
        /// horasExtra = max(0, manning − personalTiempoNormal) × 8, solo el día que el grupo trabaja
        /// personalTiempoNormal = empleados del grupo menos ausentes y descansos.
        /// Los códigos de cada empleado y día son los del rol (permutas, permisos,
        /// vacaciones, días por la empresa...).
        /// </summary>
        private async Task<List<ResumenSemanaDto>> CalcularResumenTiempoExtraMes(
            int anio, int mes, List<int>? areasIds)
        {
            var semanas = CalcularSemanasLunesDomingo(anio, mes);
            var rangoInicio = semanas.First().Inicio;
            var rangoFin = semanas.Last().Fin;

            var datos = await CargarGruposTiempoExtraAsync(rangoInicio, rangoFin, areasIds);
            if (datos == null) return new List<ResumenSemanaDto>();
            var codigos = await CodigosPorGrupoAsync(datos.Grupos, rangoInicio, rangoFin);

            return semanas
                .Select(s =>
                {
                    var (normales, extra) = HorasDelRango(datos, codigos, s.Inicio, s.Fin);
                    return new ResumenSemanaDto(s.Semana, extra, normales);
                })
                .ToList();
        }

        /// <summary>
        /// Grupos y excepciones de manning para el cálculo de tiempo extra. Las
        /// excepciones son de todos los meses que toca el rango (una semana puede
        /// cruzar de mes o de año). null si no hay grupos.
        /// </summary>
        private sealed record DatosTiempoExtra(List<Grupo> Grupos, List<ExcepcionesManning> Excepciones);

        private async Task<DatosTiempoExtra?> CargarGruposTiempoExtraAsync(DateOnly desde, DateOnly hasta, List<int>? areasIds)
        {
            var gruposQuery = _db.Grupos.Include(g => g.Area).AsQueryable();
            if (areasIds != null)
                gruposQuery = gruposQuery.Where(g => areasIds.Contains(g.AreaId));

            var grupos = await gruposQuery.ToListAsync();
            if (!grupos.Any()) return null;

            var areasDeGrupos = grupos.Select(g => g.AreaId).Distinct().ToList();
            var excepciones = await _db.ExcepcionesManning
                .Where(e => areasDeGrupos.Contains(e.AreaId) && e.Activa &&
                            e.Anio >= desde.Year && e.Anio <= hasta.Year)
                .ToListAsync();

            return new DatosTiempoExtra(grupos, excepciones);
        }

        /// <summary>
        /// Código de cada empleado y día, por grupo y fecha. Una llamada al cálculo
        /// del rol por grupo cubre todo el rango.
        /// </summary>
        private async Task<Dictionary<int, Dictionary<DateOnly, List<string>>>> CodigosPorGrupoAsync(
            List<Grupo> grupos, DateOnly inicio, DateOnly fin)
        {
            var codigosPorGrupo = new Dictionary<int, Dictionary<DateOnly, List<string>>>();
            foreach (var grupo in grupos)
            {
                var crudo = await _rolSemanal.CalcularCodigosTurnoGrupoAsync(grupo.GrupoId, inicio, fin);
                var porDia = new Dictionary<DateOnly, List<string>>();
                foreach (var kv in crudo)
                {
                    if (!porDia.TryGetValue(kv.Key.Item2, out var lista))
                        porDia[kv.Key.Item2] = lista = new List<string>();
                    lista.Add(kv.Value);
                }
                codigosPorGrupo[grupo.GrupoId] = porDia;
            }
            return codigosPorGrupo;
        }

        /// <summary>
        /// Manning del grupo para un día: la excepción activa de ESE mes (la del
        /// grupo primero, luego la de toda el área) o el manning base del área.
        /// Antes, en una semana que cruzaba de mes, todos sus días usaban la
        /// excepción del mes elegido.
        /// </summary>
        private static double ManningDelDia(Grupo grupo, DateOnly dia, List<ExcepcionesManning> excepciones)
        {
            var delMes = excepciones.Where(e => e.Anio == dia.Year && e.Mes == dia.Month);
            var exc = delMes.FirstOrDefault(e => e.GrupoId == grupo.GrupoId)
                      ?? delMes.FirstOrDefault(e => e.AreaId == grupo.AreaId && e.GrupoId == null);
            return (double)(exc?.ManningRequeridoExcepcion ?? grupo.Area?.Manning ?? 0);
        }

        /// <summary>Suma de horas normales y extra de todos los grupos entre dos fechas (inclusive).</summary>
        private static (double Normales, double Extra) HorasDelRango(
            DatosTiempoExtra datos, Dictionary<int, Dictionary<DateOnly, List<string>>> codigos,
            DateOnly desde, DateOnly hasta)
        {
            double normales = 0, extra = 0;
            foreach (var grupo in datos.Grupos)
            {
                if (!codigos.TryGetValue(grupo.GrupoId, out var porDia)) continue;
                for (var dia = desde; dia <= hasta; dia = dia.AddDays(1))
                {
                    var manning = ManningDelDia(grupo, dia, datos.Excepciones);
                    if (manning <= 0) continue;
                    if (!porDia.TryGetValue(dia, out var codigosDia) || codigosDia.Count == 0) continue;

                    int ausentes = codigosDia.Count(EsAusente);
                    int descanso = codigosDia.Count(c => c == "D");
                    int personalTiempoNormal = Math.Max(0, codigosDia.Count - ausentes - descanso);

                    // Igual que el rol semanal: las horas normales cuentan siempre;
                    // el déficit contra el manning solo el día que el grupo trabaja.
                    normales += personalTiempoNormal * 8;
                    if (codigosDia.Any(EsTurnoTrabajo) && manning > personalTiempoNormal)
                        extra += (manning - personalTiempoNormal) * 8;
                }
            }
            return (normales, extra);
        }

        // Códigos de turno de trabajo efectivo (cuentan como personal presente).
        private static bool EsTurnoTrabajo(string c) =>
            c == "1" || c == "2" || c == "3" || c == "F";

        // Códigos que representan ausencia (descuentan de personal tiempo normal),
        // igual que WeeklyRoles.tsx: E (incapacidad), A/R/M (APC), V (vacación),
        // C (día por la empresa reprogramado: también es día que no trabaja; antes
        // contaba como presente, 16-dic-2026), P/G/H/O (permisos), S (castigo),
        // T (fuera de tiempo).
        private static bool EsAusente(string c) =>
            c == "E" || c == "A" || c == "R" || c == "M" || c == "V" || c == "C" ||
            c == "P" || c == "G" || c == "H" || c == "O" || c == "S" || c == "T";

        // ─── Helpers de carga ─────────────────────────────────────────────────

        private async Task<List<EmpleadoLite>> CargarEmpleadosAsync(List<int>? areasIds)
        {
            var q = _db.Users
                .Where(u => u.Status == tiempo_libre.Models.Enums.UserStatus.Activo && u.GrupoId != null);
            // Área del empleado o la de su grupo (16-dic-2026): Users.AreaId puede
            // venir vacío o atrasado en los que entran por SAP, y el tiempo extra
            // ya contaba por el área del grupo. Mismo criterio que la lista de
            // empleados (Task #88).
            if (areasIds != null)
                q = q.Where(u => (u.AreaId.HasValue && areasIds.Contains(u.AreaId.Value)) ||
                                 (u.GrupoId != null && areasIds.Contains(u.Grupo!.AreaId)));

            return await q
                .Select(u => new EmpleadoLite { Id = u.Id, Nomina = u.Nomina, GrupoId = u.GrupoId, AreaId = u.AreaId })
                .ToListAsync();
        }

        private async Task<HashSet<DateOnly>> CargarDiasInhabilesAsync(DateOnly inicio, DateOnly fin)
        {
            var raw = await _db.DiasInhabiles
                .Where(d => d.FechaFinal >= inicio && d.FechaInicial <= fin)
                .Select(d => new { d.FechaInicial, d.FechaFinal })
                .ToListAsync();

            var set = new HashSet<DateOnly>();
            foreach (var d in raw)
            {
                for (var f = d.FechaInicial; f <= d.FechaFinal && f <= fin; f = f.AddDays(1))
                    if (f >= inicio) set.Add(f);
            }
            return set;
        }

        private static List<object> EmptyAusenciasAnuales() =>
            Enumerable.Range(1, 12).Select(mes => (object)new
            {
                mes,
                totalEmpleados = 0,
                turnosDisponibles = 0,
                vacacion = 0,
                reprogramacion = 0,
                festivoTrabajado = 0,
                permiso = 0,
                incapacidad = 0,
            }).ToList();

        private class EmpleadoLite
        {
            public int Id { get; set; }
            public int? Nomina { get; set; }
            public int? GrupoId { get; set; }
            public int? AreaId { get; set; }
        }
    }
}
