using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using tiempo_libre.DTOs;
using tiempo_libre.Models;
using tiempo_libre.Services;

namespace tiempo_libre.Controllers
{
    /// <summary>
    /// Permisos del archivo de SAP guardados con el día y el mes invertidos:
    /// listarlos y regresarlos a su fecha. Solo superusuario.
    /// </summary>
    [ApiController]
    [Route("api/permisos-incapacidades/fechas-invertidas")]
    [Authorize(Roles = "SuperUsuario")]
    public class FechasInvertidasSapController : ControllerBase
    {
        private readonly FechasInvertidasSapService _servicio;
        private readonly ILogger<FechasInvertidasSapController> _logger;

        public FechasInvertidasSapController(FechasInvertidasSapService servicio, ILogger<FechasInvertidasSapController> logger)
        {
            _servicio = servicio;
            _logger = logger;
        }

        [HttpGet]
        public async Task<IActionResult> Listar()
        {
            try
            {
                var datos = await _servicio.ListarAsync();
                return Ok(new ApiResponse<FechasInvertidasSapResponse>(true, datos, null));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al listar los permisos de SAP con fecha invertida");
                return StatusCode(500, new ApiResponse<FechasInvertidasSapResponse>(false, null, $"Error inesperado: {ex.Message}"));
            }
        }

        [HttpPost("corregir")]
        public async Task<IActionResult> Corregir([FromBody] CorregirFechasInvertidasRequest request)
        {
            try
            {
                var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userIdClaim) || !int.TryParse(userIdClaim, out var usuarioId) || usuarioId <= 0)
                    return Unauthorized(new ApiResponse<object>(false, null, "No se pudo identificar el usuario"));

                var respuesta = await _servicio.CorregirAsync(request?.Ids ?? new(), usuarioId);
                return respuesta.Success ? Ok(respuesta) : BadRequest(respuesta);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al corregir los permisos de SAP con fecha invertida");
                return StatusCode(500, new ApiResponse<CorregirFechasInvertidasResponse>(false, null, $"Error inesperado: {ex.Message}"));
            }
        }
    }
}
