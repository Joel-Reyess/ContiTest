using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace tiempo_libre.DTOs
{
    public class CalendarioGrupoRequest
    {
        [Required(ErrorMessage = "La fecha de inicio es requerida")]
        public DateTime Inicio { get; set; }
        
        [Required(ErrorMessage = "La fecha de fin es requerida")]
        public DateTime Fin { get; set; }
    }

    public class CalendarioGrupoDiaDto
    {
        public DateTime Fecha { get; set; }
        public string Turno { get; set; } = string.Empty;
        public string Tipo { get; set; } = string.Empty;
        public string? Incidencia { get; set; }
        public string? TipoIncidencia { get; set; }
    }

    public class CalendarioGrupoResponse
    {
        public int GrupoId { get; set; }
        public string NombreGrupo { get; set; } = string.Empty;
        public string Regla { get; set; } = string.Empty;
        public DateTime FechaInicio { get; set; }
        public DateTime FechaFin { get; set; }
        public List<CalendarioGrupoDiaDto> Calendario { get; set; } = new();
    }

    public class CalendarioUsuarioRequest
    {
        [Required(ErrorMessage = "La fecha de inicio es requerida")]
        public DateTime Inicio { get; set; }

        [Required(ErrorMessage = "La fecha de fin es requerida")]
        public DateTime Fin { get; set; }
    }

    public class CalendarioUsuarioResponse
    {
        public int UsuarioId { get; set; }
        public string NombreCompleto { get; set; } = string.Empty;
        public int? GrupoId { get; set; }
        public string? NombreGrupo { get; set; }
        public string? Regla { get; set; }
        public DateTime FechaInicio { get; set; }
        public DateTime FechaFin { get; set; }
        public List<CalendarioGrupoDiaDto> Calendario { get; set; } = new();
    }

    // ¿De dónde viene la marca de un día? (2-dic-2026). Todo lo que la app tiene
    // registrado para un empleado en una fecha, con quién y cuándo lo registró.
    public class OrigenDiaResponse
    {
        public int EmpleadoId { get; set; }
        public int? Nomina { get; set; }
        public string NombreCompleto { get; set; } = string.Empty;
        public DateOnly Fecha { get; set; }
        // Lo que pinta el calendario ese día: "V", "I", "DI" o null (nada).
        public string? MarcaEnCalendario { get; set; }
        public string? TipoEnCalendario { get; set; }
        public List<OrigenDiaRegistroDto> Registros { get; set; } = new();
    }

    public class OrigenDiaRegistroDto
    {
        public int Id { get; set; }
        // "Vacación en la app", "Permiso o incapacidad", "Reprogramación", ...
        public string Fuente { get; set; } = string.Empty;
        public string Descripcion { get; set; } = string.Empty;
        // "Capturado a mano en la app", "Archivo de SAP", "Solicitud", ...
        public string Origen { get; set; } = string.Empty;
        public string Estado { get; set; } = string.Empty;
        // Sigue contando hoy (no está cancelado, rechazado ni en 0 días).
        public bool Vigente { get; set; }
        // Es el registro por el que el calendario pinta la marca de ese día.
        public bool PintaElDia { get; set; }
        public DateTime? FechaRegistro { get; set; }
        public string? RegistradoPor { get; set; }
        public string? Observaciones { get; set; }
    }
}
