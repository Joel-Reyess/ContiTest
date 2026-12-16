using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using tiempo_libre.DTOs;
using tiempo_libre.Helpers;
using tiempo_libre.Models;
using tiempo_libre.Models.Enums;

namespace tiempo_libre.Services
{
    public class ReprogramacionService
    {
        private readonly FreeTimeDbContext _db;
        private readonly ValidadorPorcentajeService _validadorPorcentaje;
        private readonly LimitePorcentajeService _limites;
        private readonly NotificacionesService _notificacionesService;
        private readonly AusenciaService _ausenciaService;
        private readonly ILogger<ReprogramacionService> _logger;

        public ReprogramacionService(
            FreeTimeDbContext db,
            ValidadorPorcentajeService validadorPorcentaje,
            NotificacionesService notificacionesService,
            AusenciaService ausenciaService,
            ILogger<ReprogramacionService> logger,
            LimitePorcentajeService limites)
        {
            _limites = limites;
            _db = db;
            _validadorPorcentaje = validadorPorcentaje;
            _notificacionesService = notificacionesService;
            _ausenciaService = ausenciaService;
            _logger = logger;
        }

        /// <summary>
        /// Solicitar una reprogramación de vacaciones (siempre queda pendiente de aprobación del jefe de área).
        /// </summary>
        public async Task<ApiResponse<SolicitudReprogramacionResponse>> SolicitarReprogramacionAsync(
            SolicitudReprogramacionRequest request, int usuarioSolicitanteId)
        {
            using var transaction = await _db.Database.BeginTransactionAsync();

            try
            {
                // 1. Validar periodo activo de reprogramación
                var configuracion = await _db.ConfiguracionVacaciones
                    .OrderByDescending(c => c.CreatedAt)
                    .FirstOrDefaultAsync();

                // "ProgramacionAnual" ahora significa "se está preparando el año
                // siguiente" y convive con la operación del año en curso: si aquí
                // se exigiera exactamente "Reprogramacion", arrancar la programación
                // anual dejaba en 400 todas las reprogramaciones y las papeletas del
                // sindicato del año vigente. Solo "Cerrado" bloquea.
                if (configuracion == null || configuracion.PeriodoActual == "Cerrado")
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                        "El periodo de vacaciones está cerrado: no se pueden solicitar reprogramaciones");
                }

                // 2. Validar roles del solicitante
                var usuarioSolicitante = await _db.Users
                    .Include(u => u.Roles)
                    .Include(u => u.Grupo)
                        .ThenInclude(g => g.Area)
                    .FirstOrDefaultAsync(u => u.Id == usuarioSolicitanteId);

                if (usuarioSolicitante == null)
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null, "Usuario solicitante no encontrado");
                }

                var esJefeArea = RolesHelper.TieneRol(usuarioSolicitante.Roles, "Jefe De Area");
                var esDelegadoSindical = RolesHelper.TieneRol(usuarioSolicitante.Roles, "Delegado Sindical") ||
                                         usuarioSolicitante.Grupo?.Area?.NombreGeneral?.ToLower() == "sindicato";
                var esSuperUsuario = RolesHelper.TieneRol(usuarioSolicitante.Roles, "SuperUsuario", "Super Usuario");

                if (!esJefeArea && !esDelegadoSindical && !esSuperUsuario)
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                        "Solo los Jefes de área, Delegados Sindicales y SuperUsuarios pueden solicitar reprogramaciones");
                }

                // 3. Obtener información del empleado
                var empleado = await _db.Users
                    .Include(u => u.Area)
                    .Include(u => u.Grupo)
                        .ThenInclude(g => g.Area)
                    .FirstOrDefaultAsync(u => u.Id == request.EmpleadoId);

                if (empleado == null)
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null, "Empleado no encontrado");
                }

                // 4. Validar que la vacación original existe y pertenece al empleado
                var vacacionOriginal = await _db.VacacionesProgramadas
                    .FirstOrDefaultAsync(v => v.Id == request.VacacionOriginalId);

                if (vacacionOriginal == null)
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null, "Vacación original no encontrada");
                }

                if (vacacionOriginal.EmpleadoId != request.EmpleadoId)
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                        "La vacación original no pertenece al empleado especificado");
                }

                if (vacacionOriginal.TipoVacacion != "Anual" && vacacionOriginal.TipoVacacion != "Reprogramacion")
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                        $"Solo se pueden reprogramar vacaciones de tipo 'Anual' o ya reprogramadas. Esta vacación es de tipo '{vacacionOriginal.TipoVacacion}'");
                }

                if (vacacionOriginal.EstadoVacacion != "Activa")
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                        $"Solo se pueden reprogramar vacaciones activas. Esta vacación está '{vacacionOriginal.EstadoVacacion}'");
                }

                // 5. Validar fechas
                //
                // Ninguna de las dos fechas se obliga a futuro. La papeleta llega
                // después de los hechos: el operador ya se presentó a trabajar en
                // su día de vacación y ya disfrutó el día de cambio, y el sindicato
                // la captura días después (ej. mover el 1 de noviembre al 17 de
                // agosto estando a 19 de agosto). Exigir fecha futura —en la
                // original o en la nueva— dejaba sin capturar toda la papeletería
                // retroactiva. Los candados reales son la aprobación del jefe de
                // área y el año mínimo de abajo.
                if (request.FechaNueva.Year < 2025)
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                        "La fecha debe ser del año 2020 en adelante");
                }

                // 6. Validar días inhábiles
                var esDiaInhabil = await _db.DiasInhabiles
                    .AnyAsync(d => d.Fecha == request.FechaNueva);

                if (esDiaInhabil)
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                        "No se puede reprogramar una vacación a un día inhábil o festivo");
                }

                // Domingo (o sábado) no laborable por la regla de su unidad organizativa.
                var motivoNoLaborable = await CalendarioLaboralService.MotivoParaEmpleadoAsync(_db, request.EmpleadoId, request.FechaNueva);
                if (motivoNoLaborable != null)
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null, motivoNoLaborable);

                // Tampoco a un descanso de su rol (15-dic-2026): ese día ya lo
                // tiene libre y la vacación se perdería.
                var grupoDelEmpleado = await _db.Users.Where(u => u.Id == request.EmpleadoId).Select(u => u.GrupoId).FirstOrDefaultAsync();
                if ((await DiasNoCapturables.DescansosPorRolAsync(_db, grupoDelEmpleado, new[] { request.FechaNueva })).Count > 0)
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                        $"La fecha nueva ({DiasNoCapturables.Listar(new[] { request.FechaNueva })}) es día de descanso por su rol.");

                // 7. Validar que no exista ya una vacación programada en la fecha nueva.
                //    El mensaje dice QUÉ hay ese día: con solo "ya tiene una
                //    vacación" se leía como "la solicitud ya está en proceso" y la
                //    gente buscaba una solicitud pendiente que no existía (32813224,
                //    oct-2026: el 25/09 ya era vacación suya, nada que ver con su
                //    solicitud rechazada).
                var vacacionExistente = await _db.VacacionesProgramadas
                    .Where(v => v.EmpleadoId == request.EmpleadoId &&
                                v.FechaVacacion == request.FechaNueva &&
                                v.EstadoVacacion == "Activa")
                    .Select(v => new { v.TipoVacacion, v.Observaciones })
                    .FirstOrDefaultAsync();

                if (vacacionExistente != null)
                {
                    var queEs = vacacionExistente.TipoVacacion switch
                    {
                        "Automatica" or "AsignadaAutomaticamente" => "un día asignado por la empresa",
                        "DiaEmpresaReprogramado" => "un día de empresa reprogramado",
                        "FestivoTrabajado" => "un día por festivo trabajado",
                        "Anual" => "una vacación que eligió en su programación anual",
                        "Reprogramacion" => "una vacación reprogramada",
                        _ => $"una vacación ({vacacionExistente.TipoVacacion})"
                    };
                    var nota = string.IsNullOrWhiteSpace(vacacionExistente.Observaciones)
                        ? ""
                        : $" Nota: {vacacionExistente.Observaciones}.";
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                        $"El {request.FechaNueva:dd/MM/yyyy} el empleado ya tiene {queEs}, así que no se puede " +
                        $"mover otra vacación a ese día. Elige otra fecha nueva.{nota}");
                }

                // 8. Verificar que no haya otra solicitud pendiente o aprobada para
                //    la misma fecha origen (independiente del VacacionOriginalId).
                //    Cubre el caso del delegado pidiendo dos veces el mismo día.
                var solicitudExistente = await _db.SolicitudesReprogramacion
                    .AnyAsync(s => s.EmpleadoId == request.EmpleadoId &&
                                   s.FechaOriginalGuardada == vacacionOriginal.FechaVacacion &&
                                   (s.EstadoSolicitud == "Pendiente" || s.EstadoSolicitud == "Aprobada"));

                if (solicitudExistente)
                {
                    return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                        $"Ya existe una solicitud de reprogramación (pendiente o aprobada) para el día {vacacionOriginal.FechaVacacion:dd/MM/yyyy}");
                }

                // 9. Calcular porcentaje de ausencia (solo para auditoría, la aprobación siempre es manual)
                decimal? porcentajeCalculado = null;
                var validacionRequest = new ValidacionDisponibilidadRequest
                {
                    EmpleadoId = request.EmpleadoId,
                    Fecha = request.FechaNueva
                };

                var validacionResponse = await _ausenciaService.ValidarDisponibilidadDiaAsync(validacionRequest);
                string mensajeValidacion = "La solicitud requiere aprobación del jefe de área.";

                if (validacionResponse.Success && validacionResponse.Data != null)
                {
                    porcentajeCalculado = validacionResponse.Data.PorcentajeAusenciaConEmpleado;
                    if (!validacionResponse.Data.DiaDisponible)
                    {
                        mensajeValidacion += " El día excede el porcentaje permitido.";
                    }
                }

                // 10. Obtener el jefe del área (para notificar y asignar aprobador)
                User? jefeArea = null;
                if (empleado.AreaId.HasValue)
                {
                    jefeArea = await _db.Users
                        .Include(u => u.Roles)
                        .FirstOrDefaultAsync(u =>
                            u.AreaId == empleado.AreaId &&
                            u.Roles.Any(r => r.Name.Replace("_", "").Replace(" ", "").ToUpper() == "JEFEDEAREA"
                                             || r.Name.Replace("_", "").Replace(" ", "").ToUpper() == "JEFEAREA"));
                }

                // 11. Crear solicitud siempre en estado Pendiente
                var solicitud = new SolicitudesReprogramacion
                {
                    EmpleadoId = request.EmpleadoId,
                    VacacionOriginalId = request.VacacionOriginalId,
                    FechaNuevaSolicitada = request.FechaNueva,
                    FechaOriginalGuardada = vacacionOriginal.FechaVacacion,
                    EstadoSolicitud = "Pendiente",
                    PorcentajeCalculado = porcentajeCalculado,
                    ObservacionesEmpleado = request.Motivo,
                    JefeAreaId = jefeArea?.Id,
                    SolicitadoPorId = usuarioSolicitanteId,
                    FechaSolicitud = DateTime.Now
                };

                _db.SolicitudesReprogramacion.Add(solicitud);
                await _db.SaveChangesAsync();

                // 12. Confirmar ANTES de notificar. La papeleta es lo que no se
                //      puede perder; un aviso que falle (jefe dado de baja, área
                //      con Id colgado) no debe tirar la transacción. Antes las
                //      notificaciones corrían dentro y cualquier excepción suya
                //      caía en el catch de abajo como "Error inesperado", que el
                //      controlador devuelve como HTTP 400: una sola área con el
                //      jefe mal referenciado dejaba a todos sus operadores sin
                //      poder capturar.
                await transaction.CommitAsync();

                try
                {
                    await _notificacionesService.NotificarSolicitudReprogramacionAsync(
                        usuarioSolicitanteId,
                        empleado.FullName ?? string.Empty,
                        usuarioSolicitante.FullName ?? string.Empty,
                        solicitud.FechaOriginalGuardada,
                        solicitud.FechaNuevaSolicitada,
                        empleado.AreaId,
                        empleado.GrupoId,
                        solicitud.Id);

                    await _notificacionesService.CrearNotificacionAsync(
                        TiposDeNotificacionEnum.SolicitudReprogramacion,
                        "Solicitud de reprogramación pendiente",
                        $"Tu solicitud para cambiar la vacación del {solicitud.FechaOriginalGuardada:dd/MM/yyyy} al {solicitud.FechaNuevaSolicitada:dd/MM/yyyy} está pendiente de aprobación",
                        usuarioSolicitante.FullName ?? string.Empty,
                        idUsuarioReceptor: request.EmpleadoId,
                        idUsuarioEmisor: usuarioSolicitanteId,
                        areaId: empleado.AreaId,
                        grupoId: empleado.GrupoId,
                        idSolicitud: solicitud.Id);
                }
                catch (Exception exNotif)
                {
                    _logger.LogError(exNotif,
                        "La solicitud de reprogramación {SolicitudId} se guardó, pero falló el envío de notificaciones (empleado {EmpleadoId}, área {AreaId}, grupo {GrupoId})",
                        solicitud.Id, empleado.Id, empleado.AreaId, empleado.GrupoId);
                }

                var response = new SolicitudReprogramacionResponse
                {
                    SolicitudId = solicitud.Id,
                    EmpleadoId = empleado.Id,
                    NombreEmpleado = empleado.FullName ?? string.Empty,
                    NominaEmpleado = empleado.Nomina?.ToString() ?? empleado.Username ?? string.Empty,
                    FechaOriginal = solicitud.FechaOriginalGuardada,
                    FechaNueva = solicitud.FechaNuevaSolicitada,
                    Motivo = solicitud.ObservacionesEmpleado ?? string.Empty,
                    EstadoSolicitud = solicitud.EstadoSolicitud,
                    RequiereAprobacion = true,
                    PorcentajeCalculado = porcentajeCalculado,
                    MensajeValidacion = mensajeValidacion,
                    FechaSolicitud = solicitud.FechaSolicitud,
                    SolicitadoPor = usuarioSolicitante.FullName ?? string.Empty,
                    JefeAreaId = jefeArea?.Id,
                    NombreJefeArea = jefeArea?.FullName
                };

                _logger.LogInformation(
                    "Solicitud de reprogramación creada para empleado {EmpleadoId}: {FechaOriginal} -> {FechaNueva}. Estado: Pendiente",
                    empleado.Id, solicitud.FechaOriginalGuardada, solicitud.FechaNuevaSolicitada);

                return new ApiResponse<SolicitudReprogramacionResponse>(true, response,
                    "Solicitud de reprogramación creada y pendiente de aprobación");
            }
            catch (Exception ex)
            {
                // La transacción ya pudo quedar confirmada (ver el commit previo
                // a las notificaciones); revertir entonces lanza y taparía el
                // error real.
                try { await transaction.RollbackAsync(); } catch { /* ya confirmada */ }
                _logger.LogError(ex, "Error al solicitar reprogramación");
                return new ApiResponse<SolicitudReprogramacionResponse>(false, null,
                    $"Error inesperado: {ex.Message}");
            }
        }

        /// <summary>
        /// Aprobar o rechazar una solicitud de reprogramación.
        /// </summary>
        public async Task<ApiResponse<AprobarReprogramacionResponse>> AprobarRechazarSolicitudAsync(
            AprobarReprogramacionRequest request, int usuarioAprobadorId)
        {
            using var transaction = await _db.Database.BeginTransactionAsync();

            try
            {
                var solicitud = await _db.SolicitudesReprogramacion
                    .Include(s => s.Empleado)
                        .ThenInclude(e => e.Area)
                    .Include(s => s.Empleado)
                        .ThenInclude(e => e.Grupo)
                            .ThenInclude(g => g.Area)
                    .Include(s => s.VacacionOriginal)
                    .FirstOrDefaultAsync(s => s.Id == request.SolicitudId);

                if (solicitud == null)
                {
                    return new ApiResponse<AprobarReprogramacionResponse>(false, null, "Solicitud no encontrada");
                }

                if (solicitud.EstadoSolicitud != "Pendiente")
                {
                    return new ApiResponse<AprobarReprogramacionResponse>(false, null,
                        $"La solicitud ya fue {solicitud.EstadoSolicitud.ToLower()}");
                }

                var usuarioAprobador = await _db.Users
                    .Include(u => u.Roles)
                    .FirstOrDefaultAsync(u => u.Id == usuarioAprobadorId);

                if (usuarioAprobador == null)
                {
                    return new ApiResponse<AprobarReprogramacionResponse>(false, null, "Usuario aprobador no encontrado");
                }

                var esSuperUsuario = RolesHelper.TieneRol(usuarioAprobador.Roles, "SuperUsuario", "Super Usuario");
                var esJefeArea = RolesHelper.TieneRol(usuarioAprobador.Roles, "Jefe De Area");

                if (!esSuperUsuario)
                {
                    var areaEmpleado = solicitud.Empleado?.Grupo?.Area?.AreaId ?? solicitud.Empleado?.AreaId;

                    // 1) Si está asignado como jefe en la propia solicitud
                    var aprobadorEsJefeAsignado = solicitud.JefeAreaId.HasValue &&
                                                  solicitud.JefeAreaId.Value == usuarioAprobadorId;

                    // 2) Si es jefe y su AreaId coincide con la del empleado
                    var aprobadorMismaArea = usuarioAprobador.AreaId.HasValue &&
                                             areaEmpleado.HasValue &&
                                             usuarioAprobador.AreaId.Value == areaEmpleado.Value;

                    // 3) Si es jefe registrado en el catálogo de áreas (AreaJefes)
                    var jefeDeAreaMatch = false;
                    if (areaEmpleado.HasValue)
                    {
                        jefeDeAreaMatch = await _db.Areas
                            .AnyAsync(a => a.AreaId == areaEmpleado.Value
                                           && (a.Jefes.Any(aj => aj.UserId == usuarioAprobadorId)
                                               || (!a.Jefes.Any() &&
                                                   (a.JefeId == usuarioAprobadorId
                                                    || a.JefeSuplenteId == usuarioAprobadorId))));
                    }

                    // 4) Mismo alcance con el que ConsultarSolicitudes calcula
                    //    PuedeAprobar (AreaJefes, AreaAsignaciones, liderazgo,
                    //    ingeniería). Sin esto el jefe veía el botón "Aprobar"
                    //    y al usarlo recibía "no tiene permisos": un jefe con el
                    //    área por AreaAsignaciones, o cuyo Users.AreaId (lo
                    //    escribe el sync SAP) es otra área, no pasaba 1-3.
                    var alcanceCoincide = false;
                    if (esJefeArea)
                    {
                        var areasAprobador = await AreasVisiblesHelper.AreasVisiblesAsync(_db, usuarioAprobadorId);
                        var areasEmpleado = new[]
                            {
                                areaEmpleado,
                                solicitud.Empleado?.AreaId,
                                solicitud.Empleado?.Grupo?.AreaId
                            }
                            .Where(a => a.HasValue)
                            .Select(a => a!.Value);
                        alcanceCoincide = areasEmpleado.Any(areasAprobador.Contains);
                    }

                    if (!esJefeArea || (!aprobadorEsJefeAsignado && !aprobadorMismaArea && !jefeDeAreaMatch && !alcanceCoincide))
                    {
                        _logger.LogWarning(
                            "Aprobador {UsuarioId} sin alcance sobre la solicitud {SolicitudId}: esJefeArea={EsJefe}, jefeAsignado={JefeAsignado}, areaAprobador={AreaAprobador}, areaEmpleado={AreaEmpleado}",
                            usuarioAprobadorId, solicitud.Id, esJefeArea, solicitud.JefeAreaId, usuarioAprobador.AreaId, areaEmpleado);
                        return new ApiResponse<AprobarReprogramacionResponse>(false, null,
                            "No tienes permisos para aprobar esta solicitud: el área del empleado no está dentro de tu alcance como jefe de área");
                    }
                }

                if (request.Aprobada)
                {
                    // El día original tiene que seguir activo. Entre la solicitud y
                    // la aprobación la sincronización del Excel de SAP pudo haberlo
                    // movido o cancelado; aprobar así "cancelaba" un día que ya no
                    // contaba y daba de alta el nuevo: un día de vacación de más
                    // (+1). Los flujos de post-incapacidad y día de empresa ya lo
                    // revisaban; este no.
                    var original = solicitud.VacacionOriginal
                        ?? await _db.VacacionesProgramadas.FindAsync(solicitud.VacacionOriginalId);

                    if (original != null && original.EstadoVacacion != "Activa")
                    {
                        _logger.LogWarning(
                            "Reprogramación {SolicitudId} no aprobada: la vacación original {VacacionId} ({Fecha:yyyy-MM-dd}) ya está {Estado}. {Obs}",
                            solicitud.Id, original.Id, original.FechaVacacion, original.EstadoVacacion, original.Observaciones);

                        var motivo = string.IsNullOrWhiteSpace(original.Observaciones)
                            ? ""
                            : $" ({original.Observaciones})";
                        return new ApiResponse<AprobarReprogramacionResponse>(false, null,
                            $"No se puede aprobar: la vacación del {original.FechaVacacion:dd/MM/yyyy} ya no está activa{motivo}. " +
                            "Aprobarla le daría un día de más al empleado. Rechaza esta solicitud y, si hace falta, " +
                            "que se pida de nuevo sobre la fecha que tiene vigente.");
                    }

                    var conflicto = await _db.VacacionesProgramadas
                        .AnyAsync(v => v.EmpleadoId == solicitud.EmpleadoId &&
                                       v.FechaVacacion == solicitud.FechaNuevaSolicitada &&
                                       v.EstadoVacacion == "Activa" &&
                                       v.Id != solicitud.VacacionOriginalId);

                    if (conflicto)
                    {
                        return new ApiResponse<AprobarReprogramacionResponse>(false, null,
                            "Ya existe una vacación activa para la fecha solicitada");
                    }
                }

                solicitud.EstadoSolicitud = request.Aprobada ? "Aprobada" : "Rechazada";
                solicitud.MotivoRechazo = request.Aprobada ? null : (request.MotivoRechazo ?? "No especificado");
                solicitud.ObservacionesJefe = request.MotivoRechazo;
                solicitud.FechaRespuesta = DateTime.Now;
                solicitud.UpdatedAt = DateTime.Now;
                if (!solicitud.JefeAreaId.HasValue)
                {
                    solicitud.JefeAreaId = usuarioAprobadorId;
                }

                var vacacionActualizada = false;
                if (request.Aprobada)
                {
                    var vacacion = solicitud.VacacionOriginal
                        ?? await _db.VacacionesProgramadas.FindAsync(solicitud.VacacionOriginalId);

                    if (vacacion == null)
                    {
                        return new ApiResponse<AprobarReprogramacionResponse>(false, null,
                            "No se encontró la vacación original para cancelar");
                    }

                    // Cancelar la vacación original en la fecha original
                    vacacion.EstadoVacacion = "Cancelada";
                    vacacion.UpdatedAt = DateTime.Now;
                    vacacion.UpdatedBy = usuarioAprobadorId;

                    // El jefe SÍ puede aprobar un día que ya está al tope: la
                    // aprobación de la reprogramación siempre fue manual y así se
                    // queda. Lo que faltaba es que quedara REGISTRADO. La
                    // reprogramación era el único camino que podía pasarse del
                    // porcentaje sin dejar rastro: la marca de rebase sólo la
                    // escribía la captura del jefe, así que estos días no salían
                    // en el reporte de días capturados por encima del permitido.
                    //
                    // Se recalcula AQUÍ y no se usa el PorcentajeCalculado de la
                    // solicitud: ese es del día en que se pidió, y entre la
                    // solicitud y la aprobación el día pudo haberse llenado más.
                    bool conRebase = false;
                    decimal? porcentajeAlAprobar = null;
                    try
                    {
                        var validacionAlAprobar = await _ausenciaService.ValidarDisponibilidadDiaAsync(
                            new ValidacionDisponibilidadRequest
                            {
                                EmpleadoId = solicitud.EmpleadoId,
                                Fecha = solicitud.FechaNuevaSolicitada
                            });

                        if (validacionAlAprobar.Success && validacionAlAprobar.Data != null)
                        {
                            conRebase = !validacionAlAprobar.Data.DiaDisponible;
                            porcentajeAlAprobar = validacionAlAprobar.Data.PorcentajeAusenciaConEmpleado;
                        }
                    }
                    catch (Exception exPorcentaje)
                    {
                        // Que no se caiga la aprobación por no poder calcular el
                        // porcentaje: la decisión del jefe es lo que no se puede
                        // perder. Queda el aviso en el log.
                        _logger.LogWarning(exPorcentaje,
                            "No se pudo calcular el porcentaje al aprobar la reprogramación {SolicitudId}",
                            solicitud.Id);
                    }

                    // Crear nueva vacación en la fecha nueva
                    var nuevaVacacion = new VacacionesProgramadas
                    {
                        EmpleadoId = solicitud.EmpleadoId,
                        FechaVacacion = solicitud.FechaNuevaSolicitada,
                        TipoVacacion = vacacion.TipoVacacion,
                        OrigenAsignacion = vacacion.OrigenAsignacion,
                        EstadoVacacion = "Activa",
                        PeriodoProgramacion = "Reprogramacion",
                        FechaProgramacion = vacacion.FechaProgramacion,
                        PuedeSerIntercambiada = vacacion.PuedeSerIntercambiada,
                        // Con esto el día entra al reporte de rebases, y como
                        // CreatedBy es el jefe que aprobó, el reporte ya puede
                        // decir quién lo autorizó.
                        CapturadoConRebase = conRebase,
                        PorcentajeAlCapturar = porcentajeAlAprobar,
                        Observaciones = $"Reprogramada via solicitud {solicitud.Id}. Motivo: {solicitud.ObservacionesEmpleado}",
                        CreatedAt = DateTime.Now,
                        CreatedBy = usuarioAprobadorId,
                        UpdatedAt = DateTime.Now,
                        UpdatedBy = usuarioAprobadorId
                    };

                    _db.VacacionesProgramadas.Add(nuevaVacacion);
                    vacacionActualizada = true;
                }
                await _db.SaveChangesAsync();

                // Confirmar ANTES de notificar (mismo criterio que la captura):
                // la decisión del jefe es lo que no se puede perder. Antes los
                // avisos corrían dentro de la transacción y cualquier excepción
                // suya revertía la aprobación completa y llegaba al front como
                // un "Error al aprobar la solicitud" sin detalle.
                await transaction.CommitAsync();

                try
                {
                    var areaNotif = solicitud.Empleado?.Grupo?.AreaId ?? solicitud.Empleado?.AreaId;
                    var grupoNotif = solicitud.Empleado?.GrupoId;

                    // Al empleado
                    await _notificacionesService.NotificarRespuestaReprogramacionAsync(
                        request.Aprobada,
                        solicitud.EmpleadoId,
                        usuarioAprobador.FullName ?? "Sistema",
                        solicitud.FechaOriginalGuardada,
                        solicitud.FechaNuevaSolicitada,
                        solicitud.MotivoRechazo,
                        solicitud.Id,
                        idUsuarioEmisor: usuarioAprobadorId,
                        areaId: areaNotif,
                        grupoId: grupoNotif);

                    // A quien capturó la papeleta (delegado / comité sindical),
                    // cuando no es el propio empleado. Queda como movimiento
                    // "Reprogramación Aprobada/Rechazada" en su bandeja y en el
                    // reporte de movimientos.
                    if (solicitud.SolicitadoPorId.HasValue &&
                        solicitud.SolicitadoPorId.Value != solicitud.EmpleadoId &&
                        solicitud.SolicitadoPorId.Value != usuarioAprobadorId)
                    {
                        await _notificacionesService.NotificarRespuestaReprogramacionAsync(
                            request.Aprobada,
                            solicitud.SolicitadoPorId.Value,
                            usuarioAprobador.FullName ?? "Sistema",
                            solicitud.FechaOriginalGuardada,
                            solicitud.FechaNuevaSolicitada,
                            solicitud.MotivoRechazo,
                            solicitud.Id,
                            idUsuarioEmisor: usuarioAprobadorId,
                            areaId: areaNotif,
                            grupoId: grupoNotif,
                            nombreEmpleado: solicitud.Empleado?.FullName);
                    }
                }
                catch (Exception exNotif)
                {
                    _logger.LogError(exNotif,
                        "La solicitud {SolicitudId} quedó {Estado}, pero falló el envío de notificaciones (empleado {EmpleadoId}, solicitante {SolicitanteId})",
                        solicitud.Id, solicitud.EstadoSolicitud, solicitud.EmpleadoId, solicitud.SolicitadoPorId);
                }

                var response = new AprobarReprogramacionResponse
                {
                    SolicitudId = solicitud.Id,
                    Aprobada = request.Aprobada,
                    EstadoFinal = solicitud.EstadoSolicitud,
                    EmpleadoId = solicitud.EmpleadoId,
                    NombreEmpleado = solicitud.Empleado?.FullName ?? string.Empty,
                    FechaOriginal = solicitud.FechaOriginalGuardada,
                    FechaNueva = solicitud.FechaNuevaSolicitada,
                    MotivoRechazo = solicitud.MotivoRechazo,
                    FechaAprobacion = solicitud.FechaRespuesta ?? DateTime.Now,
                    AprobadoPor = usuarioAprobador.FullName ?? string.Empty,
                    VacacionActualizada = vacacionActualizada
                };

                return new ApiResponse<AprobarReprogramacionResponse>(true, response,
                    request.Aprobada ? "Solicitud aprobada exitosamente" : "Solicitud rechazada");
            }
            catch (Exception ex)
            {
                // La transacción ya pudo quedar confirmada (commit previo a las
                // notificaciones); revertir entonces lanza y taparía el error real.
                try { await transaction.RollbackAsync(); } catch { /* ya confirmada */ }
                _logger.LogError(ex, "Error al aprobar/rechazar solicitud de reprogramación");
                return new ApiResponse<AprobarReprogramacionResponse>(false, null,
                    $"Error inesperado: {ex.Message}");
            }
        }

        /// <summary>
        /// Consultar solicitudes de reprogramación con filtros.
        /// </summary>
        public async Task<ApiResponse<ListaSolicitudesReprogramacionResponse>> ConsultarSolicitudesAsync(
    ConsultaSolicitudesRequest request, int usuarioConsultaId)
        {
            try
            {
                _db.Database.SetCommandTimeout(60);
                var usuarioConsulta = await _db.Users
                    .AsNoTracking()
                    .Include(u => u.Roles)
                    .Include(u => u.Area)
                    .Include(u => u.Grupo)
                        .ThenInclude(g => g.Area)
                    .FirstOrDefaultAsync(u => u.Id == usuarioConsultaId);

                if (usuarioConsulta == null)
                {
                    return new ApiResponse<ListaSolicitudesReprogramacionResponse>(false, null, "Usuario no encontrado");
                }

                var esSuperUsuario = RolesHelper.TieneRol(usuarioConsulta.Roles, "SuperUsuario", "Super Usuario");
                var esJefeArea = RolesHelper.TieneRol(usuarioConsulta.Roles, "Jefe De Area");
                // Mismo heurístico que CrearSolicitud: los integrantes del comité
                // sindical no siempre tienen el rol Delegado en BD, pero su
                // área es "Sindicato". Sin esto, crean solicitudes pero al
                // consultarlas caen en la rama de sindicalizado y ven 0.
                var esDelegadoSindical = RolesHelper.TieneRol(usuarioConsulta.Roles, "Delegado Sindical") ||
                                         usuarioConsulta.Grupo?.Area?.NombreGeneral?.ToLower() == "sindicato" ||
                                         usuarioConsulta.Area?.NombreGeneral?.ToLower() == "sindicato";
                var esSindicalizado = RolesHelper.TieneRol(usuarioConsulta.Roles, "Empleado Sindicalizado");
                var esIngenieroIndustrial = RolesHelper.TieneRol(usuarioConsulta.Roles, "Ingeniero Industrial");
                var esGerentePlantaORH = RolesHelper.TieneRol(usuarioConsulta.Roles, "Gerente BT", "RH");

                _logger.LogInformation(
                    "Usuario {UserId} consultando solicitudes. Roles: SuperUsuario={Super}, JefeArea={Jefe}, Delegado={Delegado}, Sindicalizado={Sind}",
                    usuarioConsultaId, esSuperUsuario, esJefeArea, esDelegadoSindical, esSindicalizado);

                // AsNoTracking: consulta de solo lectura, se proyecta a DTOs.
                var query = _db.SolicitudesReprogramacion
                    .AsNoTracking()
                    .Include(s => s.Empleado)
                        .ThenInclude(e => e.Area)
                    .Include(s => s.Empleado.Grupo)
                        .ThenInclude(g => g.Area)
                    .Include(s => s.VacacionOriginal)
                    .Include(s => s.JefeArea)
                    .Include(s => s.SolicitadoPor)
                    .AsQueryable();

                // FILTROS DE ROL
                if (esSuperUsuario)
                {
                    _logger.LogInformation("SuperUsuario - sin filtros de rol");
                }
                else if (esGerentePlantaORH)
                {
                    // Gerente BT / RH: solo VEN (no aprueban) las solicitudes de
                    // sus áreas asignadas (AreaAsignaciones, vía el mismo helper
                    // que arma el selector de áreas).
                    //
                    // Sin asignaciones NO ven nada. Antes esta rama se quedaba
                    // sin filtro "para no dejarlos en ceros", pero el efecto era
                    // el contrario del buscado: un gerente al que nadie le había
                    // asignado áreas terminaba viendo las solicitudes de TODA la
                    // planta. Cero es la respuesta correcta; lo que hay que
                    // corregir en ese caso es la asignación, en Áreas.
                    var areasAsignadas = await AreasVisiblesHelper.AreasVisiblesAsync(_db, usuarioConsultaId);
                    if (areasAsignadas.Count > 0)
                    {
                        query = query.Where(s =>
                            (s.Empleado.AreaId.HasValue && areasAsignadas.Contains(s.Empleado.AreaId.Value)) ||
                            (s.Empleado.GrupoId.HasValue && areasAsignadas.Contains(s.Empleado.Grupo.AreaId)));
                        _logger.LogInformation(
                            "Gerente BT / RH {UserId} - filtrando por áreas asignadas [{Areas}]",
                            usuarioConsultaId, string.Join(",", areasAsignadas));
                    }
                    else
                    {
                        query = query.Where(s => false);
                        _logger.LogWarning(
                            "Gerente BT / RH {UserId} - sin áreas asignadas en AreaAsignaciones: no se devuelven solicitudes",
                            usuarioConsultaId);
                    }
                }
                else if (esJefeArea)
                {
                    // Multi-área: unión AreaJefes ∪ AreaAsignaciones ∪ legacy
                    // JefeId/JefeSuplenteId. NO se agrega user.AreaId: el AreaId
                    // propio del jefe lo escribe el sync SAP y puede apuntar a un
                    // área que NO tiene asignada (hacía que viera solicitudes ajenas).
                    var areasJefe = await AreasVisiblesHelper.AreasVisiblesAsync(_db, usuarioConsultaId);
                    if (areasJefe.Count > 0)
                    {
                        // Área efectiva tolerante: Users.AreaId O el área del Grupo.
                        // Cuando el sync SAP deja AreaId y GrupoId desincronizados,
                        // exigir solo uno de los dos oculta solicitudes del área.
                        query = query.Where(s =>
                            (s.Empleado.AreaId.HasValue && areasJefe.Contains(s.Empleado.AreaId.Value)) ||
                            (s.Empleado.GrupoId.HasValue && areasJefe.Contains(s.Empleado.Grupo.AreaId)) ||
                            s.JefeAreaId == usuarioConsultaId);
                        _logger.LogInformation(
                            "Jefe de Área {UserId} - filtrando por áreas visibles [{Areas}]",
                            usuarioConsultaId, string.Join(",", areasJefe));
                    }
                    else if (usuarioConsulta.AreaId.HasValue)
                    {
                        // Último recurso: jefe sin ningún área asignada en catálogo.
                        query = query.Where(s => s.Empleado.Grupo.Area.AreaId == usuarioConsulta.AreaId.Value);
                        _logger.LogInformation("Jefe de Área - filtrando por área {AreaId}", usuarioConsulta.AreaId.Value);
                    }
                }
                else if (esIngenieroIndustrial && usuarioConsulta.AreaId.HasValue)
                {
                    query = query.Where(s => s.Empleado.Grupo.Area.AreaId == usuarioConsulta.AreaId.Value);
                    _logger.LogInformation("Ingeniero Industrial - filtrando por área {AreaId}", usuarioConsulta.AreaId.Value);
                }
                else if (esDelegadoSindical)
                {
                    // FIX: Delegado ve sus solicitudes + sin solicitante + misma área.
                    // Área del delegado: Users.AreaId, o el área de su Grupo si
                    // AreaId viene null/desincronizado por el sync SAP.
                    var areaIdDelegado = usuarioConsulta.AreaId;
                    if (!areaIdDelegado.HasValue && usuarioConsulta.GrupoId.HasValue)
                    {
                        areaIdDelegado = await _db.Grupos
                            .Where(g => g.GrupoId == usuarioConsulta.GrupoId.Value)
                            .Select(g => (int?)g.AreaId)
                            .FirstOrDefaultAsync();
                    }
                    query = query.Where(s =>
                        s.SolicitadoPorId == usuarioConsultaId ||
                        !s.SolicitadoPorId.HasValue ||
                        (areaIdDelegado.HasValue &&
                            (s.Empleado.AreaId == areaIdDelegado.Value ||
                             (s.Empleado.GrupoId.HasValue && s.Empleado.Grupo.AreaId == areaIdDelegado.Value)))
                    );

                    _logger.LogInformation(
                        "Delegado Sindical {UserId} (AreaId={AreaId}) - filtrando por SolicitadoPorId = {UserId} OR NULL OR misma área",
                        usuarioConsultaId, areaIdDelegado, usuarioConsultaId);
                }
                else
                {
                    // FIX privacidad: sindicalizado (u otro rol no privilegiado) SOLO ve sus propias solicitudes
                    // (como empleado) o las que él mismo creó como solicitante.
                    // Antes esto caía en el bucket del delegado y veía las de sus compañeros de área.
                    query = query.Where(s => s.EmpleadoId == usuarioConsultaId ||
                                             s.SolicitadoPorId == usuarioConsultaId);
                    _logger.LogInformation(
                        "Usuario {UserId} sin rol privilegiado (Sindicalizado={Sind}) - restringiendo a EmpleadoId = {UserId}",
                        usuarioConsultaId, esSindicalizado, usuarioConsultaId);
                }

                if (!string.IsNullOrEmpty(request.Estado))
                {
                    query = query.Where(s => s.EstadoSolicitud == request.Estado);
                }

                if (request.EmpleadoId.HasValue)
                {
                    query = query.Where(s => s.EmpleadoId == request.EmpleadoId.Value);
                }

                if (request.SolicitadoPorId.HasValue && !esDelegadoSindical)
                {
                    query = query.Where(s => s.SolicitadoPorId == request.SolicitadoPorId.Value);
                }
                else if (request.SolicitadoPorId.HasValue && esDelegadoSindical && request.SolicitadoPorId.Value != usuarioConsultaId)
                {
                    query = query.Where(s => s.SolicitadoPorId == request.SolicitadoPorId.Value);
                }

                if (request.JefeAreaId.HasValue)
                {
                    // Con co-jefes (AreaJefes) + Gerente BT / RH (AreaAsignaciones):
                    // cualquier usuario con visibilidad al área del empleado puede ver
                    // la solicitud, además del JefeAreaId "clavado" al crearla (compat).
                    var jefeIdConsulta = request.JefeAreaId.Value;
                    var areasDelJefe = await AreasVisiblesHelper.AreasVisiblesAsync(_db, jefeIdConsulta);

                    query = query.Where(s =>
                        s.JefeAreaId == jefeIdConsulta ||
                        (s.Empleado.AreaId.HasValue && areasDelJefe.Contains(s.Empleado.AreaId.Value)) ||
                        (s.Empleado.GrupoId.HasValue && areasDelJefe.Contains(s.Empleado.Grupo.AreaId)));
                }

                if (request.FechaDesde.HasValue)
                {
                    query = query.Where(s => s.FechaSolicitud >= request.FechaDesde.Value);
                }

                if (request.FechaHasta.HasValue)
                {
                    var fechaHastaFinal = request.FechaHasta.Value.Date.AddDays(1);
                    query = query.Where(s => s.FechaSolicitud < fechaHastaFinal);
                }

                if (request.AreaId.HasValue)
                {
                    // Tolerante: el área efectiva del empleado puede venir de
                    // Users.AreaId o del Grupo; si el sync SAP los dejó
                    // desincronizados, exigir solo Grupo.Area regresaba 0
                    // pendientes para el área correcta.
                    query = query.Where(s =>
                        (s.Empleado.GrupoId.HasValue && s.Empleado.Grupo.AreaId == request.AreaId.Value) ||
                        s.Empleado.AreaId == request.AreaId.Value);
                }

                if (request.FechaNuevaDesde.HasValue)
                {
                    query = query.Where(s => s.FechaNuevaSolicitada >= request.FechaNuevaDesde.Value);
                }

                if (request.FechaNuevaHasta.HasValue)
                {
                    query = query.Where(s => s.FechaNuevaSolicitada <= request.FechaNuevaHasta.Value);
                }

                var solicitudes = await query
                    .OrderByDescending(s => s.FechaSolicitud)
                    .ToListAsync();

                _logger.LogInformation(
                    "Total solicitudes encontradas: {Total} (ConID: {ConID}, SinID: {SinID})",
                    solicitudes.Count,
                    solicitudes.Count(s => s.SolicitadoPorId.HasValue),
                    solicitudes.Count(s => !s.SolicitadoPorId.HasValue)
                );

                // Precalcular porcentajes del día para cada solicitud
                // (no se puede hacer await dentro del .Select() de LINQ)
                var porcentajesDelDia = new Dictionary<int, decimal>();

                // Obtener todas las fechas únicas y áreas únicas de una sola vez
                var solicitudInfos = solicitudes
                    .Select(s => new {
                        s.Id,
                        FechaNueva = s.FechaNuevaSolicitada,
                        AreaId = s.Empleado?.Grupo?.Area?.AreaId ?? s.Empleado?.AreaId
                    })
                    .Where(x => x.AreaId.HasValue)
                    .ToList();

                var areasUnicas = solicitudInfos.Select(x => x.AreaId!.Value).Distinct().ToList();
                var fechasUnicas = solicitudInfos.Select(x => x.FechaNueva).Distinct().ToList();

                // Una sola query: grupos por área
                var gruposPorArea = await _db.Grupos
                    .Where(g => areasUnicas.Contains(g.AreaId))
                    .Select(g => new { g.GrupoId, g.AreaId })
                    .ToListAsync();

                var grupoIdsPorArea = gruposPorArea
                    .GroupBy(g => g.AreaId)
                    .ToDictionary(g => g.Key, g => g.Select(x => x.GrupoId).ToList());

                var todosGrupoIds = gruposPorArea.Select(g => g.GrupoId).Distinct().ToList();

                // Una sola query: empleados activos con su grupo y nómina
                var empleadosActivos = await _db.Users
                    .Where(u => todosGrupoIds.Contains(u.GrupoId ?? 0) && u.Status == UserStatus.Activo)
                    .Select(u => new { u.Id, u.GrupoId, u.Nomina, u.AreaId })
                    .ToListAsync();

                // Una sola query: vacaciones activas en fechas relevantes
                var ausentesVacacionesBatch = await _db.VacacionesProgramadas
                    .Where(v => fechasUnicas.Contains(v.FechaVacacion)
                             && v.EstadoVacacion == "Activa"
                             && todosGrupoIds.Contains(
                                    _db.Users.Where(u => u.Id == v.EmpleadoId)
                                              .Select(u => u.GrupoId ?? 0)
                                              .FirstOrDefault()))
                    .Select(v => new { v.EmpleadoId, v.FechaVacacion })
                    .Distinct()
                    .ToListAsync();

                // Una sola query: permisos/incapacidades SAP
                var nominasActivas = empleadosActivos.Select(e => e.Nomina).Distinct().ToList();
                var permisosRaw = await _db.PermisosEIncapacidadesSAP
                    .Where(p => nominasActivas.Contains(p.Nomina)
                             && fechasUnicas.Any(f => p.Desde <= f && p.Hasta >= f))
                    .Select(p => new { p.Nomina, p.Desde, p.Hasta })
                    .ToListAsync();

                // Una sola query: festivos trabajados aprobados
                var festivosRaw = await _db.SolicitudesFestivosTrabajados
                    .Where(f => fechasUnicas.Contains(f.FechaNuevaSolicitada)
                             && f.EstadoSolicitud == "Aprobada"
                             && nominasActivas.Contains(f.Nomina))
                    .Select(f => new { f.EmpleadoId, f.FechaNuevaSolicitada, f.Nomina })
                    .Distinct()
                    .ToListAsync();

                // Mapeo nómina -> empleadoId para permisos
                var nominaToEmpleadoId = empleadosActivos
                    .Where(e => e.Nomina.HasValue)
                    .GroupBy(e => e.Nomina!.Value)
                    .ToDictionary(g => g.Key, g => g.First().Id);

                // Calcular porcentajes en memoria
                foreach (var info in solicitudInfos)
                {
                    if (!grupoIdsPorArea.TryGetValue(info.AreaId!.Value, out var gruposDelArea)) continue;

                    var empleadosDelArea = empleadosActivos
                        .Where(e => gruposDelArea.Contains(e.GrupoId ?? 0))
                        .ToList();

                    var totalEmpleados = empleadosDelArea.Count;
                    if (totalEmpleados == 0) continue;

                    var idsDelArea = empleadosDelArea.Select(e => e.Id).ToHashSet();
                    var nominasDelArea = empleadosDelArea
                        .Where(e => e.Nomina.HasValue)
                        .Select(e => e.Nomina!.Value)
                        .ToHashSet();

                    var ausentesVac = ausentesVacacionesBatch
                        .Where(v => v.FechaVacacion == info.FechaNueva && idsDelArea.Contains(v.EmpleadoId))
                        .Select(v => v.EmpleadoId).ToHashSet();

                    var ausentesPermisos = permisosRaw
                        .Where(p => nominasDelArea.Contains(p.Nomina)
                                 && p.Desde <= info.FechaNueva
                                 && p.Hasta >= info.FechaNueva
                                 && nominaToEmpleadoId.TryGetValue(p.Nomina, out _))
                        .Select(p => nominaToEmpleadoId[p.Nomina]).ToHashSet();

                    var ausentesFestivos = festivosRaw
                        .Where(f => f.FechaNuevaSolicitada == info.FechaNueva
                                 && nominasDelArea.Contains(f.Nomina)
                                 && nominaToEmpleadoId.TryGetValue(f.Nomina, out _))
                        .Select(f => nominaToEmpleadoId[f.Nomina]).ToHashSet();

                    var totalAusentes = ausentesVac
                        .Union(ausentesPermisos)
                        .Union(ausentesFestivos)
                        .Count();

                    porcentajesDelDia[info.Id] = Math.Round(((decimal)totalAusentes / totalEmpleados) * 100m, 2);
                }

                // Áreas donde el consultante puede aprobar: mismas fuentes que el
                // selector de áreas. Antes se comparaba contra usuarioConsulta.AreaId
                // (lo escribe el sync SAP) y a jefes multi-área les ocultaba el botón.
                var areasAprobador = esJefeArea
                    ? await AreasVisiblesHelper.AreasVisiblesAsync(_db, usuarioConsultaId)
                    : new List<int>();

                // Límite de cada fila (grupo del empleado, día nuevo) para el semáforo.
                var conGrupo = solicitudes.Where(s => s.Empleado?.GrupoId != null).ToList();
                var limitesLista = conGrupo.Count == 0 ? null : await _limites.PrecargarAsync(
                    conGrupo.Select(s => s.Empleado.GrupoId!.Value),
                    conGrupo.Min(s => s.FechaNuevaSolicitada),
                    conGrupo.Max(s => s.FechaNuevaSolicitada));

                var solicitudesDto = solicitudes.Select(s => new SolicitudReprogramacionDto
                {
                    Id = s.Id,
                    EmpleadoId = s.EmpleadoId,
                    NombreEmpleado = s.Empleado.FullName,
                    // Nómina real; Username solo como último recurso (en prod el
                    // username NO es la nómina y rompía el filtro por nómina).
                    NominaEmpleado = s.Empleado.Nomina?.ToString() ?? s.Empleado.Username ?? "",
                    AreaEmpleado = s.Empleado.Grupo?.Area?.NombreGeneral
                        ?? s.Empleado.Area?.NombreGeneral
                        ?? "",
                    GrupoEmpleado = s.Empleado.Grupo != null ? s.Empleado.Grupo.Rol ?? "" : "",
                    VacacionOriginalId = s.VacacionOriginalId,
                    FechaOriginal = s.FechaOriginalGuardada,
                    FechaNueva = s.FechaNuevaSolicitada,
                    Motivo = s.ObservacionesEmpleado ?? "",
                    EstadoSolicitud = s.EstadoSolicitud,
                    RequiereAprobacion = s.EstadoSolicitud == "Pendiente",
                    PorcentajeCalculado = s.PorcentajeCalculado,
                    PorcentajeDelDia = porcentajesDelDia.TryGetValue(s.Id, out var pctDia) ? pctDia : null,
                    PorcentajeMaximoPermitido = limitesLista != null && s.Empleado?.GrupoId != null
                        ? limitesLista.Limite(s.Empleado.GrupoId.Value, s.FechaNuevaSolicitada)
                        : null,
                    FechaSolicitud = s.FechaSolicitud,
                    SolicitadoPor = s.SolicitadoPor?.FullName ?? "Sistema",
                    FechaAprobacion = s.FechaRespuesta,
                    AprobadoPor = s.JefeArea != null && s.FechaRespuesta != null
                        ? s.JefeArea.FullName
                        : null,
                    MotivoRechazo = s.MotivoRechazo,
                    PuedeAprobar = esJefeArea &&
                                   s.EstadoSolicitud == "Pendiente" &&
                                   (s.JefeAreaId == usuarioConsultaId ||
                                    (s.Empleado.AreaId.HasValue && areasAprobador.Contains(s.Empleado.AreaId.Value)) ||
                                    (s.Empleado.Grupo != null && areasAprobador.Contains(s.Empleado.Grupo.AreaId)))
                }).ToList();

                var response = new ListaSolicitudesReprogramacionResponse
                {
                    TotalSolicitudes = solicitudesDto.Count,
                    Pendientes = solicitudesDto.Count(s => s.EstadoSolicitud == "Pendiente"),
                    Aprobadas = solicitudesDto.Count(s => s.EstadoSolicitud == "Aprobada"),
                    Rechazadas = solicitudesDto.Count(s => s.EstadoSolicitud == "Rechazada"),
                    Solicitudes = solicitudesDto
                };

                return new ApiResponse<ListaSolicitudesReprogramacionResponse>(true, response, null);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al consultar solicitudes de reprogramación");
                return new ApiResponse<ListaSolicitudesReprogramacionResponse>(false, null,
                    $"Error inesperado: {ex.Message}");
            }
        }

        /// <summary>
        /// Validar si una reprogramación es posible antes de solicitarla.
        /// </summary>
        public async Task<ApiResponse<ValidarReprogramacionResponse>> ValidarReprogramacionAsync(
            ValidarReprogramacionRequest request)
        {
            try
            {
                var response = new ValidarReprogramacionResponse
                {
                    FechaNueva = request.FechaNueva,
                    EsValida = true,
                    RequiereAprobacion = true
                };

                var vacacionOriginal = await _db.VacacionesProgramadas
                    .FirstOrDefaultAsync(v => v.Id == request.VacacionOriginalId);

                if (vacacionOriginal == null)
                {
                    response.EsValida = false;
                    response.MotivoInvalidez = "Vacación original no encontrada";
                    return new ApiResponse<ValidarReprogramacionResponse>(true, response, null);
                }

                response.FechaOriginal = vacacionOriginal.FechaVacacion;
                response.TipoVacacionOriginal = vacacionOriginal.TipoVacacion;

                if (vacacionOriginal.TipoVacacion != "Anual")
                {
                    response.EsValida = false;
                    response.MotivoInvalidez = "Solo se pueden reprogramar vacaciones anuales";
                    return new ApiResponse<ValidarReprogramacionResponse>(true, response, null);
                }

                if (vacacionOriginal.EstadoVacacion != "Activa")
                {
                    response.EsValida = false;
                    response.MotivoInvalidez = "La vacación no está activa";
                    return new ApiResponse<ValidarReprogramacionResponse>(true, response, null);
                }

                // Ni la fecha original ni la nueva se obligan a futuro: esta
                // validación previa tiene que decir lo mismo que la captura real
                // (ver SolicitarReprogramacionAsync), o el modal bloquea papeletas
                // que el backend sí acepta. La papeletería del sindicato es
                // retroactiva por naturaleza.

                var esDiaInhabil = await _db.DiasInhabiles
                    .AnyAsync(d => d.Fecha == request.FechaNueva);

                if (esDiaInhabil)
                {
                    response.EsValida = false;
                    response.MotivoInvalidez = "No se puede reprogramar una vacación a un día inhábil o festivo";
                    return new ApiResponse<ValidarReprogramacionResponse>(true, response, null);
                }

                // Misma regla que la captura real (SolicitarReprogramacionAsync).
                var motivoFechaNueva = await DiasNoCapturables.MotivoFechaNuevaAsync(_db, request.EmpleadoId, request.FechaNueva);
                if (motivoFechaNueva != null)
                {
                    response.EsValida = false;
                    response.MotivoInvalidez = motivoFechaNueva;
                    return new ApiResponse<ValidarReprogramacionResponse>(true, response, null);
                }

                var conflicto = await _db.VacacionesProgramadas
                    .AnyAsync(v => v.EmpleadoId == request.EmpleadoId &&
                                   v.FechaVacacion == request.FechaNueva &&
                                   v.EstadoVacacion == "Activa");

                if (conflicto)
                {
                    response.EsValida = false;
                    response.MotivoInvalidez = "Ya existe una vacación programada para esa fecha";
                    return new ApiResponse<ValidarReprogramacionResponse>(true, response, null);
                }

                var validacionRequest = new ValidacionDisponibilidadRequest
                {
                    EmpleadoId = request.EmpleadoId,
                    Fecha = request.FechaNueva
                };

                var validacionResponse = await _ausenciaService.ValidarDisponibilidadDiaAsync(validacionRequest);

                if (validacionResponse.Success && validacionResponse.Data != null)
                {
                    response.PorcentajeCalculado = validacionResponse.Data.PorcentajeAusenciaConEmpleado;
                    response.PorcentajeMaximo = validacionResponse.Data.PorcentajeMaximoPermitido;

                    if (!validacionResponse.Data.DiaDisponible)
                    {
                        response.Advertencias.Add($"El día excede el porcentaje de ausencia permitido ({response.PorcentajeMaximo}%). Requerirá aprobación del jefe de área.");
                    }
                }

                var configuracion = await _db.ConfiguracionVacaciones
                    .OrderByDescending(c => c.CreatedAt)
                    .FirstOrDefaultAsync();

                // Igual que en SolicitarReprogramacionAsync: la preparación del año
                // siguiente (periodo "ProgramacionAnual") no cierra la reprogramación
                // del año vigente; solo "Cerrado" amerita la advertencia.
                if (configuracion == null || configuracion.PeriodoActual == "Cerrado")
                {
                    response.Advertencias.Add("El periodo de vacaciones está cerrado");
                }

                return new ApiResponse<ValidarReprogramacionResponse>(true, response, null);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al validar reprogramación");
                return new ApiResponse<ValidarReprogramacionResponse>(false, null,
                    $"Error inesperado: {ex.Message}");
            }
        }

        public async Task<ApiResponse<object>> CancelarSolicitudAsync(int solicitudId, int usuarioId)
        {
            var solicitud = await _db.SolicitudesReprogramacion
                .FirstOrDefaultAsync(s => s.Id == solicitudId);

            if (solicitud == null)
                return new ApiResponse<object>(false, null, "Solicitud no encontrada");

            if (solicitud.EstadoSolicitud != "Pendiente")
                return new ApiResponse<object>(false, null, "Solo se pueden cancelar solicitudes pendientes");

            if (solicitud.SolicitadoPorId != usuarioId)
            {
                var usuario = await _db.Users.Include(u => u.Roles).FirstOrDefaultAsync(u => u.Id == usuarioId);
                bool esSuperUsuario = usuario != null && RolesHelper.TieneRol(usuario.Roles, "SuperUsuario", "Super Usuario");
                if (!esSuperUsuario)
                    return new ApiResponse<object>(false, null, "No tienes permiso para cancelar esta solicitud");
            }

            solicitud.EstadoSolicitud = "Cancelada";
            solicitud.FechaRespuesta = DateTime.Now;
            solicitud.UpdatedAt = DateTime.Now;
            await _db.SaveChangesAsync();

            return new ApiResponse<object>(true, null, "Solicitud cancelada correctamente");
        }
    }
}