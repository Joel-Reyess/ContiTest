using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using tiempo_libre.DTOs;
using tiempo_libre.Models;

namespace tiempo_libre.Services
{
    /// <summary>
    /// Permisos del archivo de SAP que quedaron guardados con el día y el mes
    /// invertidos (2-dic-2026).
    ///
    /// Hasta el arreglo del 31-jul-2026 la sincronización leía la fecha de SAP con
    /// la cultura del servidor: "12/01/2026" (12 de enero) se guardaba como 1 de
    /// diciembre, sin error. El arreglo corrigió las cargas nuevas, pero lo que ya
    /// estaba guardado se quedó así, y esos registros siguen pintando su letra en
    /// el mes equivocado. Caso que lo destapó: una "V" y una "S" el 1-dic-2026 en
    /// Banbury, cargadas el 14-ene-2026, que en SAP son del 12-ene.
    ///
    /// Un registro es candidato cuando, al regresar día y mes a su lugar, la fecha
    /// cae en o antes del día en que se cargó, y como está guardado cae después:
    /// el archivo de SAP reporta lo que ya pasó, no lo de meses adelante. Con las
    /// vacaciones (1100) eso no basta —sí se cargan por adelantado—, así que ahí
    /// se pide además que la app tenga la vacación en la fecha corregida y no en
    /// la guardada. Lo demás sale como "Revisar en SAP" y decide el superusuario.
    ///
    /// Solo se tocan registros del archivo de SAP: ni capturas a mano ni solicitudes.
    /// </summary>
    public class FechasInvertidasSapService
    {
        private const int DiasDeAnticipacionCreible = 45;

        private readonly FreeTimeDbContext _db;
        private readonly ILogger<FechasInvertidasSapService> _logger;

        public FechasInvertidasSapService(FreeTimeDbContext db, ILogger<FechasInvertidasSapService> logger)
        {
            _db = db;
            _logger = logger;
        }

        /// <summary>Regresa día y mes a su lugar. Null si la fecha no se pudo haber invertido.</summary>
        public static DateOnly? Invertir(DateOnly f)
        {
            // Con día mayor a 12 no hay mes que valga; con día igual al mes no cambia nada.
            if (f.Day > 12) return null;
            return new DateOnly(f.Year, f.Day, f.Month);
        }

        /// <summary>
        /// Las fechas con el día y el mes en su lugar, si el registro pudo guardarse
        /// invertido: cargado del archivo, y la fecha corregida ya había pasado (o
        /// era de ese día) cuando se cargó, mientras que la guardada era futura.
        /// </summary>
        public static (DateOnly Desde, DateOnly Hasta)? FechasProbables(PermisosEIncapacidadesSAP p)
        {
            if (p.EsRegistroManual || p.FechaSolicitud != null) return null;
            return FechasProbables(p.Desde, p.Hasta, p.FechaRegistro);
        }

        /// <summary>Igual, con los valores sueltos: en filas viejas cualquiera puede venir vacío.</summary>
        public static (DateOnly Desde, DateOnly Hasta)? FechasProbables(DateOnly? desdeGuardada, DateOnly? hastaGuardada, DateTime? fechaRegistro)
        {
            if (desdeGuardada == null || hastaGuardada == null || fechaRegistro == null) return null;
            var desde = Invertir(desdeGuardada.Value);
            var hasta = Invertir(hastaGuardada.Value);
            if (desde == null || hasta == null) return null;
            if (desde.Value == desdeGuardada.Value && hasta.Value == hastaGuardada.Value) return null;
            if (hasta.Value < desde.Value) return null;

            var carga = DateOnly.FromDateTime(fechaRegistro.Value);
            if (desde.Value > carga || desdeGuardada.Value <= carga) return null;
            return (desde.Value, hasta.Value);
        }

        // ---------------------------------------------------------------------
        // Lectura tolerante a vacíos (3-dic-2026). En la base del cliente hay
        // filas viejas con NULL en columnas que el modelo da por obligatorias
        // (nombre, fechas, nómina, fecha de carga; también nombres de empleado).
        // EF truena con "Data is Null" al leerlas como entidad, así que aquí se
        // leen solo las columnas necesarias y todas como opcionales. Con SQL
        // Server va por SQL directo; con la base en memoria de las pruebas, por LINQ.
        // ---------------------------------------------------------------------

        public sealed class FilaPermisoSap
        {
            public int Id { get; set; }
            public int? Nomina { get; set; }
            public string? Nombre { get; set; }
            public DateOnly? Desde { get; set; }
            public DateOnly? Hasta { get; set; }
            public int? ClAbPre { get; set; }
            public string? ClaseAbsentismo { get; set; }
            public DateTime? FechaRegistro { get; set; }
            public string? Observaciones { get; set; }
        }

        public sealed class FilaEmpleado
        {
            public int Id { get; set; }
            public int? Nomina { get; set; }
            public string? FullName { get; set; }
            public string? Grupo { get; set; }
            public string? Area { get; set; }
        }

        public sealed class FilaVacacion
        {
            public int? EmpleadoId { get; set; }
            public DateOnly? FechaVacacion { get; set; }
        }

        private string Tabla<T>() where T : class
        {
            var tipo = _db.Model.FindEntityType(typeof(T))!;
            return $"[{tipo.GetSchema() ?? "dbo"}].[{tipo.GetTableName()}]";
        }

        private static string ListaEnteros(IEnumerable<int> valores) => string.Join(",", valores.Distinct());

        /// <summary>Permisos del archivo de SAP (ni manuales ni solicitudes). Con ids, solo esos.</summary>
        private async Task<List<FilaPermisoSap>> LeerPermisosSapAsync(List<int>? ids = null)
        {
            if (ids != null && ids.Count == 0) return new List<FilaPermisoSap>();
            if (_db.Database.IsRelational())
            {
                var sql = "SELECT Id, Nomina, Nombre, Desde, Hasta, ClAbPre, ClaseAbsentismo, FechaRegistro, Observaciones " +
                          $"FROM {Tabla<PermisosEIncapacidadesSAP>()} " +
                          "WHERE EsRegistroManual = 0 AND FechaSolicitud IS NULL AND ClAbPre IS NOT NULL";
                if (ids != null) sql += $" AND Id IN ({ListaEnteros(ids)})";
                return await _db.Database.SqlQueryRaw<FilaPermisoSap>(sql).ToListAsync();
            }

            var q = _db.PermisosEIncapacidadesSAP.AsNoTracking()
                .Where(p => !p.EsRegistroManual && p.FechaSolicitud == null && p.ClAbPre != null);
            if (ids != null) q = q.Where(p => ids.Contains(p.Id));
            return await q.Select(p => new FilaPermisoSap
            {
                Id = p.Id, Nomina = p.Nomina, Nombre = p.Nombre, Desde = p.Desde, Hasta = p.Hasta,
                ClAbPre = p.ClAbPre, ClaseAbsentismo = p.ClaseAbsentismo, FechaRegistro = p.FechaRegistro,
                Observaciones = p.Observaciones
            }).ToListAsync();
        }

        private async Task<List<FilaEmpleado>> LeerEmpleadosAsync(List<int> nominas)
        {
            if (nominas.Count == 0) return new List<FilaEmpleado>();
            if (_db.Database.IsRelational())
            {
                var sql = "SELECT u.Id, u.Nomina, u.FullName, g.Rol AS Grupo, a.NombreGeneral AS Area " +
                          $"FROM {Tabla<User>()} u " +
                          $"LEFT JOIN {Tabla<Grupo>()} g ON g.GrupoId = u.GrupoId " +
                          $"LEFT JOIN {Tabla<Area>()} a ON a.AreaId = g.AreaId " +
                          $"WHERE u.Nomina IN ({ListaEnteros(nominas)})";
                return await _db.Database.SqlQueryRaw<FilaEmpleado>(sql).ToListAsync();
            }

            return await _db.Users.AsNoTracking()
                .Where(u => u.Nomina != null && nominas.Contains(u.Nomina.Value))
                .Select(u => new FilaEmpleado
                {
                    Id = u.Id, Nomina = u.Nomina, FullName = u.FullName,
                    Grupo = u.Grupo != null ? u.Grupo.Rol : null,
                    Area = u.Grupo != null ? u.Grupo.Area.NombreGeneral : null
                }).ToListAsync();
        }

        private async Task<List<FilaVacacion>> LeerVacacionesActivasAsync(List<int> empleadoIds)
        {
            if (empleadoIds.Count == 0) return new List<FilaVacacion>();
            if (_db.Database.IsRelational())
            {
                var sql = "SELECT EmpleadoId, FechaVacacion " +
                          $"FROM {Tabla<VacacionesProgramadas>()} " +
                          $"WHERE EstadoVacacion = 'Activa' AND EmpleadoId IN ({ListaEnteros(empleadoIds)})";
                return await _db.Database.SqlQueryRaw<FilaVacacion>(sql).ToListAsync();
            }

            return await _db.VacacionesProgramadas.AsNoTracking()
                .Where(v => empleadoIds.Contains(v.EmpleadoId) && v.EstadoVacacion == "Activa")
                .Select(v => new FilaVacacion { EmpleadoId = v.EmpleadoId, FechaVacacion = v.FechaVacacion })
                .ToListAsync();
        }

        public async Task<FechasInvertidasSapResponse> ListarAsync()
        {
            var filas = await LeerPermisosSapAsync();

            var candidatos = filas
                .Select(p => (Fila: p, Probables: FechasProbables(p.Desde, p.Hasta, p.FechaRegistro)))
                .Where(x => x.Probables != null && x.Fila.Nomina != null)
                .ToList();

            var respuesta = new FechasInvertidasSapResponse { FechaConsulta = DateTime.Now };
            if (candidatos.Count == 0) return respuesta;

            var nominas = candidatos.Select(c => c.Fila.Nomina!.Value).Distinct().ToList();
            var empleados = (await LeerEmpleadosAsync(nominas))
                .Where(u => u.Nomina != null)
                .GroupBy(u => u.Nomina!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            // Vacaciones vigentes de la app de esos empleados: la evidencia para las 1100.
            var ids = empleados.Values.Select(e => e.Id).ToList();
            var vacaciones = (await LeerVacacionesActivasAsync(ids))
                .Where(v => v.EmpleadoId != null && v.FechaVacacion != null)
                .Select(v => (v.EmpleadoId!.Value, v.FechaVacacion!.Value))
                .ToHashSet();

            var porLlave = filas
                .Where(p => p.Nomina != null && p.Desde != null)
                .GroupBy(p => (p.Nomina!.Value, p.ClAbPre, p.Desde!.Value))
                .ToDictionary(g => g.Key, g => g.Select(p => p.Id).ToList());

            foreach (var (fila, probables) in candidatos)
            {
                var (desde, hasta) = probables!.Value;
                var nomina = fila.Nomina!.Value;
                var desdeGuardada = fila.Desde!.Value;
                var hastaGuardada = fila.Hasta!.Value;
                var fechaCarga = fila.FechaRegistro!.Value;
                empleados.TryGetValue(nomina, out var emp);
                var carga = DateOnly.FromDateTime(fechaCarga);

                var gemelo = porLlave.TryGetValue((nomina, fila.ClAbPre, desde), out var iguales)
                    && iguales.Any(id => id != fila.Id);

                string confianza, motivo;
                if (gemelo)
                {
                    confianza = "Alta";
                    motivo = "Ya existe el mismo registro con la fecha correcta; este es el repetido.";
                }
                else if (fila.ClAbPre == 1100)
                {
                    var enCorregida = emp != null && vacaciones.Contains((emp.Id, desde));
                    var enGuardada = emp != null && vacaciones.Contains((emp.Id, desdeGuardada));
                    if (enCorregida && !enGuardada)
                    {
                        confianza = "Alta";
                        motivo = $"La app tiene su vacación el {desde:dd/MM/yyyy} y no el {desdeGuardada:dd/MM/yyyy}.";
                    }
                    else
                    {
                        confianza = "Revisar en SAP";
                        motivo = "Las vacaciones sí se cargan por adelantado: confirmar la fecha en SAP.";
                    }
                }
                else if (desdeGuardada.DayNumber - carga.DayNumber > DiasDeAnticipacionCreible)
                {
                    confianza = "Alta";
                    motivo = $"Se cargó el {carga:dd/MM/yyyy}: un permiso o incapacidad no se reporta con tanta anticipación.";
                }
                else
                {
                    confianza = "Revisar en SAP";
                    motivo = "Puede ser un permiso capturado con unos días de anticipación: confirmar en SAP.";
                }

                respuesta.Registros.Add(new FechaInvertidaSapDto
                {
                    Id = fila.Id,
                    Nomina = nomina,
                    Nombre = !string.IsNullOrWhiteSpace(emp?.FullName) ? emp!.FullName! : fila.Nombre ?? string.Empty,
                    NombreArea = emp?.Area ?? string.Empty,
                    NombreGrupo = emp?.Grupo ?? string.Empty,
                    ClAbPre = fila.ClAbPre,
                    Clase = string.IsNullOrWhiteSpace(fila.ClaseAbsentismo) ? $"Clase {fila.ClAbPre}" : fila.ClaseAbsentismo!,
                    DesdeGuardada = desdeGuardada,
                    HastaGuardada = hastaGuardada,
                    DesdeProbable = desde,
                    HastaProbable = hasta,
                    FechaCarga = fechaCarga,
                    Confianza = confianza,
                    Motivo = motivo,
                    YaExisteConFechaCorrecta = gemelo
                });
            }

            respuesta.Registros = respuesta.Registros
                .OrderByDescending(r => r.DesdeGuardada)
                .ThenBy(r => r.Nomina)
                .ToList();
            return respuesta;
        }

        /// <summary>
        /// Regresa día y mes a su lugar en los registros elegidos. Si ya existe el
        /// mismo registro con la fecha correcta, el invertido se quita (es el
        /// repetido). Deja nota de la fecha anterior en Observaciones.
        /// </summary>
        public async Task<ApiResponse<CorregirFechasInvertidasResponse>> CorregirAsync(List<int> ids, int usuarioId)
        {
            var resultado = new CorregirFechasInvertidasResponse();
            ids = (ids ?? new List<int>()).Distinct().ToList();
            if (ids.Count == 0)
                return new ApiResponse<CorregirFechasInvertidasResponse>(false, null, "No se eligió ningún registro.");

            // Lectura tolerante: en filas viejas puede venir vacía cualquier columna
            // (nombre, fecha de carga...). Al escribir solo se tocan Desde, Hasta y
            // Observaciones; lo demás se queda como estaba.
            var filas = await LeerPermisosSapAsync(ids);
            foreach (var id in ids.Where(id => filas.All(f => f.Id != id)))
                resultado.Omitidos.Add($"Registro {id}: ya no existe o no viene del archivo de SAP.");

            var relacional = _db.Database.IsRelational();
            await using var tx = relacional ? await _db.Database.BeginTransactionAsync() : null;
            var tabla = Tabla<PermisosEIncapacidadesSAP>();

            foreach (var fila in filas)
            {
                var probables = FechasProbables(fila.Desde, fila.Hasta, fila.FechaRegistro);
                if (probables == null || fila.Nomina == null)
                {
                    resultado.Omitidos.Add($"Nómina {fila.Nomina}, {fila.Desde:dd/MM/yyyy}: no es un registro del archivo de SAP con la fecha invertida.");
                    continue;
                }
                var (desde, hasta) = probables.Value;
                var desdeAntes = fila.Desde!.Value;
                var hastaAntes = fila.Hasta!.Value;

                var yaExiste = await _db.PermisosEIncapacidadesSAP.AnyAsync(p =>
                    p.Id != fila.Id && p.Nomina == fila.Nomina && p.ClAbPre == fila.ClAbPre &&
                    p.Desde == desde && !p.EsRegistroManual);

                var nota = $"[Fecha corregida el {DateTime.Now:dd/MM/yyyy}: día y mes venían invertidos; antes {desdeAntes:dd/MM/yyyy} a {hastaAntes:dd/MM/yyyy}]";
                var observaciones = string.IsNullOrWhiteSpace(fila.Observaciones) ? nota : $"{fila.Observaciones} {nota}";
                if (observaciones.Length > 500) observaciones = observaciones.Substring(0, 500);

                int cambiados;
                if (relacional)
                {
                    // Solo si sigue con las fechas que se revisaron (nadie la movió mientras tanto).
                    var antes = desdeAntes.ToDateTime(TimeOnly.MinValue);
                    var antesHasta = hastaAntes.ToDateTime(TimeOnly.MinValue);
                    cambiados = yaExiste
                        ? await _db.Database.ExecuteSqlRawAsync(
                            $"DELETE FROM {tabla} WHERE Id = {{0}} AND Desde = {{1}} AND Hasta = {{2}}",
                            fila.Id, antes, antesHasta)
                        : await _db.Database.ExecuteSqlRawAsync(
                            $"UPDATE {tabla} SET Desde = {{0}}, Hasta = {{1}}, Observaciones = {{2}} WHERE Id = {{3}} AND Desde = {{4}} AND Hasta = {{5}}",
                            desde.ToDateTime(TimeOnly.MinValue), hasta.ToDateTime(TimeOnly.MinValue), observaciones,
                            fila.Id, antes, antesHasta);
                }
                else
                {
                    var entidad = await _db.PermisosEIncapacidadesSAP.FirstOrDefaultAsync(p => p.Id == fila.Id && p.Desde == desdeAntes && p.Hasta == hastaAntes);
                    cambiados = entidad == null ? 0 : 1;
                    if (entidad != null)
                    {
                        if (yaExiste) _db.PermisosEIncapacidadesSAP.Remove(entidad);
                        else { entidad.Desde = desde; entidad.Hasta = hasta; entidad.Observaciones = observaciones; }
                    }
                }

                if (cambiados == 0)
                {
                    resultado.Omitidos.Add($"Nómina {fila.Nomina}, {desdeAntes:dd/MM/yyyy}: cambió mientras se revisaba; vuelve a consultar.");
                    continue;
                }

                _logger.LogWarning(
                    "Fecha invertida de SAP corregida por usuario {UsuarioId}: permiso {Id}, nómina {Nomina}, clase {Clase}, {DesdeAntes:yyyy-MM-dd}..{HastaAntes:yyyy-MM-dd} -> {Desde:yyyy-MM-dd}..{Hasta:yyyy-MM-dd} ({Accion})",
                    usuarioId, fila.Id, fila.Nomina, fila.ClAbPre, desdeAntes, hastaAntes, desde, hasta,
                    yaExiste ? "se quitó el repetido" : "se corrigió");
                if (yaExiste) resultado.DuplicadosQuitados++;
                else resultado.Corregidos++;
            }

            if (!relacional) await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            return new ApiResponse<CorregirFechasInvertidasResponse>(true, resultado, null);
        }
    }
}
