using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using tiempo_libre.Models;
using tiempo_libre.DTOs;
using tiempo_libre.Models.Enums;
using tiempo_libre.Helpers;

namespace tiempo_libre.Services
{
    public class CalendarioGrupoService
    {
        private readonly FreeTimeDbContext _db;


        public CalendarioGrupoService(FreeTimeDbContext db)
        {
            _db = db;
        }

        public async Task<ApiResponse<CalendarioGrupoResponse>> ObtenerCalendarioGrupoAsync(int grupoId, DateTime fechaInicio, DateTime fechaFin)
        {
            // Validaciones
            if (grupoId <= 0)
                return new ApiResponse<CalendarioGrupoResponse>(false, null, "El grupoId debe ser un entero positivo.");
            
            if (fechaInicio >= fechaFin)
                return new ApiResponse<CalendarioGrupoResponse>(false, null, "La fechaInicio debe ser menor a la fechaFin.");
            
            if ((fechaFin - fechaInicio).TotalDays > 365)
                return new ApiResponse<CalendarioGrupoResponse>(false, null, "El rango de fechas no puede ser mayor a 365 días.");

            // Obtener el grupo
            var grupo = await _db.Grupos
                .Include(g => g.Area)
                .FirstOrDefaultAsync(g => g.GrupoId == grupoId);
            
            if (grupo == null)
                return new ApiResponse<CalendarioGrupoResponse>(false, null, "El grupo especificado no existe.");

            // Obtener la regla del grupo basada en la columna Rol usando TurnosHelper
            var reglaInfo = TurnosHelper.ParseRolGrupo(grupo.Rol);
            if (reglaInfo == null)
                return new ApiResponse<CalendarioGrupoResponse>(false, null, "No se pudo determinar la regla del grupo.");

            // Generar el calendario
            var calendario = await GenerarCalendarioAsync(fechaInicio, fechaFin, reglaInfo.Value.Regla, reglaInfo.Value.NumeroGrupo);
            await AplicarNoLaborablesAsync(calendario, grupoId, marcarIncidencia: false);

            var response = new CalendarioGrupoResponse
            {
                GrupoId = grupoId,
                NombreGrupo = grupo.Rol,
                Regla = reglaInfo.Value.Regla,
                FechaInicio = fechaInicio,
                FechaFin = fechaFin,
                Calendario = calendario
            };

            return new ApiResponse<CalendarioGrupoResponse>(true, response, null);
        }


        /// <summary>
        /// Domingos (o sábados) que una regla de la unidad organizativa deja no
        /// laborables: nadie trabaja, así que el turno queda en descanso. En el
        /// calendario del empleado además se marcan "NL" (sombreado y con aviso en
        /// la captura) cuando el día no trae ya otra incidencia (una vacación
        /// programada antes de la regla se sigue viendo).
        /// </summary>
        private async Task AplicarNoLaborablesAsync(List<CalendarioGrupoDiaDto> calendario, int grupoId, bool marcarIncidencia)
        {
            var tabla = await new CalendarioLaboralService(_db).PrecargarAsync(new[] { grupoId });
            foreach (var dia in calendario)
            {
                var motivo = tabla.Motivo(grupoId, DateOnly.FromDateTime(dia.Fecha));
                if (motivo == null) continue;
                dia.Turno = "D";
                dia.Tipo = TipoCalendarioExtensions.FromShortString("D").ToDescription();
                if (marcarIncidencia && string.IsNullOrEmpty(dia.Incidencia))
                {
                    dia.Incidencia = "NL";
                    dia.TipoIncidencia = motivo;
                }
            }
        }

        private async Task<List<CalendarioGrupoDiaDto>> GenerarCalendarioAsync(DateTime fechaInicio, DateTime fechaFin, string regla, int numeroGrupo)
        {
            var resultado = new List<CalendarioGrupoDiaDto>();

            if (!TurnosHelper.REGLAS.ContainsKey(regla))
                return resultado;

            // Buscar Semana Santa del año calendario, independientemente de si está visible en pantalla
            // Obtener todos los años en el rango de fechas para buscar Semana Santa en cada año
            var añoInicio = fechaInicio.Year;
            var añoFin = fechaFin.Year;

            // Get the LAST day (max FechaFinal) of Semana Santa in the year range
            var semanaSantaFechaFinal = await _db.DiasInhabiles
                .Where(d => d.Detalles.Contains("Semana Santa") &&
                           d.FechaFinal.Year >= añoInicio && d.FechaFinal.Year <= añoFin)
                .OrderByDescending(d => d.FechaFinal) // Get the LAST day of Semana Santa
                .Select(d => (DateOnly?)d.FechaFinal)
                .FirstOrDefaultAsync();

            Console.WriteLine($"[DEBUG] CalendarioGrupoService: Queried Semana Santa for years {añoInicio}-{añoFin}, found: {(semanaSantaFechaFinal.HasValue ? semanaSantaFechaFinal.Value.ToString("yyyy-MM-dd") : "NULL")}");

            // Normalizar fechas a medianoche para evitar problemas con componentes de tiempo
            var fechaInicioDate = fechaInicio.Date;
            var fechaFinDate = fechaFin.Date;

            // El rol se resuelve día por día con TurnosHelper: así este calendario
            // y el de cualquier otra vista aplican el mismo patrón, incluidos los
            // arranques agendados a futuro (p. ej. el rol que inicia en enero del
            // año que se está programando). Antes se proyectaba con el patrón
            // actual anclado a la fecha de referencia global y el año siguiente
            // salía distinto al que muestra el calendario anual de reglas.
            var rolGrupo = numeroGrupo <= 1 ? regla : $"{regla}_{numeroGrupo:00}";
            var fecha = fechaInicioDate;

            while (fecha <= fechaFinDate)
            {
                var turnoCode = TurnosHelper.ObtenerTurnoParaFecha(
                    rolGrupo, DateOnly.FromDateTime(fecha), semanaSantaFechaFinal);
                var tipoCalendario = TipoCalendarioExtensions.FromShortString(turnoCode);

                resultado.Add(new CalendarioGrupoDiaDto
                {
                    Fecha = fecha,
                    Turno = turnoCode,
                    Tipo = tipoCalendario.ToDescription()
                });

                fecha = fecha.AddDays(1);
            }

            return resultado;
        }

        public async Task<ApiResponse<CalendarioUsuarioResponse>> ObtenerCalendarioUsuarioAsync(int usuarioId, DateTime fechaInicio, DateTime fechaFin)
        {
            // Validaciones
            if (usuarioId <= 0)
                return new ApiResponse<CalendarioUsuarioResponse>(false, null, "El usuarioId debe ser un entero positivo.");

            if (fechaInicio >= fechaFin)
                return new ApiResponse<CalendarioUsuarioResponse>(false, null, "La fechaInicio debe ser menor a la fechaFin.");

            if ((fechaFin - fechaInicio).TotalDays > 365)
                return new ApiResponse<CalendarioUsuarioResponse>(false, null, "El rango de fechas no puede ser mayor a 365 días.");

            // Obtener el usuario con su grupo
            var usuario = await _db.Users
                .Include(u => u.Grupo)
                .ThenInclude(g => g.Area)
                .FirstOrDefaultAsync(u => u.Id == usuarioId);

            if (usuario == null)
                return new ApiResponse<CalendarioUsuarioResponse>(false, null, "El usuario especificado no existe.");

            if (!usuario.GrupoId.HasValue || usuario.Grupo == null)
                return new ApiResponse<CalendarioUsuarioResponse>(false, null, "El usuario no tiene un grupo asignado.");

            // Obtener la regla del grupo
            var reglaInfo = TurnosHelper.ParseRolGrupo(usuario.Grupo.Rol);
            if (reglaInfo == null)
                return new ApiResponse<CalendarioUsuarioResponse>(false, null, "No se pudo determinar la regla del grupo del usuario.");

            // Generar el calendario base con incidencias
            var calendario = await GenerarCalendarioConIncidenciasAsync(usuarioId, fechaInicio, fechaFin, reglaInfo.Value.Regla, reglaInfo.Value.NumeroGrupo);
            await AplicarNoLaborablesAsync(calendario, usuario.GrupoId.Value, marcarIncidencia: true);

            var response = new CalendarioUsuarioResponse
            {
                UsuarioId = usuarioId,
                NombreCompleto = usuario.FullName ?? "",
                GrupoId = usuario.GrupoId,
                NombreGrupo = usuario.Grupo.Rol,
                Regla = reglaInfo.Value.Regla,
                FechaInicio = fechaInicio,
                FechaFin = fechaFin,
                Calendario = calendario
            };

            return new ApiResponse<CalendarioUsuarioResponse>(true, response, null);
        }

        public async Task<ApiResponse<CalendarioGrupoResponse>> ObtenerCalendarioGrupoConIncidenciasAsync(int grupoId, DateTime fechaInicio, DateTime fechaFin)
        {
            // Reutilizar la lógica base pero agregando incidencias
            var responseBase = await ObtenerCalendarioGrupoAsync(grupoId, fechaInicio, fechaFin);
            if (!responseBase.Success || responseBase.Data == null)
                return responseBase;

            // Obtener usuarios del grupo
            var usuariosDelGrupo = await _db.Users
                .Where(u => u.GrupoId == grupoId)
                .Select(u => u.Id)
                .ToListAsync();

            if (!usuariosDelGrupo.Any())
                return responseBase; // Sin usuarios, devolver calendario base

            // Agregar incidencias al calendario (consolidadas del grupo)
            var calendarioConIncidencias = await AgregarIncidenciasGrupoAsync(
                responseBase.Data.Calendario, usuariosDelGrupo, fechaInicio, fechaFin);

            responseBase.Data.Calendario = calendarioConIncidencias;
            return responseBase;
        }

        private async Task<List<CalendarioGrupoDiaDto>> GenerarCalendarioConIncidenciasAsync(
            int usuarioId, DateTime fechaInicio, DateTime fechaFin, string regla, int numeroGrupo)
        {
            // Generar calendario base
            var calendarioBase = await GenerarCalendarioAsync(fechaInicio, fechaFin, regla, numeroGrupo);

            // Obtener incidencias del usuario
            var fechaInicioOnly = DateOnly.FromDateTime(fechaInicio);
            var fechaFinOnly = DateOnly.FromDateTime(fechaFin);

            var vacaciones = await _db.VacacionesProgramadas
                .Where(v => v.EmpleadoId == usuarioId &&
                           v.FechaVacacion >= fechaInicioOnly && v.FechaVacacion <= fechaFinOnly &&
                           v.EstadoVacacion == "Activa")
                .ToListAsync();

            var incidencias = await _db.IncidenciasOPermisos
                .Where(i => i.IdUsuarioEmpleado == usuarioId &&
                           i.Fecha >= fechaInicioOnly && i.Fecha <= fechaFinOnly)
                .ToListAsync();

            // Permisos/incapacidades de SAP del usuario en el rango. Incluye los
            // registros de extensión manual (Punto 6) y respeta solicitudes
            // (FechaSolicitud != null implica que solo se pinta si está aprobada).
            var nominaUsuario = await _db.Users
                .Where(u => u.Id == usuarioId)
                .Select(u => u.Nomina)
                .FirstOrDefaultAsync();

            var permisosSap = nominaUsuario.HasValue
                ? await _db.PermisosEIncapacidadesSAP
                    .Where(p => p.Nomina == nominaUsuario.Value &&
                                p.Hasta >= fechaInicioOnly && p.Desde <= fechaFinOnly &&
                                (p.FechaSolicitud == null || p.EstadoSolicitud == "Aprobada"))
                    .OrderByDescending(p => p.FechaRegistro)
                    .ThenByDescending(p => p.Id)
                    .ToListAsync()
                : new List<PermisosEIncapacidadesSAP>();

            var diasInhabiles = await _db.DiasInhabiles
                .Where(d => d.Fecha >= fechaInicioOnly && d.Fecha <= fechaFinOnly)
                .ToListAsync();

            // Lo que la app movió o canceló, y cuándo: una fila 1100 del Excel que
            // llegó ANTES de ese cambio ya no vale para ese día (manda lo más
            // reciente, igual que en el rol semanal).
            var cambiosApp = await CambiosAppVsExcel.ObtenerAsync(
                _db, new[] { usuarioId }, fechaInicioOnly, fechaFinOnly);
            // Días del Excel retenidos por pasarse de la antigüedad: no se pintan.
            var retenidosSap = await RetencionesSap.NoCuentanAsync(_db, fechaInicioOnly, fechaFinOnly);

            // Aplicar incidencias al calendario
            foreach (var dia in calendarioBase)
            {
                var fechaDia = DateOnly.FromDateTime(dia.Fecha);

                // El permiso/incapacidad que reporta SAP manda sobre lo que la app
                // tenga programado ese día: es lo que nómina va a pagar.
                //
                // Antes las vacaciones se evaluaban primero y hacían 'continue', así
                // que un festivo trabajado programado (VacacionesProgramadas con
                // TipoVacacion = "FestivoTrabajado") tapaba por completo un permiso
                // sin goce reportado por SAP para el mismo día, y el calendario lo
                // pintaba como "Festivo trabajado". El rol semanal sí daba prioridad
                // al permiso, así que las dos pantallas se contradecían.
                //
                // Se excluye ClAbPre 1100 (vacación): de eso la app lleva su propio
                // registro en VacacionesProgramadas, con el tipo de vacación que SAP
                // no distingue (automática, anual, reprogramación, festivo trabajado).
                var permisoSap = permisosSap.FirstOrDefault(p =>
                    fechaDia >= p.Desde && fechaDia <= p.Hasta && p.ClAbPre != 1100);
                if (permisoSap != null)
                {
                    dia.Incidencia = "I";
                    dia.TipoIncidencia = !string.IsNullOrEmpty(permisoSap.ClaseAbsentismo)
                        ? permisoSap.ClaseAbsentismo
                        : (permisoSap.ClAbPre?.ToString() ?? "Permiso");
                    continue;
                }

                // Verificar vacaciones
                var vacacion = vacaciones.FirstOrDefault(v => v.FechaVacacion == fechaDia);
                if (vacacion != null)
                {
                    dia.Incidencia = "V";
                    dia.TipoIncidencia = vacacion.TipoVacacion.ToLower();
                    continue;
                }

                // Vacación que reporta SAP (1100) y que la app no tiene en
                // VacacionesProgramadas: el Excel manda, el día se pinta V.
                // Es el caso de la reprogramación capturada directo en SAP —
                // sin esto, el día nuevo que traía el Excel quedaba invisible.
                // Dias == 0 significa que SAP la dejó sin efecto; no se pinta.
                var vacacionSap = permisosSap.FirstOrDefault(p =>
                    fechaDia >= p.Desde && fechaDia <= p.Hasta &&
                    p.ClAbPre == 1100 && (p.Dias == null || p.Dias > 0) &&
                    // El día de empresa del 32813149 se movió del 12/10 al 20/09 y
                    // aquí seguía saliendo la V del 12/10 porque el Excel aún la
                    // traía. Si la app quitó ese día después de que llegó la fila,
                    // la fila ya no manda.
                    !cambiosApp.AppQuitoDespuesDe(usuarioId, fechaDia, p.FechaRegistro) &&
                    !retenidosSap.Contains((p.Nomina, fechaDia)));
                if (vacacionSap != null)
                {
                    dia.Incidencia = "V";
                    dia.TipoIncidencia = "anual";
                    continue;
                }

                // Verificar incidencias/permisos
                var incidencia = incidencias.FirstOrDefault(i => i.Fecha == fechaDia);
                if (incidencia != null)
                {
                    dia.Incidencia = "I";
                    dia.TipoIncidencia = incidencia.TiposDeIncedencia.ToString();
                    continue;
                }

                // Verificar días inhábiles
                var diaInhabil = diasInhabiles.FirstOrDefault(d => d.Fecha == fechaDia);
                if (diaInhabil != null)
                {
                    dia.Incidencia = "DI";
                    dia.TipoIncidencia = "dia inhabil";
                }
            }

            return calendarioBase;
        }

        private async Task<List<CalendarioGrupoDiaDto>> AgregarIncidenciasGrupoAsync(
            List<CalendarioGrupoDiaDto> calendarioBase, List<int> usuarioIds, DateTime fechaInicio, DateTime fechaFin)
        {
            var fechaInicioOnly = DateOnly.FromDateTime(fechaInicio);
            var fechaFinOnly = DateOnly.FromDateTime(fechaFin);

            // Obtener todas las incidencias del grupo en el rango de fechas
            var vacaciones = await _db.VacacionesProgramadas
                .Where(v => usuarioIds.Contains(v.EmpleadoId) &&
                           v.FechaVacacion >= fechaInicioOnly && v.FechaVacacion <= fechaFinOnly &&
                           v.EstadoVacacion == "Activa")
                .GroupBy(v => v.FechaVacacion)
                .Select(g => new { Fecha = g.Key, Count = g.Count() })
                .ToListAsync();

            var incidencias = await _db.IncidenciasOPermisos
                .Where(i => usuarioIds.Contains(i.IdUsuarioEmpleado) &&
                           i.Fecha >= fechaInicioOnly && i.Fecha <= fechaFinOnly)
                .GroupBy(i => i.Fecha)
                .Select(g => new { Fecha = g.Key, Count = g.Count() })
                .ToListAsync();

            var diasInhabiles = await _db.DiasInhabiles
                .Where(d => d.Fecha >= fechaInicioOnly && d.Fecha <= fechaFinOnly)
                .ToListAsync();

            // Aplicar incidencias al calendario
            foreach (var dia in calendarioBase)
            {
                var fechaDia = DateOnly.FromDateTime(dia.Fecha);

                // Verificar días inhábiles (prioridad más alta)
                var diaInhabil = diasInhabiles.FirstOrDefault(d => d.Fecha == fechaDia);
                if (diaInhabil != null)
                {
                    dia.Incidencia = "DI";
                    dia.TipoIncidencia = "dia inhabil";
                    continue;
                }

                // Verificar vacaciones
                var vacacion = vacaciones.FirstOrDefault(v => v.Fecha == fechaDia);
                if (vacacion != null)
                {
                    dia.Incidencia = vacacion.Count > 1 ? $"V({vacacion.Count})" : "V";
                    dia.TipoIncidencia = "vacacion";
                    continue;
                }

                // Verificar incidencias/permisos
                var incidencia = incidencias.FirstOrDefault(i => i.Fecha == fechaDia);
                if (incidencia != null)
                {
                    dia.Incidencia = incidencia.Count > 1 ? $"I({incidencia.Count})" : "I";
                    dia.TipoIncidencia = "incidencia";
                }
            }

            return calendarioBase;
        }

        /// <summary>
        /// ¿De dónde viene la marca de un día? (2-dic-2026). Junta TODO lo que la
        /// app tiene registrado para el empleado en esa fecha —vacaciones (también
        /// las canceladas), permisos e incapacidades (del Excel de SAP o capturados
        /// a mano en la app), reprogramaciones que salen de ese día o llegan a él,
        /// días retenidos y día inhábil— con quién y cuándo lo registró, y señala
        /// cuál es el que pinta el calendario. Solo lee.
        ///
        /// Caso que lo motivó: una "V" y una "S" el 1-dic que no estaban en las
        /// vacaciones del operador, ni en reprogramaciones, ni en el archivo de SAP.
        /// Un permiso capturado con "Registrar Permiso/Incapacidad" (clase 1100
        /// Vacación o 2123 Suspensión) pinta la letra y no deja rastro en ninguna
        /// de esas tres pantallas.
        /// </summary>
        public async Task<ApiResponse<OrigenDiaResponse>> ObtenerOrigenDiaAsync(int usuarioId, DateOnly fecha)
        {
            var usuario = await _db.Users
                .Where(u => u.Id == usuarioId)
                .Select(u => new { u.Id, u.Nomina, u.FullName })
                .FirstOrDefaultAsync();
            if (usuario == null)
                return new ApiResponse<OrigenDiaResponse>(false, null, "El usuario especificado no existe.");

            var registros = new List<OrigenDiaRegistroDto>();
            // Quién registró cada cosa: se resuelve al final, en una sola consulta.
            var autores = new List<(OrigenDiaRegistroDto Registro, int? UsuarioId)>();
            void Agregar(OrigenDiaRegistroDto r, int? autorId)
            {
                registros.Add(r);
                autores.Add((r, autorId));
            }
            static string D(DateOnly f) => f.ToString("dd/MM/yyyy");

            // 1) Vacaciones de la app en ese día, en cualquier estado.
            var vacaciones = await _db.VacacionesProgramadas
                .Where(v => v.EmpleadoId == usuarioId && v.FechaVacacion == fecha)
                .OrderByDescending(v => v.CreatedAt)
                .ToListAsync();
            foreach (var v in vacaciones)
            {
                Agregar(new OrigenDiaRegistroDto
                {
                    Id = v.Id,
                    Fuente = "Vacación en la app",
                    Descripcion = $"Tipo {v.TipoVacacion}" +
                        (string.IsNullOrEmpty(v.PeriodoProgramacion) ? "" : $", periodo {v.PeriodoProgramacion}"),
                    Origen = v.OrigenAsignacion == "Automatica" ? "Asignación automática" : $"Asignación {v.OrigenAsignacion}",
                    Estado = v.EstadoVacacion,
                    Vigente = v.EstadoVacacion == "Activa",
                    FechaRegistro = v.CreatedAt,
                    Observaciones = v.Observaciones
                }, v.CreatedBy);
            }

            // 2) Permisos e incapacidades que cubren ese día (Excel de SAP o app).
            var permisos = usuario.Nomina.HasValue
                ? await _db.PermisosEIncapacidadesSAP
                    .Where(p => p.Nomina == usuario.Nomina.Value && p.Desde <= fecha && p.Hasta >= fecha)
                    .OrderByDescending(p => p.FechaRegistro)
                    .ThenByDescending(p => p.Id)
                    .ToListAsync()
                : new List<PermisosEIncapacidadesSAP>();
            var registroDePermiso = new Dictionary<int, OrigenDiaRegistroDto>();
            foreach (var p in permisos)
            {
                var esSolicitud = p.FechaSolicitud != null;
                var sinEfecto = p.ClAbPre == 1100 && p.Dias == 0;
                var r = new OrigenDiaRegistroDto
                {
                    Id = p.Id,
                    Fuente = p.ClAbPre == 1100 ? "Vacación registrada como permiso" : "Permiso o incapacidad",
                    Descripcion = $"{(string.IsNullOrWhiteSpace(p.ClaseAbsentismo) ? "Sin descripción" : p.ClaseAbsentismo)} (clase {p.ClAbPre}), " +
                        $"del {D(p.Desde)} al {D(p.Hasta)}, días: {p.Dias?.ToString() ?? "s/d"}",
                    Origen = esSolicitud ? "Solicitud de permiso en la app"
                        : p.EsRegistroManual ? "Capturado a mano en la app"
                        : "Archivo de SAP",
                    Estado = esSolicitud ? (p.EstadoSolicitud ?? "Sin estado")
                        : sinEfecto ? "Sin efecto (0 días)"
                        : "Vigente",
                    Vigente = (!esSolicitud || p.EstadoSolicitud == "Aprobada") && !sinEfecto,
                    FechaRegistro = p.FechaRegistro,
                    Observaciones = p.Observaciones
                };
                registroDePermiso[p.Id] = r;
                Agregar(r, p.UsuarioRegistraId ?? p.DelegadoSolicitanteId);
            }

            // 3) Reprogramaciones que salen de ese día o llegan a él.
            void AgregarMovimiento(int id, string fuente, DateOnly de, DateOnly a, string estado,
                DateTime cuando, int? solicitoId, string? nota)
            {
                Agregar(new OrigenDiaRegistroDto
                {
                    Id = id,
                    Fuente = fuente,
                    Descripcion = $"Del {D(de)} al {D(a)}" + (a == fecha ? " (llega a este día)" : " (sale de este día)"),
                    Origen = "Solicitud en la app",
                    Estado = estado,
                    Vigente = estado == "Aprobada",
                    FechaRegistro = cuando,
                    Observaciones = nota
                }, solicitoId);
            }

            foreach (var s in await _db.SolicitudesReprogramacion
                .Where(s => s.EmpleadoId == usuarioId && (s.FechaNuevaSolicitada == fecha || s.FechaOriginalGuardada == fecha))
                .ToListAsync())
                AgregarMovimiento(s.Id, "Reprogramación", s.FechaOriginalGuardada, s.FechaNuevaSolicitada,
                    s.EstadoSolicitud, s.FechaSolicitud, s.SolicitadoPorId, s.ObservacionesEmpleado ?? s.MotivoRechazo);

            foreach (var s in await _db.SolicitudesReprogramacionPostIncapacidad
                .Where(s => s.EmpleadoId == usuarioId && (s.FechaNueva == fecha || s.FechaOriginal == fecha))
                .ToListAsync())
                AgregarMovimiento(s.Id, "Reprogramación post-incapacidad", s.FechaOriginal, s.FechaNueva,
                    s.EstadoSolicitud, s.FechaSolicitud, s.SolicitadoPorId, s.Motivo);

            foreach (var s in await _db.SolicitudesReprogramacionDiaEmpresa
                .Where(s => s.EmpleadoId == usuarioId && (s.FechaNueva == fecha || s.FechaOriginal == fecha))
                .ToListAsync())
                AgregarMovimiento(s.Id, "Reprogramación de día por la empresa", s.FechaOriginal, s.FechaNueva,
                    s.EstadoSolicitud, s.FechaSolicitud, s.SolicitadoPorId, s.Justificacion ?? s.MotivoTipo);

            foreach (var s in await _db.SolicitudesVacacionLaborada
                .Where(s => s.EmpleadoId == usuarioId && (s.FechaNueva == fecha || s.FechaOriginal == fecha))
                .ToListAsync())
                AgregarMovimiento(s.Id, "Vacación laborada", s.FechaOriginal, s.FechaNueva,
                    s.EstadoSolicitud, s.FechaSolicitud, s.SolicitadoPorId, s.Motivo);

            foreach (var s in await _db.SolicitudesFestivosTrabajados
                .Where(s => s.EmpleadoId == usuarioId && (s.FechaNuevaSolicitada == fecha || s.FestivoOriginal == fecha))
                .ToListAsync())
                AgregarMovimiento(s.Id, "Festivo trabajado", s.FestivoOriginal, s.FechaNuevaSolicitada,
                    s.EstadoSolicitud, s.FechaSolicitud, s.SolicitadoPorId, s.Motivo);

            // 4) Incidencias del esquema anterior.
            var incidencias = await _db.IncidenciasOPermisos
                .Where(i => i.IdUsuarioEmpleado == usuarioId && i.Fecha == fecha)
                .OrderByDescending(i => i.FechaRegistro)
                .ToListAsync();
            var registroDeIncidencia = new Dictionary<int, OrigenDiaRegistroDto>();
            foreach (var i in incidencias)
            {
                var r = new OrigenDiaRegistroDto
                {
                    Id = i.Id,
                    Fuente = "Incidencia capturada en la app",
                    Descripcion = $"{i.TiposDeIncedencia}, del {D(i.FechaInicial)} al {D(i.FechaFinal)}",
                    Origen = "Capturado a mano en la app",
                    Estado = "Vigente",
                    Vigente = true,
                    FechaRegistro = i.FechaRegistro,
                    Observaciones = i.Detalles
                };
                registroDeIncidencia[i.Id] = r;
                Agregar(r, i.IdUsuarioAutoiza);
            }

            // 5) Día que llegó en el Excel y quedó retenido por antigüedad. La
            // tabla puede no existir todavía en un servidor sin ese script.
            try
            {
                foreach (var x in await _db.VacacionesRetenidasSAP
                    .Where(x => x.EmpleadoId == usuarioId && x.Fecha == fecha)
                    .ToListAsync())
                {
                    Agregar(new OrigenDiaRegistroDto
                    {
                        Id = x.Id,
                        Fuente = "Vacación del archivo de SAP retenida",
                        Descripcion = $"Le corresponden {x.Corresponden} y ya tenía {x.YaTenia}",
                        Origen = "Archivo de SAP",
                        Estado = x.Estado,
                        Vigente = false,
                        FechaRegistro = x.FechaCargaExcel,
                        Observaciones = x.Nota
                    }, x.ResueltoPorId);
                }
            }
            catch (Exception)
            {
                // Sin la tabla no hay retenidos que reportar.
            }

            // 6) Día inhábil.
            var inhabiles = await _db.DiasInhabiles.Where(d => d.Fecha == fecha).ToListAsync();
            var registroDeInhabil = new List<OrigenDiaRegistroDto>();
            foreach (var d in inhabiles)
            {
                var r = new OrigenDiaRegistroDto
                {
                    Id = d.Id,
                    Fuente = "Día inhábil",
                    Descripcion = string.IsNullOrWhiteSpace(d.Detalles) ? "Día inhábil" : d.Detalles,
                    Origen = "Calendario de la planta",
                    Estado = "Vigente",
                    Vigente = true
                };
                registroDeInhabil.Add(r);
                Agregar(r, null);
            }

            // Nombres de quienes registraron.
            var ids = autores.Where(a => a.UsuarioId.HasValue).Select(a => a.UsuarioId!.Value).Distinct().ToList();
            if (ids.Count > 0)
            {
                var nombres = await _db.Users
                    .Where(u => ids.Contains(u.Id))
                    .Select(u => new { u.Id, u.FullName, u.Username })
                    .ToDictionaryAsync(u => u.Id, u => string.IsNullOrWhiteSpace(u.FullName) ? u.Username : u.FullName);
                foreach (var (registro, autorId) in autores)
                    if (autorId.HasValue && nombres.TryGetValue(autorId.Value, out var nombre))
                        registro.RegistradoPor = nombre;
            }

            // Lo que de verdad pinta el calendario ese día sale del mismo cálculo
            // que usa la pantalla, para no repetir aquí sus reglas de prioridad.
            var inicioDia = fecha.ToDateTime(TimeOnly.MinValue);
            // (pide inicio < fin: se consulta el día y el siguiente, y se toma el primero).
            var calendario = await ObtenerCalendarioUsuarioAsync(usuarioId, inicioDia, inicioDia.AddDays(1));
            var dia = calendario.Data?.Calendario?.FirstOrDefault(c => DateOnly.FromDateTime(c.Fecha) == fecha);
            var marca = dia?.Incidencia;

            // Cuál registro es el responsable, en el mismo orden que el calendario:
            // permiso que no es vacación, vacación de la app, vacación del Excel,
            // incidencia anterior, día inhábil.
            OrigenDiaRegistroDto? responsable = null;
            if (marca == "I")
            {
                var permiso = permisos.FirstOrDefault(p => p.ClAbPre != 1100 && registroDePermiso[p.Id].Vigente);
                responsable = permiso != null ? registroDePermiso[permiso.Id]
                    : incidencias.Count > 0 ? registroDeIncidencia[incidencias[0].Id] : null;
            }
            else if (marca == "V")
            {
                responsable = registros.FirstOrDefault(r => r.Fuente == "Vacación en la app" && r.Vigente);
                if (responsable == null)
                {
                    var permiso = permisos.FirstOrDefault(p => p.ClAbPre == 1100 && registroDePermiso[p.Id].Vigente);
                    responsable = permiso != null ? registroDePermiso[permiso.Id] : null;
                }
            }
            else if (marca == "DI")
            {
                responsable = registroDeInhabil.FirstOrDefault();
            }
            if (responsable != null) responsable.PintaElDia = true;

            return new ApiResponse<OrigenDiaResponse>(true, new OrigenDiaResponse
            {
                EmpleadoId = usuario.Id,
                Nomina = usuario.Nomina,
                NombreCompleto = usuario.FullName ?? string.Empty,
                Fecha = fecha,
                MarcaEnCalendario = marca,
                TipoEnCalendario = dia?.TipoIncidencia,
                Registros = registros.OrderByDescending(r => r.PintaElDia).ThenByDescending(r => r.Vigente).ToList()
            }, null);
        }

}
}
