using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using tiempo_libre.Models;
using tiempo_libre.DTOs;
using tiempo_libre.Helpers;

namespace tiempo_libre.Services
{
    public class AsignacionAutomaticaService
    {
        private readonly FreeTimeDbContext _db;
        private readonly VacacionesService _vacacionesService;
        private readonly CalendarioGrupoService _calendarioService;
        private readonly AusenciaService _ausenciaService;
        private readonly ValidadorPorcentajeService _validadorPorcentaje;
        private readonly LimitePorcentajeService? _limites;
        private readonly ILogger<AsignacionAutomaticaService> _logger;

        /// <summary>
        /// Memoria de "¿este grupo admite otra ausencia este día?" durante la
        /// corrida. El servicio es scoped: vive lo que dura la petición.
        /// </summary>
        private readonly Dictionary<(int GrupoId, DateOnly Fecha), bool> _disponibilidadPorGrupoYFecha = new();

        // Semanas excluidas por defecto (Navidad y Año Nuevo)
        private static readonly List<int> SEMANAS_EXCLUIDAS_DEFAULT = new() { 51, 52, 1, 2 };
        
        // Máximo de días que se pueden asignar automáticamente
        private const int MAX_DIAS_AUTOMATICOS = 5;

        public AsignacionAutomaticaService(
            FreeTimeDbContext db,
            VacacionesService vacacionesService,
            CalendarioGrupoService calendarioService,
            AusenciaService ausenciaService,
            ValidadorPorcentajeService validadorPorcentaje,
            ILogger<AsignacionAutomaticaService> logger,
            LimitePorcentajeService? limites = null)
        {
            _limites = limites;
            _db = db;
            _vacacionesService = vacacionesService;
            _calendarioService = calendarioService;
            _ausenciaService = ausenciaService;
            _validadorPorcentaje = validadorPorcentaje;
            _logger = logger;
        }

        public async Task<ApiResponse<AsignacionAutomaticaResponse>> EjecutarAsignacionAutomaticaAsync(
            AsignacionAutomaticaRequest request,
            CancellationToken ct = default)
        {
            try
            {
                _logger.LogInformation("Iniciando asignación automática para año {Anio}", request.Anio);

                var response = new AsignacionAutomaticaResponse
                {
                    AnioAsignacion = request.Anio
                };

                // Un año que ya terminó no se programa: todas sus fechas ya pasaron.
                // (Validación nov-2026: el modal abría con el año vigente en vez del
                // que se preparaba y se podía correr la asignación del año en curso.)
                var hoy = DateOnly.FromDateTime(DateTime.Today);
                if (request.Anio < hoy.Year)
                {
                    return new ApiResponse<AsignacionAutomaticaResponse>(false, response,
                        $"{request.Anio} ya terminó: no se pueden asignar días por la empresa en fechas que ya pasaron.");
                }

                // Obtener empleados sindicalizados (con nómina)
                var empleados = await ObtenerEmpleadosSindicalizadosAsync(request.GrupoIds, ct);
                response.TotalEmpleadosProcesados = empleados.Count;

                if (!empleados.Any())
                {
                    return new ApiResponse<AsignacionAutomaticaResponse>(false, response,
                        "No se encontraron empleados sindicalizados para procesar.");
                }

                // Obtener semanas excluidas
                var semanasExcluidas = request.SemanasExcluidas?.Any() == true
                    ? request.SemanasExcluidas
                    : SEMANAS_EXCLUIDAS_DEFAULT;

                // Obtener días inhábiles del año
                var diasInhabiles = await ObtenerDiasInhabilesAsync(request.Anio, ct);

                // Último día de Semana Santa: es el mismo para toda la corrida.
                // Estaba dentro del ciclo por empleado —una consulta y una línea de
                // log por cada uno— aunque el resultado nunca cambia.
                var semanaSantaFechaFinal = await _db.DiasInhabiles
                    .Where(d => d.Detalles.Contains("Semana Santa") && d.FechaFinal.Year == request.Anio)
                    .OrderByDescending(d => d.FechaFinal)
                    .Select(d => (DateOnly?)d.FechaFinal)
                    .FirstOrDefaultAsync(ct);

                _logger.LogInformation("Semana Santa para año {Anio}: {Fecha}", request.Anio,
                    semanaSantaFechaFinal?.ToString() ?? "No encontrada");

                // Sin Semana Santa cargada, TODO el rol del año queda corrido
                // siete días: ObtenerTurnoParaFecha resta una semana a cada fecha
                // posterior a ella, y si no la encuentra no resta nada. Con el rol
                // corrido, "no asignar en día de descanso" revisa los días
                // equivocados y la programación entera cae en los descansos de la
                // gente. Es lo que le pasó al 32006327 en 2026: se le asignaron el
                // 29/09 y el 02/10, que son sus dos descansos, y hubo que
                // reprogramarlos uno por uno.
                //
                // Se corta la corrida en vez de avisar: un año mal asignado no se
                // deshace con un botón, se deshace reprogramando empleado por
                // empleado.
                if (semanaSantaFechaFinal == null)
                {
                    var motivoSinSemanaSanta =
                        $"No hay Semana Santa cargada para {request.Anio} en Días Inhábiles. " +
                        $"El rol de turnos se calcula restando una semana a las fechas posteriores a " +
                        $"Semana Santa; sin esos días, todo el rol de {request.Anio} queda corrido siete " +
                        $"días y la asignación caería en los descansos de los operadores. " +
                        $"Carga la Semana Santa de {request.Anio} antes de generar la programación anual.";
                    _logger.LogError("Asignación automática {Anio} cancelada: {Motivo}", request.Anio, motivoSinSemanaSanta);
                    return new ApiResponse<AsignacionAutomaticaResponse>(false, response, motivoSinSemanaSanta);
                }

                // El % que se puso en las fechas de arranque/paro se guarda como
                // capacidad por periodo (solo días por la empresa) antes de asignar.
                if (!request.SoloSimulacion)
                    await CrearCapacidadesDeVentanasAsync(request, response);

                // Re-ejecutar no duplica: a cada empleado se le cuentan los días de
                // empresa que ya tiene en el año y solo se le asigna lo que falte.
                var ctx = await PrepararContextoAsync(request.Anio, empleados, semanasExcluidas, diasInhabiles,
                    semanaSantaFechaFinal, request.VentanasPreferentes, ct);

                var reloj = System.Diagnostics.Stopwatch.StartNew();
                var procesados = 0;

                // Procesar cada empleado
                foreach (var empleado in empleados)
                {
                    // Si el navegador abortó el request (timeout del cliente), parar aquí:
                    // antes el bucle seguía corriendo horas contra SQL después del abort,
                    // saturando la instancia y tirando el resto de la aplicación.
                    ct.ThrowIfCancellationRequested();

                    var resultado = await ProcesarEmpleadoAsync(empleado, ctx);
                    if (resultado.YaTeniaTodos)
                    {
                        response.TotalEmpleadosAsignados++;
                        response.Advertencias.Add(
                            $"Empleado {empleado.FullName} ({empleado.Nomina}): ya tenía todos sus días por la empresa de {request.Anio}; se omitió.");
                        continue;
                    }
                    response.ResultadosPorEmpleado.Add(resultado);
                    if (resultado.AsignacionExitosa && resultado.Nota != null)
                        response.Advertencias.Add($"Empleado {empleado.FullName} ({empleado.Nomina}): {resultado.Nota}");
                    if (resultado.AsignacionExitosa && resultado.CompletaFaltantes)
                        response.Advertencias.Add(
                            $"Empleado {empleado.FullName} ({empleado.Nomina}): tenía días a medias; se le completaron {resultado.DiasAsignados}.");

                    // Traza de avance: sin esto, una corrida larga se ve idéntica a
                    // un proceso colgado. Cada 25 empleados se puede estimar cuánto
                    // falta mirando el log.
                    procesados++;
                    if (procesados % 25 == 0)
                    {
                        _logger.LogInformation(
                            "Asignación automática {Anio}: {Procesados}/{Total} empleados en {Segundos:F0} s ({PorEmpleado:F1} s/empleado)",
                            request.Anio, procesados, empleados.Count,
                            reloj.Elapsed.TotalSeconds,
                            reloj.Elapsed.TotalSeconds / procesados);
                    }

                    if (resultado.AsignacionExitosa)
                    {
                        response.TotalEmpleadosAsignados++;
                        response.TotalDiasAsignados += resultado.DiasAsignados;

                        // Guardar en base de datos si no es simulación
                        if (!request.SoloSimulacion)
                        {
                            await GuardarVacacionesAsignadasAsync(resultado);
                            // Sin esto el ChangeTracker acumula todo lo consultado durante
                            // la corrida y cada SaveChanges es más lento que el anterior.
                            _db.ChangeTracker.Clear();
                        }
                    }
                    else
                    {
                        response.Advertencias.Add($"Empleado {empleado.FullName} ({empleado.Nomina}): {resultado.MotivoFallo}");
                    }
                }

                var mensaje = request.SoloSimulacion 
                    ? "Simulación completada exitosamente" 
                    : "Asignación automática completada exitosamente";

                _logger.LogInformation("Asignación automática completada. Empleados procesados: {Total}, Asignados: {Asignados}", 
                    response.TotalEmpleadosProcesados, response.TotalEmpleadosAsignados);

                return new ApiResponse<AsignacionAutomaticaResponse>(true, response, mensaje);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // El cliente abortó: no hay a quién responderle. Se relanza para que
                // el pipeline registre el request como cancelado, no como error 400.
                _logger.LogWarning(
                    "Asignación automática para año {Anio} cancelada por el cliente; lo guardado hasta ahora se conserva y la re-ejecución omite a los ya asignados",
                    request.Anio);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error durante la asignación automática");
                return new ApiResponse<AsignacionAutomaticaResponse>(false, null, $"Error inesperado: {ex.Message}");
            }
        }

        private async Task<List<User>> ObtenerEmpleadosSindicalizadosAsync(List<int>? grupoIds, CancellationToken ct = default)
        {
            // Solo empleados ACTIVOS. Faltaba el filtro: las bajas y los suspendidos
            // entraban al proceso, contaban en "empleados procesados" y podían acabar
            // con días de empresa asignados para un año que no van a trabajar —además
            // de ocupar el cupo del grupo frente a sus compañeros. El resto de la app
            // (rol semanal, ausencias, plantilla del grupo) ya filtraba así.
            var query = _db.Users
                .AsNoTracking()
                .Include(u => u.Grupo)
                .ThenInclude(g => g.Area)
                .Where(u => u.Nomina.HasValue && u.GrupoId.HasValue && u.GrupoId > 0
                            && u.Status == tiempo_libre.Models.Enums.UserStatus.Activo);

            if (grupoIds?.Any() == true)
            {
                query = query.Where(u => u.GrupoId.HasValue && grupoIds.Contains(u.GrupoId.Value));
            }

            return await query.ToListAsync(ct);
        }

        private async Task<List<DateOnly>> ObtenerDiasInhabilesAsync(int anio, CancellationToken ct = default)
        {
            return await _db.DiasInhabiles
                .Where(d => d.Fecha.Year == anio)
                .Select(d => d.Fecha)
                .ToListAsync(ct);
        }

        /// <summary>
        /// Lo que no cambia durante la corrida y lo que se va actualizando en
        /// memoria conforme se asigna (ocupación de cada empleado y carga de cada
        /// grupo por semana).
        /// </summary>
        private sealed class ContextoAsignacion
        {
            public int Anio;
            public HashSet<int> SemanasExcluidas = new();
            public HashSet<DateOnly> Inhabiles = new();
            public DateOnly? SemanaSanta;
            public TablaNoLaborables NoLaborables = null!;
            public Dictionary<int, HashSet<DateOnly>> Ocupados = new();
            public Dictionary<int, int> DiasEmpresaExistentes = new();
            public Dictionary<(int GrupoId, int Semana), int> CargaPorGrupoSemana = new();
            public List<VentanaAsignacion> Ventanas = new();
            public Random Azar = new();
            /// <summary>
            /// Nunca se asigna un día de hoy o anterior: si se corre el año en curso
            /// (por error o para completar a alguien) los días caerían en fechas que
            /// ya pasaron y quedarían como vacaciones gozadas que nadie tomó.
            /// </summary>
            public DateOnly Hoy = DateOnly.FromDateTime(DateTime.Today);
        }

        private static readonly string[] TiposEmpresa = { "Automatica", "AsignadaAutomaticamente", "DiaEmpresaReprogramado" };

        private async Task<ContextoAsignacion> PrepararContextoAsync(
            int anio, List<User> empleados, List<int> semanasExcluidas, List<DateOnly> diasInhabiles,
            DateOnly? semanaSanta, List<VentanaAsignacion>? ventanas, CancellationToken ct)
        {
            var ini = new DateOnly(anio, 1, 1);
            var fin = new DateOnly(anio, 12, 31);
            var ctx = new ContextoAsignacion
            {
                Anio = anio,
                SemanasExcluidas = semanasExcluidas.ToHashSet(),
                Inhabiles = diasInhabiles.ToHashSet(),
                SemanaSanta = semanaSanta,
                Ventanas = (ventanas ?? new List<VentanaAsignacion>())
                    .Where(v => (v.AreaIds?.Count > 0 || v.GrupoIds?.Count > 0 || v.TodaLaPlanta) && v.FechaFin >= v.FechaInicio)
                    .ToList()
            };

            // Las capacidades "solo días asignados por la empresa" también marcan
            // prioridad: si Ingeniería subió el % de un área en ciertas fechas para
            // los días por la empresa, ahí es donde se cargan primero (nov-2026: el
            // cliente pidió que las dos secciones queden ligadas).
            try
            {
                if (await new LimitePorcentajeService(_db).TablaExisteAsync())
                {
                    // Las de un solo turno no: subirían la prioridad de toda el área en
                    // esas fechas aunque el % solo cambió para el grupo de ese turno. Las
                    // de todo el año tampoco: todo el año como prioridad no prioriza nada.
                    var capacidades = await _db.CapacidadesPorcentaje.AsNoTracking()
                        .Where(c => c.Activa && c.AplicaA == "Empresa" && c.Turno == null && c.Periodo != "Anio" &&
                                    c.FechaInicio <= fin && c.FechaFin >= ini)
                        .Select(c => new { c.FechaInicio, c.FechaFin, c.Alcance, c.AreaId, c.GrupoId, c.Motivo })
                        .ToListAsync(ct);
                    foreach (var c in capacidades)
                        ctx.Ventanas.Add(new VentanaAsignacion
                        {
                            FechaInicio = c.FechaInicio,
                            FechaFin = c.FechaFin,
                            AreaIds = c.Alcance == "Area" && c.AreaId.HasValue ? new List<int> { c.AreaId.Value } : new List<int>(),
                            GrupoIds = c.Alcance == "Grupo" && c.GrupoId.HasValue ? new List<int> { c.GrupoId.Value } : new List<int>(),
                            TodaLaPlanta = c.Alcance == "Planta",
                            Nombre = c.Motivo
                        });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No se pudieron leer las capacidades de empresa como prioridad; se sigue sin ellas");
            }
            ctx.Ventanas = ctx.Ventanas
                .GroupBy(v => (v.FechaInicio, v.FechaFin, v.TodaLaPlanta,
                               string.Join(",", (v.AreaIds ?? new()).OrderBy(x => x)),
                               string.Join(",", (v.GrupoIds ?? new()).OrderBy(x => x))))
                .Select(g => g.First())
                .OrderBy(v => v.FechaInicio)
                .ToList();

            var grupoIds = empleados.Where(e => e.GrupoId.HasValue).Select(e => e.GrupoId!.Value).Distinct().ToList();
            ctx.NoLaborables = await new CalendarioLaboralService(_db).PrecargarAsync(grupoIds);

            // Vacaciones activas del año de todos los grupos: ocupación de cada
            // empleado, carga de cada grupo por semana y días de empresa que ya tiene.
            var vacaciones = await _db.VacacionesProgramadas.AsNoTracking()
                .Where(v => v.EstadoVacacion == "Activa" && v.FechaVacacion >= ini && v.FechaVacacion <= fin &&
                            v.Empleado.GrupoId != null && grupoIds.Contains(v.Empleado.GrupoId.Value))
                .Select(v => new { v.EmpleadoId, v.FechaVacacion, v.TipoVacacion, GrupoId = v.Empleado.GrupoId!.Value })
                .ToListAsync(ct);
            foreach (var v in vacaciones)
            {
                Ocupar(ctx, v.EmpleadoId, v.FechaVacacion);
                var clave = (v.GrupoId, NumeroSemana(anio, v.FechaVacacion));
                ctx.CargaPorGrupoSemana[clave] = ctx.CargaPorGrupoSemana.GetValueOrDefault(clave) + 1;
                if (TiposEmpresa.Contains(v.TipoVacacion))
                    ctx.DiasEmpresaExistentes[v.EmpleadoId] = ctx.DiasEmpresaExistentes.GetValueOrDefault(v.EmpleadoId) + 1;
            }

            // Permisos e incapacidades del año: esos días la persona ya no está.
            var porNomina = empleados.Where(e => e.Nomina.HasValue)
                .GroupBy(e => e.Nomina!.Value).ToDictionary(g => g.Key, g => g.First().Id);
            var nominas = porNomina.Keys.ToList();
            var permisos = await _db.PermisosEIncapacidadesSAP.AsNoTracking()
                .Where(p => nominas.Contains(p.Nomina) && p.Desde <= fin && p.Hasta >= ini &&
                            (p.FechaSolicitud == null || p.EstadoSolicitud == "Aprobada") &&
                            (p.ClAbPre != 1100 || p.Dias == null || p.Dias > 0))
                .Select(p => new { p.Nomina, p.Desde, p.Hasta })
                .ToListAsync(ct);
            foreach (var p in permisos)
                for (var d = p.Desde < ini ? ini : p.Desde; d <= (p.Hasta > fin ? fin : p.Hasta); d = d.AddDays(1))
                    Ocupar(ctx, porNomina[p.Nomina], d);

            return ctx;
        }

        /// <summary>
        /// Cada fecha de arranque/paro con % se vuelve una capacidad por periodo
        /// del área, por día y solo para los días por la empresa (así la sección
        /// de fechas del modal y la de capacidad coinciden). Si el área ya tiene
        /// una capacidad para esos días se deja la que hay y se avisa.
        /// </summary>
        private async Task CrearCapacidadesDeVentanasAsync(AsignacionAutomaticaRequest request, AsignacionAutomaticaResponse response)
        {
            var conPorcentaje = (request.VentanasPreferentes ?? new List<VentanaAsignacion>())
                .Where(v => v.Porcentaje is > 0m && v.AreaIds?.Count > 0)
                .ToList();
            if (conPorcentaje.Count == 0) return;
            if (!await new LimitePorcentajeService(_db).TablaExisteAsync())
            {
                response.Advertencias.Add("No se guardó el % de las fechas de arranque/paro: falta correr Scripts/Migration_CapacidadesPorcentaje.sql.");
                return;
            }

            var nombres = await _db.Areas.ToDictionaryAsync(a => a.AreaId, a => a.NombreGeneral);
            foreach (var v in conPorcentaje)
            {
                var etiqueta = string.IsNullOrWhiteSpace(v.Nombre) ? $"{v.FechaInicio:dd/MM}–{v.FechaFin:dd/MM}" : v.Nombre!.Trim();
                if (v.Porcentaje > 100 || v.FechaFin < v.FechaInicio || v.FechaFin.DayNumber - v.FechaInicio.DayNumber > 30)
                {
                    response.Advertencias.Add($"Fechas \"{etiqueta}\": el % no se guardó (hasta 31 días seguidos y máximo 100%).");
                    continue;
                }
                foreach (var areaId in v.AreaIds.Distinct())
                {
                    var yaHay = await _db.CapacidadesPorcentaje.AnyAsync(c =>
                        c.Activa && c.Alcance == "Area" && c.AreaId == areaId && c.Periodo == "Dia" &&
                        (c.AplicaA == "Empresa" || c.AplicaA == "Ambos") &&
                        c.FechaInicio <= v.FechaFin && c.FechaFin >= v.FechaInicio);
                    if (yaHay)
                    {
                        response.Advertencias.Add($"{nombres.GetValueOrDefault(areaId)}: ya tenía capacidad en \"{etiqueta}\"; se dejó la que estaba.");
                        continue;
                    }
                    _db.CapacidadesPorcentaje.Add(new CapacidadPorcentaje
                    {
                        Alcance = "Area",
                        AreaId = areaId,
                        AplicaA = "Empresa",
                        Periodo = "Dia",
                        FechaInicio = v.FechaInicio,
                        FechaFin = v.FechaFin,
                        Porcentaje = Math.Round(v.Porcentaje!.Value, 2),
                        Motivo = $"Fechas de arranque/paro \"{etiqueta}\" (desde Programar días)",
                        Activa = true,
                        FechaCreacion = DateTime.Now
                    });
                }
            }
            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();
            _limites?.OlvidarCapacidades();
        }

        private static void Ocupar(ContextoAsignacion ctx, int empleadoId, DateOnly fecha)
        {
            if (!ctx.Ocupados.TryGetValue(empleadoId, out var set))
                ctx.Ocupados[empleadoId] = set = new HashSet<DateOnly>();
            set.Add(fecha);
        }

        /// <summary>Semana N del año: la del lunes que contiene el 1 de enero es la 1 (igual que ObtenerRangoSemana).</summary>
        private int NumeroSemana(int anio, DateOnly fecha)
        {
            var lunesSemana1 = ObtenerRangoSemana(anio, 1).FechaInicio;
            return (fecha.DayNumber - lunesSemana1.DayNumber) / 7 + 1;
        }

        private async Task<AsignacionEmpleadoResult> ProcesarEmpleadoAsync(User empleado, ContextoAsignacion ctx)
        {
            var resultado = new AsignacionEmpleadoResult
            {
                EmpleadoId = empleado.Id,
                NombreCompleto = empleado.FullName ?? "",
                Nomina = empleado.Nomina?.ToString() ?? "",
                GrupoId = empleado.GrupoId ?? 0,
                NombreGrupo = empleado.Grupo?.Rol ?? $"Grupo {empleado.GrupoId ?? 0}"
            };

            try
            {
                // Obtener días que le corresponden automáticamente
                var vacacionesResponse = await _vacacionesService.CalcularVacacionesPorEmpleadoAsync(empleado.Id, ctx.Anio);
                if (!vacacionesResponse.Success || vacacionesResponse.Data == null)
                {
                    resultado.MotivoFallo = "No se pudieron calcular las vacaciones del empleado";
                    return resultado;
                }

                resultado.DiasCorrespondientes = vacacionesResponse.Data.DiasAsignadosAutomaticamente;

                // Si no tiene días automáticos, saltar
                if (resultado.DiasCorrespondientes <= 0)
                {
                    resultado.MotivoFallo = "El empleado no tiene días de asignación automática";
                    return resultado;
                }

                // Solo lo que le falta: antes, a quien le habían quedado días a medias
                // (una corrida cortada, o una semana que no alcanzó) nunca se le
                // completaban, porque cualquier día automático lo saltaba.
                var corresponden = Math.Min(resultado.DiasCorrespondientes, MAX_DIAS_AUTOMATICOS);
                var faltan = corresponden - ctx.DiasEmpresaExistentes.GetValueOrDefault(empleado.Id);
                resultado.CompletaFaltantes = faltan < corresponden;
                if (faltan <= 0)
                {
                    resultado.YaTeniaTodos = true;
                    return resultado;
                }

                // Paro con días por la empresa (nov-2026): primero en esos sábados o
                // domingos, solo los que su rol trabajaba, del primero en adelante. Ahí no
                // hay % (la planta no abre) y no importa si el mes está excluido.
                var enParo = DiasDeParoConEmpresa(empleado, faltan, ctx);
                foreach (var d in enParo) Ocupar(ctx, empleado.Id, d.Fecha);
                var restantes = faltan - enParo.Count;

                // Lo que no cupo en los días de paro (o todo, si su unidad no tiene paro),
                // como siempre: días seguidos según su rol. Los días de paro no cuentan
                // para esto (son no laborables para la asignación normal).
                List<DiaVacacionAsignado>? secuencia = null;
                if (restantes > 0)
                {
                    secuencia = await BuscarSecuenciaAsync(empleado, restantes, ctx);
                    if (secuencia == null && enParo.Count == 0)
                    {
                        resultado.MotivoFallo =
                            $"No se encontraron {faltan} día(s) laborables seguidos en el grupo {resultado.NombreGrupo} " +
                            "(contando hasta la semana siguiente): todas las opciones quedaron llenas, excluidas o en descanso.";
                        return resultado;
                    }
                    if (secuencia == null)
                        resultado.Nota =
                            $"se le asignaron {enParo.Count} día(s) en los días de paro; los otros {restantes} no encontraron " +
                            $"{restantes} día(s) laborables seguidos (opciones llenas, excluidas o en descanso).";
                }

                var dias = enParo.Concat(secuencia ?? new List<DiaVacacionAsignado>()).OrderBy(d => d.Fecha).ToList();
                resultado.SemanaAsignada = NumeroSemana(ctx.Anio, dias[0].Fecha);
                resultado.DiasVacaciones = dias;
                resultado.DiasAsignados = dias.Count;
                resultado.AsignacionExitosa = dias.Count > 0;

                // Lo asignado ya ocupa: al empleado y a la carga de su grupo.
                foreach (var d in dias)
                {
                    Ocupar(ctx, empleado.Id, d.Fecha);
                    var clave = (empleado.GrupoId ?? 0, NumeroSemana(ctx.Anio, d.Fecha));
                    ctx.CargaPorGrupoSemana[clave] = ctx.CargaPorGrupoSemana.GetValueOrDefault(clave) + 1;
                }
                ctx.DiasEmpresaExistentes[empleado.Id] = ctx.DiasEmpresaExistentes.GetValueOrDefault(empleado.Id) + dias.Count;

                return resultado;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error procesando empleado {EmpleadoId}", empleado.Id);
                resultado.MotivoFallo = $"Error interno: {ex.Message}";
                return resultado;
            }
        }

        /// <summary>
        /// Días de "paro con días por la empresa" (Reglas de trabajo, nov-2026) en los
        /// que el empleado trabajaría según su rol, del primero del año en adelante,
        /// hasta completar los que le faltan. Si por rol descansa ese día, no se toca
        /// (queda descanso). Sin % de ausencia: la planta no abre y la idea es que
        /// esos días por la empresa se consuman ahí. No importan los meses excluidos:
        /// la regla ya dice las fechas. Nunca hoy ni días pasados.
        /// </summary>
        private List<DiaVacacionAsignado> DiasDeParoConEmpresa(User empleado, int cuantos, ContextoAsignacion ctx)
        {
            var lista = new List<DiaVacacionAsignado>();
            if (empleado.GrupoId is not int grupoId || cuantos <= 0) return lista;
            var rol = empleado.Grupo?.Rol ?? "";
            for (var d = new DateOnly(ctx.Anio, 1, 1); d.Year == ctx.Anio && lista.Count < cuantos; d = d.AddDays(1))
            {
                if (d.DayOfWeek != DayOfWeek.Saturday && d.DayOfWeek != DayOfWeek.Sunday) continue;
                if (d <= ctx.Hoy) continue;
                if (!ctx.NoLaborables.EsParoConDiasEmpresa(grupoId, d)) continue;
                if (ctx.Inhabiles.Contains(d)) continue;
                if (ctx.Ocupados.TryGetValue(empleado.Id, out var ocupados) && ocupados.Contains(d)) continue;
                var turno = ObtenerTurnoEmpleado(rol, d, ctx.SemanaSanta);
                if (TurnosHelper.EsDescanso(turno)) continue;
                lista.Add(new DiaVacacionAsignado
                {
                    Fecha = d,
                    TurnoOriginal = turno,
                    TipoVacacion = "Automatica",
                    EnParo = true
                });
            }
            return lista;
        }

        /// <summary>
        /// ¿El empleado trabaja ese día? No es inhábil, el rol no le da descanso, la
        /// regla dominical de su unidad no lo cierra y no está ya ausente
        /// (vacación, permiso o incapacidad).
        /// </summary>
        private bool EsDiaLaborable(User empleado, DateOnly fecha, ContextoAsignacion ctx, out string turno)
        {
            turno = "";
            if (ctx.Inhabiles.Contains(fecha)) return false;
            // Ningún paro (tampoco "el operador elige") recibe días por la empresa seguidos.
            if (ctx.NoLaborables.EsParo(empleado.GrupoId ?? 0, fecha)) return false;
            if (ctx.Ocupados.TryGetValue(empleado.Id, out var ocupados) && ocupados.Contains(fecha)) return false;
            turno = ObtenerTurnoEmpleado(empleado.Grupo?.Rol ?? "", fecha, ctx.SemanaSanta);
            return !TurnosHelper.EsDescanso(turno);
        }

        /// <summary>
        /// Busca los días seguidos (requerimiento de planeación 2027, punto 2): los
        /// siguientes días LABORABLES del empleado según su rol y las reglas, sin
        /// saltarse ninguno. Descansos, inhábiles y domingos no laborables no
        /// cuentan ni rompen la secuencia; si la semana no alcanza, sigue en la
        /// siguiente (hasta 14 días desde el primero). Si un día laborable de en
        /// medio está lleno por el porcentaje, esa opción se descarta en lugar de
        /// saltarlo, para no partir los días.
        ///
        /// Orden de las opciones: primero las fechas de arranque/paro elegidas para
        /// el área del empleado; luego las semanas del año de la menos cargada a la
        /// más cargada para su grupo (empate al azar), para no concentrar ausencias
        /// en las mismas fechas. Antes se tomaban semanas al azar y había que
        /// completar los días dentro de la misma semana.
        /// </summary>
        private async Task<List<DiaVacacionAsignado>?> BuscarSecuenciaAsync(User empleado, int dias, ContextoAsignacion ctx)
        {
            var anio = ctx.Anio;
            var inicioAnio = new DateOnly(anio, 1, 1);
            var finAnio = new DateOnly(anio, 12, 31);
            var grupoId = empleado.GrupoId ?? 0;
            var areaId = empleado.Grupo?.AreaId;

            var opciones = new List<(DateOnly Desde, DateOnly Hasta, VentanaAsignacion? Ventana)>();
            foreach (var v in ctx.Ventanas.Where(v => v.TodaLaPlanta ||
                                                      (areaId.HasValue && v.AreaIds.Contains(areaId.Value)) ||
                                                      v.GrupoIds.Contains(grupoId)))
            {
                var desde = v.FechaInicio < inicioAnio ? inicioAnio : v.FechaInicio;
                if (desde <= ctx.Hoy) desde = ctx.Hoy.AddDays(1);
                var hasta = v.FechaFin > finAnio ? finAnio : v.FechaFin;
                if (desde <= hasta) opciones.Add((desde, hasta, v));
            }

            var semanas = Enumerable.Range(1, 53)
                .Where(n => !ctx.SemanasExcluidas.Contains(n))
                .Select(n => ObtenerRangoSemana(anio, n))
                .Select(s => (s.NumeroSemana,
                    Desde: s.FechaInicio < inicioAnio ? inicioAnio : s.FechaInicio,
                    Hasta: s.FechaFin > finAnio ? finAnio : s.FechaFin))
                .Select(s => (s.NumeroSemana, Desde: s.Desde <= ctx.Hoy ? ctx.Hoy.AddDays(1) : s.Desde, s.Hasta))
                .Where(s => s.Desde <= s.Hasta && s.Desde.Year == anio)
                .OrderBy(s => ctx.CargaPorGrupoSemana.GetValueOrDefault((grupoId, s.NumeroSemana)))
                .ThenBy(_ => ctx.Azar.Next())
                .ToList();
            opciones.AddRange(semanas.Select(s => (s.Desde, s.Hasta, (VentanaAsignacion?)null)));

            foreach (var opcion in opciones)
            {
                for (var inicio = opcion.Desde; inicio <= opcion.Hasta; inicio = inicio.AddDays(1))
                {
                    if (!EsDiaLaborable(empleado, inicio, ctx, out _)) continue;
                    var secuencia = await ArmarSecuenciaAsync(empleado, inicio, dias, opcion.Ventana, ctx);
                    if (secuencia != null) return secuencia;
                }
            }
            return null;
        }

        private async Task<List<DiaVacacionAsignado>?> ArmarSecuenciaAsync(
            User empleado, DateOnly inicio, int dias, VentanaAsignacion? ventana, ContextoAsignacion ctx)
        {
            var elegidos = new List<(DateOnly Fecha, string Turno)>();
            var limite = inicio.AddDays(13);
            for (var d = inicio; d <= limite && elegidos.Count < dias; d = d.AddDays(1))
            {
                if (d.Year != ctx.Anio) return null;
                if (d <= ctx.Hoy) return null;
                if (!EsDiaLaborable(empleado, d, ctx, out var turno)) continue;

                // Un día que cae en semana excluida corta la opción, salvo que esté
                // dentro de la fecha de arranque/paro elegida para su área.
                var enVentana = ventana != null && d >= ventana.FechaInicio && d <= ventana.FechaFin;
                if (!enVentana && ctx.SemanasExcluidas.Contains(NumeroSemana(ctx.Anio, d))) return null;

                if (!await DiaDisponibleParaGrupoAsync(empleado, d)) return null;
                elegidos.Add((d, turno));
            }
            if (elegidos.Count < dias) return null;

            // Segunda revisión día por día con el cálculo completo (el porcentaje con
            // el empleado incluido queda en el resultado).
            var asignados = new List<DiaVacacionAsignado>();
            foreach (var (fecha, turno) in elegidos)
            {
                var validacion = await _ausenciaService.ValidarDisponibilidadDiaAsync(
                    new ValidacionDisponibilidadRequest { EmpleadoId = empleado.Id, Fecha = fecha, TipoVacacion = "Automatica" });
                if (!validacion.Success || validacion.Data?.DiaDisponible != true) return null;
                asignados.Add(new DiaVacacionAsignado
                {
                    Fecha = fecha,
                    TurnoOriginal = turno,
                    TipoVacacion = "Automatica",
                    PorcentajeAusenciaCalculado = validacion.Data.PorcentajeAusenciaConEmpleado
                });
            }
            return asignados;
        }

        /// <summary>
        /// ¿El grupo admite una ausencia más ese día?
        ///
        /// Se memoriza por (grupo, fecha) durante la corrida. La respuesta depende
        /// del grupo y del día, no del empleado; y cada validación cuesta media
        /// docena de consultas. La entrada se borra en cuanto se guardan días de
        /// esa fecha (ver GuardarVacacionesAsignadasAsync): ahí sí cambió la
        /// ocupación.
        /// </summary>
        private async Task<bool> DiaDisponibleParaGrupoAsync(User empleado, DateOnly fecha)
        {
            var grupoId = empleado.GrupoId ?? 0;
            var clave = (grupoId, fecha);

            if (_disponibilidadPorGrupoYFecha.TryGetValue(clave, out var cacheado))
                return cacheado;

            // Contra el límite de los días por la empresa (capacidad "Empresa" o "Ambos").
            var disponible = await _validadorPorcentaje.PuedeGrupoTenerAusencias(grupoId, 1, null, fecha, ContextoLimite.Empresa);

            _disponibilidadPorGrupoYFecha[clave] = disponible;
            return disponible;
        }

        private string ObtenerTurnoEmpleado(string rolGrupo, DateOnly fecha, DateOnly? semanaSantaFechaFinal)
        {
            // Usar TurnosHelper centralizado con Semana Santa
            if (string.IsNullOrEmpty(rolGrupo))
                return "1";

            return TurnosHelper.ObtenerTurnoParaFecha(rolGrupo, fecha, semanaSantaFechaFinal);
        }


        private SemanaCalendario ObtenerRangoSemana(int anio, int numeroSemana)
        {
            var calendar = CultureInfo.CurrentCulture.Calendar;
            var primerDiaAnio = new DateTime(anio, 1, 1);
            var diasParaSemana = (numeroSemana - 1) * 7;
            var fechaInicio = primerDiaAnio.AddDays(diasParaSemana);
            
            // Ajustar al lunes de la semana
            var diasHastaLunes = ((int)fechaInicio.DayOfWeek - 1 + 7) % 7;
            fechaInicio = fechaInicio.AddDays(-diasHastaLunes);
            
            var fechaFin = fechaInicio.AddDays(6);

            return new SemanaCalendario
            {
                NumeroSemana = numeroSemana,
                FechaInicio = DateOnly.FromDateTime(fechaInicio),
                FechaFin = DateOnly.FromDateTime(fechaFin)
            };
        }

        private async Task GuardarVacacionesAsignadasAsync(AsignacionEmpleadoResult resultado)
        {
            foreach (var dia in resultado.DiasVacaciones)
            {
                var vacacion = new VacacionesProgramadas
                {
                    EmpleadoId = resultado.EmpleadoId,
                    FechaVacacion = dia.Fecha,
                    TipoVacacion = dia.TipoVacacion,
                    OrigenAsignacion = "Automatica",
                    EstadoVacacion = "Activa",
                    PeriodoProgramacion = "ProgramacionAnual",
                    PuedeSerIntercambiada = false,
                    Observaciones = dia.EnParo
                        ? $"Asignación automática - Semana {NumeroSemana(dia.Fecha.Year, dia.Fecha)} (paro con días por la empresa)"
                        : $"Asignación automática - Semana {resultado.SemanaAsignada}" +
                          (resultado.CompletaFaltantes ? " (completa días faltantes)" : "")
                };

                _db.VacacionesProgramadas.Add(vacacion);

                // Ese día acaba de ocuparse un lugar más: lo memorizado dejó de ser
                // cierto para este grupo y, por el manning del área, también para
                // los demás grupos de la misma área en esa fecha. Se limpia la fecha
                // completa: es barato y no deja huecos.
                foreach (var clave in _disponibilidadPorGrupoYFecha.Keys.Where(k => k.Fecha == dia.Fecha).ToList())
                    _disponibilidadPorGrupoYFecha.Remove(clave);
            }

            // CancellationToken.None a propósito: si el cliente aborta justo aquí, es
            // preferible terminar de escribir los días completos de este empleado a
            // dejarlo con la semana a medias.
            await _db.SaveChangesAsync(CancellationToken.None);
        }

        public async Task<ApiResponse<VacacionesEmpleadoListResponse>> ObtenerVacacionesEmpleadoAsync(
            int empleadoId,
            VacacionesAsignadasRequest request)
        {
            try
            {
                // Obtener el empleado
                var empleado = await _db.Users
                    .Include(u => u.VacacionesPorAntiguedad)
                    .FirstOrDefaultAsync(u => u.Id == empleadoId);

                if (empleado == null)
                    return new ApiResponse<VacacionesEmpleadoListResponse>(false, null, "El empleado especificado no existe.");

                if (!empleado.Nomina.HasValue)
                    return new ApiResponse<VacacionesEmpleadoListResponse>(false, null, "El empleado no es un empleado sindicalizado.");

                // Determinar el año a consultar: usar AnioVigente de configuración si no se especifica
                int anio;
                if (request.Anio.HasValue)
                {
                    anio = request.Anio.Value;
                }
                else
                {
                    var configuracion = await _db.ConfiguracionVacaciones.FirstOrDefaultAsync();
                    anio = configuracion?.AnioVigente ?? DateTime.Now.Year;
                }

                // Construir query base para las vacaciones
                var query = _db.VacacionesProgramadas
                    .Where(v => v.EmpleadoId == empleadoId);

                // Filtrar por año si se especifica
                if (request.Anio.HasValue)
                {
                    query = query.Where(v => v.FechaVacacion.Year == anio);
                }

                // Filtrar por tipo de vacación
                if (!string.IsNullOrEmpty(request.TipoVacacion))
                {
                    query = query.Where(v => v.TipoVacacion == request.TipoVacacion);
                }

                // Filtrar por estado
                if (!string.IsNullOrEmpty(request.EstadoVacacion))
                {
                    query = query.Where(v => v.EstadoVacacion == request.EstadoVacacion);
                }

                var vacaciones = await query
                    .OrderBy(v => v.FechaVacacion)
                    .ToListAsync();

                // Calcular días disponibles usando el servicio de vacaciones
                var vacacionesCalculadas = await _vacacionesService.CalcularVacacionesPorEmpleadoAsync(empleadoId, anio);
                int diasDisponibles = 0;
                int diasAsignados = vacaciones.Count(v => v.EstadoVacacion == "Activa");

                if (vacacionesCalculadas.Success && vacacionesCalculadas.Data != null)
                {
                    diasDisponibles = vacacionesCalculadas.Data.TotalDias;
                }

                // Construir el resumen con la división de días según antigüedad
                var resumen = new VacacionesResumen
                {
                    // División de días disponibles según cálculo por antigüedad
                    DiasEmpresa = vacacionesCalculadas.Data?.DiasEmpresa ?? 0,
                    DiasAsignadosAutomaticamente = vacacionesCalculadas.Data?.DiasAsignadosAutomaticamente ?? 0,
                    DiasProgramables = vacacionesCalculadas.Data?.DiasProgramables ?? 0,
                    TotalDisponibles = diasDisponibles,

                    // Días ya asignados por tipo
                    AsignadasAutomaticamente = vacaciones.Count(v => v.TipoVacacion == "Automatica" && v.EstadoVacacion == "Activa"),
                    Anuales = vacaciones.Count(v => v.TipoVacacion == "Anual" && v.EstadoVacacion == "Activa"),
                    Reprogramaciones = vacaciones.Count(v => v.TipoVacacion == "Reprogramacion" && v.EstadoVacacion == "Activa"),
                    FestivosTrabajados = vacaciones.Count(v => v.TipoVacacion == "FestivoTrabajado" && v.EstadoVacacion == "Activa")
                };

                // PorAsignar excluye los 12 días de empresa (que son asignados automáticamente por la empresa)
                // Solo incluye días asignados automáticamente + días programables - días ya asignados
                int diasDisponiblesParaEmpleado = resumen.DiasAsignadosAutomaticamente + resumen.DiasProgramables;
                resumen.PorAsignar = Math.Max(0, diasDisponiblesParaEmpleado - diasAsignados);

                // Construir la lista detallada
                var detalles = vacaciones.Select(v => new VacacionDetalle
                {
                    Id = v.Id,
                    FechaVacacion = v.FechaVacacion,
                    TipoVacacion = v.TipoVacacion,
                    OrigenAsignacion = v.OrigenAsignacion,
                    EstadoVacacion = v.EstadoVacacion,
                    PeriodoProgramacion = v.PeriodoProgramacion,
                    FechaProgramacion = v.FechaProgramacion,
                    PuedeSerIntercambiada = v.PuedeSerIntercambiada,
                    Observaciones = v.Observaciones,
                    NumeroSemana = GetWeekNumber(v.FechaVacacion),
                    DiaSemana = v.FechaVacacion.DayOfWeek.ToString()
                }).ToList();

                var response = new VacacionesEmpleadoListResponse
                {
                    EmpleadoId = empleadoId,
                    NombreCompleto = empleado.FullName ?? "",
                    Nomina = empleado.Nomina?.ToString() ?? "",
                    Anio = anio,
                    TotalVacaciones = vacaciones.Count,
                    Resumen = resumen,
                    Vacaciones = detalles
                };

                return new ApiResponse<VacacionesEmpleadoListResponse>(true, response,
                    $"Se encontraron {vacaciones.Count} vacaciones para el empleado.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al obtener vacaciones del empleado {EmpleadoId}", empleadoId);
                return new ApiResponse<VacacionesEmpleadoListResponse>(false, null, $"Error inesperado: {ex.Message}");
            }
        }

        private static int GetWeekNumber(DateOnly date)
        {
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            var calendar = culture.Calendar;
            var calendarWeekRule = culture.DateTimeFormat.CalendarWeekRule;
            var firstDayOfWeek = culture.DateTimeFormat.FirstDayOfWeek;

            return calendar.GetWeekOfYear(date.ToDateTime(TimeOnly.MinValue), calendarWeekRule, firstDayOfWeek);
        }

        public async Task<ApiResponse<ResumenAsignacionAutomaticaResponse>> ObtenerResumenAsignacionAutomaticaAsync(
            int anio,
            List<int>? grupoIds = null)
        {
            try
            {
                _logger.LogInformation("Obteniendo resumen de asignación automática para año {Anio}", anio);

                var response = new ResumenAsignacionAutomaticaResponse
                {
                    Anio = anio
                };

                // Construir query base para vacaciones automáticas
                var queryVacaciones = _db.VacacionesProgramadas
                    .Include(v => v.Empleado)
                    .ThenInclude(e => e.Grupo)
                    .Where(v => v.FechaVacacion.Year == anio
                        && v.OrigenAsignacion == "Automatica"
                        && v.TipoVacacion == "Automatica"
                        && v.EstadoVacacion == "Activa");

                // Si se especifican grupos, filtrar
                if (grupoIds?.Any() == true)
                {
                    var empleadosDeGrupos = await _db.Users
                        .Where(u => u.GrupoId.HasValue && grupoIds.Contains(u.GrupoId.Value))
                        .Select(u => u.Id)
                        .ToListAsync();

                    queryVacaciones = queryVacaciones.Where(v => empleadosDeGrupos.Contains(v.EmpleadoId));
                }

                // Obtener todas las vacaciones asignadas automáticamente
                var vacacionesAsignadas = await queryVacaciones.ToListAsync();

                response.AsignacionRealizada = vacacionesAsignadas.Any();
                response.TotalVacacionesAsignadas = vacacionesAsignadas.Count;

                if (!response.AsignacionRealizada)
                {
                    // Si no hay asignación, obtener estadísticas de empleados elegibles
                    var empleadosElegibles = await ObtenerEmpleadosSindicalizadosAsync(grupoIds);
                    response.Estadisticas.TotalEmpleadosSindicalizados = empleadosElegibles.Count;
                    response.Estadisticas.EmpleadosSinAsignacion = empleadosElegibles.Count;

                    return new ApiResponse<ResumenAsignacionAutomaticaResponse>(true, response,
                        "No se ha realizado asignación automática para este año.");
                }

                // Obtener fecha de la última asignación (basándose en FechaProgramacion)
                var fechaAsignacion = vacacionesAsignadas
                    .OrderByDescending(v => v.FechaProgramacion)
                    .FirstOrDefault()?.FechaProgramacion;

                response.FechaUltimaAsignacion = fechaAsignacion;

                // Agrupar por empleado
                var empleadosConAsignacion = vacacionesAsignadas
                    .GroupBy(v => v.EmpleadoId)
                    .ToList();

                response.EmpleadosConAsignacion = empleadosConAsignacion.Count;

                // Resumen por grupos
                var resumenPorGrupos = vacacionesAsignadas
                    .Where(v => v.Empleado?.GrupoId != null && v.Empleado.Grupo != null)
                    .GroupBy(v => new { v.Empleado.GrupoId, v.Empleado.Grupo.Rol })
                    .Select(g => new ResumenAsignacionPorGrupo
                    {
                        GrupoId = g.Key.GrupoId ?? 0,
                        NombreGrupo = g.Key.Rol ?? $"Grupo {g.Key.GrupoId}",
                        EmpleadosAsignados = g.Select(v => v.EmpleadoId).Distinct().Count(),
                        TotalDiasAsignados = g.Count(),
                        PromedioDisPorEmpleado = (decimal)g.Count() / g.Select(v => v.EmpleadoId).Distinct().Count()
                    })
                    .OrderBy(r => r.GrupoId)
                    .ToList();

                response.ResumenPorGrupos = resumenPorGrupos;

                // Distribución por semanas
                var distribucionPorSemanas = vacacionesAsignadas
                    .GroupBy(v => GetWeekNumber(v.FechaVacacion))
                    .Select(g =>
                    {
                        var semana = ObtenerRangoSemana(anio, g.Key);
                        return new ResumenPorSemana
                        {
                            NumeroSemana = g.Key,
                            FechaInicio = semana.FechaInicio,
                            FechaFin = semana.FechaFin,
                            EmpleadosAsignados = g.Select(v => v.EmpleadoId).Distinct().Count(),
                            TotalDiasAsignados = g.Count()
                        };
                    })
                    .OrderBy(s => s.NumeroSemana)
                    .ToList();

                response.DistribucionPorSemanas = distribucionPorSemanas;

                // Estadísticas generales
                // Solo activos, igual que el proceso (que no asigna a las bajas).
                var totalEmpleadosSindicalizados = await _db.Users
                    .Where(u => u.Nomina.HasValue && u.GrupoId.HasValue && u.GrupoId > 0
                                && u.Status == tiempo_libre.Models.Enums.UserStatus.Activo)
                    .CountAsync();

                if (grupoIds?.Any() == true)
                {
                    totalEmpleadosSindicalizados = await _db.Users
                        .Where(u => u.Nomina.HasValue && u.GrupoId.HasValue && grupoIds.Contains(u.GrupoId.Value)
                                    && u.Status == tiempo_libre.Models.Enums.UserStatus.Activo)
                        .CountAsync();
                }

                response.Estadisticas = new EstadisticasGenerales
                {
                    TotalEmpleadosSindicalizados = totalEmpleadosSindicalizados,
                    EmpleadosConAsignacion = response.EmpleadosConAsignacion,
                    EmpleadosSinAsignacion = totalEmpleadosSindicalizados - response.EmpleadosConAsignacion,
                    PorcentajeCobertura = totalEmpleadosSindicalizados > 0
                        ? Math.Round((decimal)response.EmpleadosConAsignacion * 100 / totalEmpleadosSindicalizados, 2)
                        : 0,
                    PromedioDisPorEmpleado = response.EmpleadosConAsignacion > 0
                        ? response.TotalVacacionesAsignadas / response.EmpleadosConAsignacion
                        : 0
                };

                // Calcular días disponibles no asignados (esto requeriría más lógica compleja)
                // Por ahora lo dejamos en 0
                response.Estadisticas.TotalDiasDisponiblesNoAsignados = 0;

                _logger.LogInformation(
                    "Resumen obtenido. Año: {Anio}, Empleados asignados: {Empleados}, Total días: {Dias}",
                    anio, response.EmpleadosConAsignacion, response.TotalVacacionesAsignadas);

                return new ApiResponse<ResumenAsignacionAutomaticaResponse>(true, response,
                    $"Asignación automática encontrada: {response.TotalVacacionesAsignadas} días asignados a {response.EmpleadosConAsignacion} empleados.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al obtener resumen de asignación automática");
                return new ApiResponse<ResumenAsignacionAutomaticaResponse>(false, null, $"Error inesperado: {ex.Message}");
            }
        }


        public async Task<ApiResponse<EmpleadosSinAsignacionResponse>> ObtenerEmpleadosSinAsignacionAsync(
            int anio,
            List<int>? grupoIds = null,
            int? areaId = null)
        {
            try
            {
                _logger.LogInformation("Obteniendo empleados sin asignación automática para año {Anio}", anio);

                // Obtener empleados sindicalizados (con nómina y grupo)
                // Solo activos (15-dic-2026): quien se dio de baja —p. ej. desde el
                // cruce contra SAP— ya no va a recibir días y seguía saliendo aquí.
                var empleadosQuery = _db.Users
                    .Include(u => u.Grupo)
                    .ThenInclude(g => g!.Area)
                    .Where(u => u.Nomina.HasValue && u.GrupoId.HasValue && u.GrupoId > 0
                                && u.Status == tiempo_libre.Models.Enums.UserStatus.Activo);

                // Filtrar por área si se especifica
                if (areaId.HasValue)
                {
                    empleadosQuery = empleadosQuery.Where(u => u.Grupo!.AreaId == areaId.Value);
                }

                // Filtrar por grupos si se especifican
                if (grupoIds?.Any() == true)
                {
                    empleadosQuery = empleadosQuery.Where(u => u.GrupoId.HasValue && grupoIds.Contains(u.GrupoId.Value));
                }

                var empleadosSindicalizados = await empleadosQuery.ToListAsync();

                // Obtener vacaciones automáticas asignadas para el año
                var vacacionesAutomaticas = await _db.VacacionesProgramadas
                    .Where(v => v.FechaVacacion.Year == anio
                        && v.OrigenAsignacion == "Automatica"
                        && v.TipoVacacion == "Automatica"
                        && v.EstadoVacacion == "Activa")
                    .Select(v => v.EmpleadoId)
                    .Distinct()
                    .ToListAsync();

                // Identificar empleados sin asignación
                var empleadosSinAsignacion = empleadosSindicalizados
                    .Where(e => !vacacionesAutomaticas.Contains(e.Id))
                    .ToList();

                var empleadosSinAsignacionDto = new List<EmpleadoSinAsignacionDto>();
                var resumenMotivos = new ResumenPorMotivo();

                foreach (var empleado in empleadosSinAsignacion)
                {
                    // Obtener días que le corresponden
                    var vacacionesResponse = await _vacacionesService.CalcularVacacionesPorEmpleadoAsync(empleado.Id, anio);

                    var diasCorrespondientes = 0;
                    var diasAutomaticos = 0;
                    var diasProgramables = 0;

                    if (vacacionesResponse.Success && vacacionesResponse.Data != null)
                    {
                        diasCorrespondientes = vacacionesResponse.Data.DiasEmpresa;
                        diasAutomaticos = vacacionesResponse.Data.DiasAsignadosAutomaticamente;
                        diasProgramables = vacacionesResponse.Data.DiasProgramables;
                    }

                    var diasAsignados = await _db.VacacionesProgramadas
                        .CountAsync(v => v.EmpleadoId == empleado.Id
                            && v.FechaVacacion.Year == anio
                            && v.EstadoVacacion == "Activa");

                    // Determinar motivo de no asignación
                    var motivo = "Sin asignación automática";
                    if (!empleado.FechaIngreso.HasValue)
                        motivo = "Sin fecha de ingreso registrada";
                    else if (empleado.FechaIngreso.Value.Year == anio)
                        motivo = "Empleado nuevo (ingresó en el año actual)";
                    else if (!empleado.GrupoId.HasValue)
                        motivo = "Sin grupo asignado";
                    else if (diasAutomaticos <= 0)
                        motivo = "Sin días automáticos correspondientes";
                    else
                        motivo = "Pendiente de asignación";

                    // Contar motivos para el resumen
                    if (motivo.Contains("Sin fecha de ingreso") || motivo.Contains("nuevo"))
                        resumenMotivos.DiasInsuficientes++;
                    else if (motivo.Contains("Sin grupo"))
                        resumenMotivos.OtrosMotivos++;
                    else
                        resumenMotivos.SinTurnosDisponibles++;

                    var fechaIngreso = empleado.FechaIngreso?.ToDateTime(TimeOnly.MinValue);
                    var antiguedad = fechaIngreso.HasValue ? anio - fechaIngreso.Value.Year : 0;

                    empleadosSinAsignacionDto.Add(new EmpleadoSinAsignacionDto
                    {
                        EmpleadoId = empleado.Id,
                        NombreCompleto = empleado.FullName,
                        Nomina = empleado.Nomina?.ToString() ?? "",
                        Maquina = empleado.Maquina,
                        GrupoId = empleado.GrupoId ?? 0,
                        NombreGrupo = empleado.Grupo?.IdentificadorSAP ?? "Sin grupo",
                        AreaId = empleado.Grupo?.AreaId ?? 0,
                        NombreArea = empleado.Grupo?.Area?.NombreGeneral ?? "Sin área",
                        DiasCorrespondientes = diasCorrespondientes,
                        DiasAsignadosAutomaticamente = diasAutomaticos,
                        DiasProgramablesAnual = diasProgramables,
                        DiasYaAsignados = diasAsignados,
                        MotivoNoAsignacion = motivo,
                        TieneTurnosDisponibles = empleado.GrupoId.HasValue,
                        FechaIngreso = fechaIngreso,
                        AntiguedadAnios = antiguedad
                    });
                }

                var response = new EmpleadosSinAsignacionResponse
                {
                    Anio = anio,
                    TotalEmpleadosSinAsignacion = empleadosSinAsignacionDto.Count,
                    Empleados = empleadosSinAsignacionDto.OrderBy(e => e.NombreArea)
                        .ThenBy(e => e.NombreGrupo)
                        .ThenBy(e => e.NombreCompleto)
                        .ToList(),
                    ResumenMotivos = resumenMotivos,
                    FechaReporte = DateTime.Now
                };

                return new ApiResponse<EmpleadosSinAsignacionResponse>(true, response,
                    $"Se encontraron {response.TotalEmpleadosSinAsignacion} empleados sin asignación automática");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al obtener empleados sin asignación para año {Anio}", anio);
                return new ApiResponse<EmpleadosSinAsignacionResponse>(false, null, $"Error inesperado: {ex.Message}");
            }
        }

        public async Task<ApiResponse<ReversionAsignacionResponse>> RevertirAsignacionAutomaticaAsync(
            int anio,
            List<int>? grupoIds = null)
        {
            try
            {
                _logger.LogInformation("Iniciando reversión de asignación automática para año {Anio}", anio);

                var response = new ReversionAsignacionResponse
                {
                    Anio = anio,
                    GruposAfectados = grupoIds ?? new List<int>()
                };

                // Construir query base
                var query = _db.VacacionesProgramadas
                    .Where(v => v.FechaVacacion.Year == anio
                        && v.OrigenAsignacion == "Automatica"
                        && v.TipoVacacion == "Automatica");

                // Si se especifican grupos, filtrar por empleados de esos grupos
                if (grupoIds?.Any() == true)
                {
                    var empleadosDeGrupos = await _db.Users
                        .Where(u => u.GrupoId.HasValue && grupoIds.Contains(u.GrupoId.Value))
                        .Select(u => u.Id)
                        .ToListAsync();

                    query = query.Where(v => empleadosDeGrupos.Contains(v.EmpleadoId));
                }

                // Obtener las vacaciones a eliminar para el conteo
                var vacacionesAEliminar = await query.ToListAsync();
                response.TotalVacacionesEliminadas = vacacionesAEliminar.Count;

                if (vacacionesAEliminar.Count == 0)
                {
                    return new ApiResponse<ReversionAsignacionResponse>(false, response,
                        "No se encontraron vacaciones automáticas para revertir con los criterios especificados.");
                }

                // Agrupar por empleado para el resumen
                var resumenPorEmpleado = vacacionesAEliminar
                    .GroupBy(v => v.EmpleadoId)
                    .Select(g => new
                    {
                        EmpleadoId = g.Key,
                        CantidadDias = g.Count()
                    })
                    .ToList();

                response.EmpleadosAfectados = resumenPorEmpleado.Count;

                // Obtener información de los empleados para el detalle
                var empleadosIds = resumenPorEmpleado.Select(r => r.EmpleadoId).ToList();
                var empleados = await _db.Users
                    .Where(u => empleadosIds.Contains(u.Id))
                    .Select(u => new { u.Id, u.FullName, u.Nomina })
                    .ToListAsync();

                response.DetalleEmpleados = resumenPorEmpleado.Select(r =>
                {
                    var empleado = empleados.FirstOrDefault(e => e.Id == r.EmpleadoId);
                    return new EmpleadoReversionDetalle
                    {
                        EmpleadoId = r.EmpleadoId,
                        NombreCompleto = empleado?.FullName ?? "Desconocido",
                        Nomina = empleado?.Nomina?.ToString() ?? "",
                        DiasEliminados = r.CantidadDias
                    };
                }).ToList();

                // Eliminar las vacaciones
                _db.VacacionesProgramadas.RemoveRange(vacacionesAEliminar);
                await _db.SaveChangesAsync();

                _logger.LogWarning(
                    "Reversión completada. Año: {Anio}, Vacaciones eliminadas: {Total}, Empleados afectados: {Empleados}",
                    anio, response.TotalVacacionesEliminadas, response.EmpleadosAfectados);

                return new ApiResponse<ReversionAsignacionResponse>(true, response,
                    $"Se eliminaron {response.TotalVacacionesEliminadas} vacaciones automáticas de {response.EmpleadosAfectados} empleados.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error durante la reversión de asignación automática");
                return new ApiResponse<ReversionAsignacionResponse>(false, null, $"Error inesperado: {ex.Message}");
            }
        }

        public async Task<ApiResponse<VacacionesAsignadasMultipleResponse>> ObtenerVacacionesConFiltrosAsync(
            VacacionesAsignadasFiltroRequest request)
        {
            try
            {
                // Determinar año: usar AnioVigente de configuración si no se especifica
                int anio;
                if (request.Anio.HasValue)
                {
                    anio = request.Anio.Value;
                }
                else
                {
                    var configuracion = await _db.ConfiguracionVacaciones.FirstOrDefaultAsync();
                    anio = configuracion?.AnioVigente ?? DateTime.Now.Year;
                }

                var response = new VacacionesAsignadasMultipleResponse
                {
                    Anio = anio
                };

                // Construir query base
                var query = _db.Users
                    .Include(u => u.Area)
                    .Include(u => u.Grupo)
                    .Where(u => u.Nomina.HasValue && u.Status == tiempo_libre.Models.Enums.UserStatus.Activo);

                // Aplicar filtros
                if (request.EmpleadoId.HasValue)
                {
                    query = query.Where(u => u.Id == request.EmpleadoId.Value);
                }

                if (request.AreaId.HasValue)
                {
                    query = query.Where(u => u.AreaId == request.AreaId.Value);
                    var area = await _db.Areas.FirstOrDefaultAsync(a => a.AreaId == request.AreaId.Value);
                    response.AreaId = request.AreaId.Value;
                    response.NombreArea = area?.NombreGeneral;
                }

                if (request.GrupoId.HasValue)
                {
                    query = query.Where(u => u.GrupoId == request.GrupoId.Value);
                    var grupo = await _db.Grupos.FirstOrDefaultAsync(g => g.GrupoId == request.GrupoId.Value);
                    response.GrupoId = request.GrupoId.Value;
                    response.NombreGrupo = grupo != null ? $"{grupo.Rol} - {grupo.IdentificadorSAP}" : null;
                }

                var empleados = await query.ToListAsync();
                response.TotalEmpleados = empleados.Count;

                // Recopilar información detallada si se solicita
                if (request.IncluirDetalleEmpleado)
                {
                    foreach (var empleado in empleados)
                    {
                        var vacacionesEmpleado = await ObtenerVacacionesEmpleadoAsync(
                            empleado.Id,
                            new VacacionesAsignadasRequest
                            {
                                Anio = request.Anio,
                                TipoVacacion = request.TipoVacacion,
                                EstadoVacacion = request.EstadoVacacion
                            });

                        if (vacacionesEmpleado.Success && vacacionesEmpleado.Data != null)
                        {
                            response.EmpleadosDetalle.Add(vacacionesEmpleado.Data);
                        }
                    }
                }

                // Calcular resumen general
                var todasLasVacaciones = await _db.VacacionesProgramadas
                    .Where(v => empleados.Select(e => e.Id).Contains(v.EmpleadoId))
                    .Where(v => !request.Anio.HasValue || v.FechaVacacion.Year == request.Anio.Value)
                    .Where(v => string.IsNullOrEmpty(request.TipoVacacion) || v.TipoVacacion == request.TipoVacacion)
                    .Where(v => string.IsNullOrEmpty(request.EstadoVacacion) || v.EstadoVacacion == request.EstadoVacacion)
                    .ToListAsync();

                // Agrupar por tipo
                response.ResumenGeneral.AsignadasPorTipo = todasLasVacaciones
                    .GroupBy(v => v.TipoVacacion)
                    .ToDictionary(g => g.Key, g => g.Count());

                // Agrupar por estado
                response.ResumenGeneral.AsignadasPorEstado = todasLasVacaciones
                    .GroupBy(v => v.EstadoVacacion)
                    .ToDictionary(g => g.Key, g => g.Count());

                response.ResumenGeneral.TotalDiasAsignados = todasLasVacaciones.Count;

                // Calcular días disponibles totales
                int totalDisponibles = 0;
                foreach (var empleado in empleados)
                {
                    var calculo = await _vacacionesService.CalcularVacacionesPorEmpleadoAsync(
                        empleado.Id, anio);
                    if (calculo.Success && calculo.Data != null)
                    {
                        totalDisponibles += calculo.Data.TotalDias;
                    }
                }
                response.ResumenGeneral.TotalDiasDisponibles = totalDisponibles;
                response.ResumenGeneral.TotalDiasPendientes = totalDisponibles - response.ResumenGeneral.TotalDiasAsignados;

                // Resumen por área si se solicita
                if (request.IncluirResumenPorArea)
                {
                    response.ResumenAreas = await ObtenerResumenPorAreaAsync(empleados, todasLasVacaciones, anio);
                }

                // Resumen por grupo si se solicita
                if (request.IncluirResumenPorGrupo)
                {
                    response.ResumenGrupos = await ObtenerResumenPorGrupoAsync(empleados, todasLasVacaciones, anio);
                }

                return new ApiResponse<VacacionesAsignadasMultipleResponse>(true, response, null);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al obtener vacaciones con filtros");
                return new ApiResponse<VacacionesAsignadasMultipleResponse>(false, null, $"Error inesperado: {ex.Message}");
            }
        }

        private async Task<List<ResumenVacacionesPorArea>> ObtenerResumenPorAreaAsync(
            List<User> empleados, List<VacacionesProgramadas> vacaciones, int anio)
        {
            var resumenPorArea = new List<ResumenVacacionesPorArea>();

            var empleadosPorArea = empleados.GroupBy(e => e.AreaId);
            foreach (var grupo in empleadosPorArea)
            {
                if (!grupo.Key.HasValue) continue;

                var area = await _db.Areas.FirstOrDefaultAsync(a => a.AreaId == grupo.Key.Value);
                if (area == null) continue;

                var empleadosArea = grupo.ToList();
                var idsEmpleados = empleadosArea.Select(e => e.Id).ToList();
                var vacacionesArea = vacaciones.Where(v => idsEmpleados.Contains(v.EmpleadoId)).ToList();

                int totalDisponibles = 0;
                foreach (var empleado in empleadosArea)
                {
                    var calculo = await _vacacionesService.CalcularVacacionesPorEmpleadoAsync(empleado.Id, anio);
                    if (calculo.Success && calculo.Data != null)
                    {
                        totalDisponibles += calculo.Data.TotalDias;
                    }
                }

                resumenPorArea.Add(new ResumenVacacionesPorArea
                {
                    AreaId = area.AreaId,
                    NombreArea = area.NombreGeneral,
                    TotalEmpleados = empleadosArea.Count,
                    TotalDiasAsignados = vacacionesArea.Count,
                    TotalDiasPendientes = totalDisponibles - vacacionesArea.Count
                });
            }

            return resumenPorArea;
        }

        private async Task<List<ResumenVacacionesPorGrupo>> ObtenerResumenPorGrupoAsync(
            List<User> empleados, List<VacacionesProgramadas> vacaciones, int anio)
        {
            var resumenPorGrupo = new List<ResumenVacacionesPorGrupo>();

            var empleadosPorGrupo = empleados.GroupBy(e => e.GrupoId);
            foreach (var grupo in empleadosPorGrupo)
            {
                if (!grupo.Key.HasValue) continue;

                var grupoInfo = await _db.Grupos.FirstOrDefaultAsync(g => g.GrupoId == grupo.Key.Value);
                if (grupoInfo == null) continue;

                var empleadosGrupo = grupo.ToList();
                var idsEmpleados = empleadosGrupo.Select(e => e.Id).ToList();
                var vacacionesGrupo = vacaciones.Where(v => idsEmpleados.Contains(v.EmpleadoId)).ToList();

                int totalDisponibles = 0;
                foreach (var empleado in empleadosGrupo)
                {
                    var calculo = await _vacacionesService.CalcularVacacionesPorEmpleadoAsync(empleado.Id, anio);
                    if (calculo.Success && calculo.Data != null)
                    {
                        totalDisponibles += calculo.Data.TotalDias;
                    }
                }

                resumenPorGrupo.Add(new ResumenVacacionesPorGrupo
                {
                    GrupoId = grupoInfo.GrupoId,
                    NombreGrupo = $"{grupoInfo.Rol} - {grupoInfo.IdentificadorSAP}",
                    TotalEmpleados = empleadosGrupo.Count,
                    TotalDiasAsignados = vacacionesGrupo.Count,
                    TotalDiasPendientes = totalDisponibles - vacacionesGrupo.Count
                });
            }

            return resumenPorGrupo;
        }
    }
}
