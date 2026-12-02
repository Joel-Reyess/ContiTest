using System;
using System.Collections.Generic;

namespace tiempo_libre.DTOs
{
    // Permisos del archivo de SAP guardados con el día y el mes invertidos (2-dic-2026).
    public class FechasInvertidasSapResponse
    {
        public DateTime FechaConsulta { get; set; }
        public List<FechaInvertidaSapDto> Registros { get; set; } = new();
    }

    public class FechaInvertidaSapDto
    {
        public int Id { get; set; }
        public int Nomina { get; set; }
        public string Nombre { get; set; } = string.Empty;
        public string NombreArea { get; set; } = string.Empty;
        public string NombreGrupo { get; set; } = string.Empty;
        public int? ClAbPre { get; set; }
        public string Clase { get; set; } = string.Empty;
        // Como está guardado hoy (y como se pinta en el calendario).
        public DateOnly DesdeGuardada { get; set; }
        public DateOnly HastaGuardada { get; set; }
        // Con el día y el mes en su lugar.
        public DateOnly DesdeProbable { get; set; }
        public DateOnly HastaProbable { get; set; }
        public DateTime FechaCarga { get; set; }
        // "Alta" o "Revisar en SAP".
        public string Confianza { get; set; } = string.Empty;
        public string Motivo { get; set; } = string.Empty;
        // Ya hay otro registro igual con la fecha correcta: al corregir, este se quita.
        public bool YaExisteConFechaCorrecta { get; set; }
    }

    public class CorregirFechasInvertidasRequest
    {
        public List<int> Ids { get; set; } = new();
    }

    public class CorregirFechasInvertidasResponse
    {
        public int Corregidos { get; set; }
        public int DuplicadosQuitados { get; set; }
        public List<string> Omitidos { get; set; } = new();
    }
}
