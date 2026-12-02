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
            var desde = Invertir(p.Desde);
            var hasta = Invertir(p.Hasta);
            if (desde == null || hasta == null) return null;
            if (desde.Value == p.Desde && hasta.Value == p.Hasta) return null;
            if (hasta.Value < desde.Value) return null;

            var carga = DateOnly.FromDateTime(p.FechaRegistro);
            if (desde.Value > carga || p.Desde <= carga) return null;
            return (desde.Value, hasta.Value);
        }

        public async Task<FechasInvertidasSapResponse> ListarAsync()
        {
            var filas = await _db.PermisosEIncapacidadesSAP
                .AsNoTracking()
                .Where(p => !p.EsRegistroManual && p.FechaSolicitud == null && p.ClAbPre != null)
                .ToListAsync();

            var candidatos = filas
                .Select(p => (Fila: p, Probables: FechasProbables(p)))
                .Where(x => x.Probables != null)
                .ToList();

            var respuesta = new FechasInvertidasSapResponse { FechaConsulta = DateTime.Now };
            if (candidatos.Count == 0) return respuesta;

            var nominas = candidatos.Select(c => c.Fila.Nomina).Distinct().ToList();
            var empleados = (await _db.Users
                .AsNoTracking()
                .Where(u => u.Nomina != null && nominas.Contains(u.Nomina.Value))
                .Select(u => new
                {
                    u.Id,
                    Nomina = u.Nomina!.Value,
                    u.FullName,
                    Grupo = u.Grupo != null ? u.Grupo.Rol : null,
                    Area = u.Grupo != null ? u.Grupo.Area.NombreGeneral : null
                })
                .ToListAsync())
                .GroupBy(u => u.Nomina)
                .ToDictionary(g => g.Key, g => g.First());

            // Vacaciones vigentes de la app de esos empleados: la evidencia para las 1100.
            var ids = empleados.Values.Select(e => e.Id).ToList();
            var vacaciones = (await _db.VacacionesProgramadas
                .AsNoTracking()
                .Where(v => ids.Contains(v.EmpleadoId) && v.EstadoVacacion == "Activa")
                .Select(v => new { v.EmpleadoId, v.FechaVacacion })
                .ToListAsync())
                .Select(v => (v.EmpleadoId, v.FechaVacacion))
                .ToHashSet();

            var porLlave = filas
                .GroupBy(p => (p.Nomina, p.ClAbPre, p.Desde))
                .ToDictionary(g => g.Key, g => g.Select(p => p.Id).ToList());

            foreach (var (fila, probables) in candidatos)
            {
                var (desde, hasta) = probables!.Value;
                empleados.TryGetValue(fila.Nomina, out var emp);
                var carga = DateOnly.FromDateTime(fila.FechaRegistro);

                var gemelo = porLlave.TryGetValue((fila.Nomina, fila.ClAbPre, desde), out var iguales)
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
                    var enGuardada = emp != null && vacaciones.Contains((emp.Id, fila.Desde));
                    if (enCorregida && !enGuardada)
                    {
                        confianza = "Alta";
                        motivo = $"La app tiene su vacación el {desde:dd/MM/yyyy} y no el {fila.Desde:dd/MM/yyyy}.";
                    }
                    else
                    {
                        confianza = "Revisar en SAP";
                        motivo = "Las vacaciones sí se cargan por adelantado: confirmar la fecha en SAP.";
                    }
                }
                else if (fila.Desde.DayNumber - carga.DayNumber > DiasDeAnticipacionCreible)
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
                    Nomina = fila.Nomina,
                    Nombre = emp?.FullName ?? fila.Nombre,
                    NombreArea = emp?.Area ?? string.Empty,
                    NombreGrupo = emp?.Grupo ?? string.Empty,
                    ClAbPre = fila.ClAbPre,
                    Clase = string.IsNullOrWhiteSpace(fila.ClaseAbsentismo) ? $"Clase {fila.ClAbPre}" : fila.ClaseAbsentismo!,
                    DesdeGuardada = fila.Desde,
                    HastaGuardada = fila.Hasta,
                    DesdeProbable = desde,
                    HastaProbable = hasta,
                    FechaCarga = fila.FechaRegistro,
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

            var filas = await _db.PermisosEIncapacidadesSAP.Where(p => ids.Contains(p.Id)).ToListAsync();
            foreach (var id in ids.Where(id => filas.All(f => f.Id != id)))
                resultado.Omitidos.Add($"Registro {id}: ya no existe.");

            foreach (var fila in filas)
            {
                var probables = FechasProbables(fila);
                if (probables == null)
                {
                    resultado.Omitidos.Add($"Nómina {fila.Nomina}, {fila.Desde:dd/MM/yyyy}: no es un registro del archivo de SAP con la fecha invertida.");
                    continue;
                }
                var (desde, hasta) = probables.Value;

                var yaExiste = await _db.PermisosEIncapacidadesSAP.AnyAsync(p =>
                    p.Id != fila.Id && p.Nomina == fila.Nomina && p.ClAbPre == fila.ClAbPre &&
                    p.Desde == desde && !p.EsRegistroManual);

                _logger.LogWarning(
                    "Fecha invertida de SAP corregida por usuario {UsuarioId}: permiso {Id}, nómina {Nomina}, clase {Clase}, {DesdeAntes:yyyy-MM-dd}..{HastaAntes:yyyy-MM-dd} -> {Desde:yyyy-MM-dd}..{Hasta:yyyy-MM-dd} ({Accion})",
                    usuarioId, fila.Id, fila.Nomina, fila.ClAbPre, fila.Desde, fila.Hasta, desde, hasta,
                    yaExiste ? "se quitó el repetido" : "se corrigió");

                if (yaExiste)
                {
                    _db.PermisosEIncapacidadesSAP.Remove(fila);
                    resultado.DuplicadosQuitados++;
                    continue;
                }

                var nota = $"[Fecha corregida el {DateTime.Now:dd/MM/yyyy}: día y mes venían invertidos; antes {fila.Desde:dd/MM/yyyy} a {fila.Hasta:dd/MM/yyyy}]";
                var observaciones = string.IsNullOrWhiteSpace(fila.Observaciones) ? nota : $"{fila.Observaciones} {nota}";
                fila.Observaciones = observaciones.Length > 500 ? observaciones.Substring(0, 500) : observaciones;
                fila.Desde = desde;
                fila.Hasta = hasta;
                resultado.Corregidos++;
            }

            await _db.SaveChangesAsync();
            return new ApiResponse<CorregirFechasInvertidasResponse>(true, resultado, null);
        }
    }
}
