using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using tiempo_libre.Helpers;
using tiempo_libre.Models;

namespace tiempo_libre.Services
{
    /// <summary>
    /// Días en los que no se puede poner una vacación ni un día por la empresa:
    /// festivos (DiasInhabiles) y descansos del rol del grupo (15-dic-2026).
    ///
    /// La pantalla del operador ya los rechazaba, pero la captura manual del jefe
    /// y del superusuario, y las reprogramaciones a una fecha nueva, no revisaban
    /// el descanso (caso: 24 y 25 de noviembre de 2027, descansos por rol,
    /// quedaron como vacación). El descanso sale del mismo calendario de grupo
    /// que usa la captura del operador, que ya incluye el domingo no laborable de
    /// su unidad.
    /// </summary>
    public static class DiasNoCapturables
    {
        private static readonly CultureInfo EsMx = new("es-MX");

        public static string Listar(IEnumerable<DateOnly> fechas) =>
            string.Join(", ", fechas.OrderBy(f => f).Select(f => f.ToString("ddd dd/MM/yyyy", EsMx)));

        public static async Task<List<DateOnly>> FestivosAsync(FreeTimeDbContext db, IReadOnlyCollection<DateOnly> fechas)
        {
            if (fechas.Count == 0) return new List<DateOnly>();
            var lista = fechas.Distinct().ToList();
            return (await db.DiasInhabiles
                    .Where(d => lista.Contains(d.Fecha))
                    .Select(d => d.Fecha)
                    .Distinct()
                    .ToListAsync())
                .OrderBy(f => f)
                .ToList();
        }

        public static async Task<List<DateOnly>> DescansosPorRolAsync(FreeTimeDbContext db, int? grupoId,
            IReadOnlyCollection<DateOnly> fechas, ILogger? logger = null)
        {
            var descansos = new List<DateOnly>();
            if (!grupoId.HasValue || fechas.Count == 0) return descansos;

            var calendario = new CalendarioGrupoService(db);
            // El calendario del grupo acepta hasta 365 días por consulta: se pide por año.
            foreach (var porAnio in fechas.Distinct().GroupBy(f => f.Year))
            {
                var desde = porAnio.Min().ToDateTime(TimeOnly.MinValue);
                var hasta = porAnio.Max().AddDays(1).ToDateTime(TimeOnly.MinValue);
                var respuesta = await calendario.ObtenerCalendarioGrupoAsync(grupoId.Value, desde, hasta);
                if (!respuesta.Success || respuesta.Data == null)
                {
                    logger?.LogWarning("No se pudo revisar el descanso del rol del grupo {GrupoId}: {Error}", grupoId, respuesta.ErrorMsg);
                    continue;
                }
                var turnos = respuesta.Data.Calendario
                    .GroupBy(c => DateOnly.FromDateTime(c.Fecha))
                    .ToDictionary(g => g.Key, g => g.First().Turno);
                descansos.AddRange(porAnio.Where(f => turnos.TryGetValue(f, out var t) && TurnosHelper.EsDescanso(t)));
            }
            return descansos.OrderBy(f => f).ToList();
        }

        /// <summary>
        /// Motivo para rechazar la fecha nueva de una reprogramación o edición, o
        /// null si se puede usar.
        /// </summary>
        public static async Task<string?> MotivoFechaNuevaAsync(FreeTimeDbContext db, int empleadoId, DateOnly fecha, ILogger? logger = null)
        {
            var una = new[] { fecha };
            if ((await FestivosAsync(db, una)).Count > 0)
                return $"La fecha nueva ({Listar(una)}) es día inhábil (festivo).";

            var grupoId = await db.Users.Where(u => u.Id == empleadoId).Select(u => u.GrupoId).FirstOrDefaultAsync();
            if ((await DescansosPorRolAsync(db, grupoId, una, logger)).Count > 0)
                return $"La fecha nueva ({Listar(una)}) es día de descanso por su rol.";

            return null;
        }
    }
}
