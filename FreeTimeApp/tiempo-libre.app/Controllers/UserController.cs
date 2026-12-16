using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Linq;
using System.Collections.Generic;
using tiempo_libre.Helpers;
using tiempo_libre.Models;
using tiempo_libre.DTOs;
using Microsoft.AspNetCore.Http;
using System.Collections.Generic;
using Microsoft.AspNetCore.Authorization;
using tiempo_libre.Middlewares;
using tiempo_libre.Models.Enums;

namespace tiempo_libre.app.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize] // Acceso sólo para usuarios autenticados
    public class UserController : ControllerBase
    {
        private readonly FreeTimeDbContext _dbContext;
        private readonly ILogger<UserController> _logger;

        public UserController(FreeTimeDbContext dbContext, ILogger<UserController> logger)
        {
            _dbContext = dbContext;
            _logger = logger;
        }

        // EP: Modificar la máquina de un usuario
        [HttpPatch("update-maquina/{id}")]
        [Authorize]
        public async Task<IActionResult> UpdateUserMaquina(int id, [FromBody] UpdateMaquinaRequest request)
        {
            var userToUpdate = await _dbContext.Users.Include(u => u.Roles).FirstOrDefaultAsync(u => u.Id == id);
            if (userToUpdate == null)
            {
                _logger.LogWarning("Intento de modificar máquina de usuario inexistente. Id: {Id}", id);
                return NotFound(new ApiResponse<object>(false, null, "Usuario no encontrado"));
            }

            var currentUsername = User.Identity?.Name;
            var currentUser = await _dbContext.Users.Include(u => u.Roles).FirstOrDefaultAsync(u => u.Username == currentUsername);
            if (currentUser == null)
            {
                _logger.LogWarning("Usuario no autenticado al modificar máquina. Id: {Id}", id);
                return Unauthorized(new ApiResponse<object>(false, null, "No hay sesión iniciada"));
            }

            bool hasPermission = RolesHelper.TieneRol(currentUser.Roles,
                "SuperUsuario", "Jefe De Area", "Lider De Grupo", "Ingeniero Industrial");
            if (!hasPermission)
            {
                _logger.LogWarning("Usuario {Username} sin permisos para modificar máquina de usuario {Id}", currentUsername, id);
                return Forbid();
            }

            // Validar que el usuario a modificar tenga el rol Empleado_Sindicalizado
            var empleadoSindicalizadoId = (int)RolEnum.Empleado_Sindicalizado;
            bool isSindicalizado = userToUpdate.Roles.Any(r => r.Id == empleadoSindicalizadoId);
            if (!isSindicalizado)
            {
                _logger.LogWarning("Intento de asignar máquina a usuario sin rol sindicalizado. Id: {Id}", id);
                return BadRequest(new ApiResponse<object>(false, null, "Solo se puede asignar máquina a usuarios con rol Empleado_Sindicalizado"));
            }

            userToUpdate.Maquina = request.Maquina;
            userToUpdate.UpdatedAt = DateTime.UtcNow;
            userToUpdate.UpdatedBy = currentUser.Username;
            await _dbContext.SaveChangesAsync();

            _logger.LogInformation("Máquina modificada para usuario {Id} por {Username}", id, currentUsername);
            var updatedUser = _dbContext.Users
                .Where(u => u.Id == id)
                .Select(u => new
                {
                    u.Id,
                    u.FullName,
                    u.Username,
                    u.Maquina,
                    u.UpdatedAt,
                    u.UpdatedBy
                })
                .FirstOrDefault();
            return Ok(new ApiResponse<object>(true, updatedUser));
        }

        // EP: Corregir la fecha de ingreso de un sindicalizado (reingresos).
        // Cuando alguien reingresa, SAP trae la fecha del reingreso y la app le
        // calcula antigüedad y días programables desde cero. El superusuario
        // captura aquí la fecha original y todo lo que depende de
        // Users.FechaIngreso (bloques, días por antigüedad, constancia) se
        // recalcula con ella.
        [HttpPatch("update-fecha-ingreso/{id}")]
        [Authorize(Roles = "SuperUsuario,Super Usuario")]
        public async Task<IActionResult> UpdateUserFechaIngreso(int id, [FromBody] UpdateFechaIngresoRequest request)
        {
            var userToUpdate = await _dbContext.Users.Include(u => u.Roles).FirstOrDefaultAsync(u => u.Id == id);
            if (userToUpdate == null)
            {
                _logger.LogWarning("Intento de modificar fecha de ingreso de usuario inexistente. Id: {Id}", id);
                return NotFound(new ApiResponse<object>(false, null, "Usuario no encontrado"));
            }

            var hoy = DateOnly.FromDateTime(DateTime.Today);
            if (request.FechaIngreso > hoy)
                return BadRequest(new ApiResponse<object>(false, null, "La fecha de ingreso no puede ser futura"));
            if (request.FechaIngreso.Year < 1950)
                return BadRequest(new ApiResponse<object>(false, null, "La fecha de ingreso no es válida"));

            var anterior = userToUpdate.FechaIngreso;
            userToUpdate.FechaIngreso = request.FechaIngreso;
            userToUpdate.UpdatedAt = DateTime.UtcNow;
            userToUpdate.UpdatedBy = User.Identity?.Name;
            await _dbContext.SaveChangesAsync();

            _logger.LogInformation(
                "Fecha de ingreso del usuario {Id} cambiada de {Anterior} a {Nueva} por {Username}",
                id, anterior, request.FechaIngreso, User.Identity?.Name);

            return Ok(new ApiResponse<object>(true, new
            {
                userToUpdate.Id,
                FechaIngreso = request.FechaIngreso.ToDateTime(TimeOnly.MinValue),
                FechaIngresoAnterior = anterior.HasValue ? anterior.Value.ToDateTime(TimeOnly.MinValue) : (DateTime?)null
            }));
        }

        // EP: Modificar datos de usuario
        [HttpPatch("update/{id}")]
        [Authorize]
        public async Task<IActionResult> UpdateUser(int id, [FromBody] UpdateUserRequest request)
        {
            var userToUpdate = await _dbContext.Users.Include(u => u.Roles).FirstOrDefaultAsync(u => u.Id == id);
            if (userToUpdate == null)
            {
                _logger.LogWarning("Intento de modificar datos de usuario inexistente. Id: {Id}", id);
                return NotFound(new ApiResponse<object>(false, null, "Usuario no encontrado"));
            }

            var currentUsername = User.Identity?.Name;
            var currentUser = await _dbContext.Users.Include(u => u.Roles).FirstOrDefaultAsync(u => u.Username == currentUsername);
            if (currentUser == null)
            {
                _logger.LogWarning("Usuario no autenticado al modificar datos. Id: {Id}", id);
                return Unauthorized(new ApiResponse<object>(false, null, "No hay sesión iniciada"));
            }

            bool isSuperUser = RolesHelper.TieneRol(currentUser.Roles, "SuperUsuario", "Super Usuario");
            if (currentUser.Id != userToUpdate.Id && !isSuperUser)
            {
                _logger.LogWarning("Usuario {Username} sin permisos para modificar datos de usuario {Id}", currentUsername, id);
                return Forbid();
            }

            // Validaciones básicas
            if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.FullName))
            {
                _logger.LogWarning("Datos requeridos faltantes al modificar usuario {Id}", id);
                return BadRequest(new ApiResponse<object>(false, null, "Username y FullName son requeridos"));
            }

            // Validar área y grupo (ahora opcionales)
            if (request.AreaId.HasValue && (request.AreaId <= 0 || !_dbContext.Areas.Any(a => a.AreaId == request.AreaId)))
            {
                _logger.LogWarning("Área no válida al modificar usuario {Id}", id);
                return BadRequest(new ApiResponse<object>(false, null, "Área no válida"));
            }
            if (request.GrupoId.HasValue && (request.GrupoId <= 0 || !_dbContext.Grupos.Any(g => g.GrupoId == request.GrupoId)))
            {
                _logger.LogWarning("Grupo no válido al modificar usuario {Id}", id);
                return BadRequest(new ApiResponse<object>(false, null, "Grupo no válido"));
            }

            // Validar roles
            var validRoleIds = _dbContext.Roles.Select(r => r.Id).ToHashSet();
            if (request.Roles == null || request.Roles.Any(rid => !validRoleIds.Contains(rid)))
            {
                _logger.LogWarning("Roles no válidos al modificar usuario {Id}", id);
                return BadRequest(new ApiResponse<object>(false, null, "Uno o más roles no son válidos"));
            }

            // Aplicar cambios
            userToUpdate.Username = request.Username;
            userToUpdate.FullName = request.FullName;
            userToUpdate.AreaId = request.AreaId;
            userToUpdate.GrupoId = request.GrupoId;
            userToUpdate.Status = request.Status;
            userToUpdate.UpdatedAt = DateTime.UtcNow;
            userToUpdate.UpdatedBy = currentUser.Username;

            // Actualizar roles
            var newRoles = _dbContext.Roles.Where(r => request.Roles.Contains(r.Id)).ToList();
            userToUpdate.Roles.Clear();
            foreach (var role in newRoles)
                userToUpdate.Roles.Add(role);

            await _dbContext.SaveChangesAsync();
            _logger.LogInformation("Datos de usuario {Id} modificados por {Username}", id, currentUsername);
            // Retornar los datos del usuario actualizado igual que GetUserDetail
            var updatedUser = _dbContext.Users
                .Where(u => u.Id == id)
                .Select(u => new
                {
                    u.Id,
                    u.FullName,
                    u.Username,
                    u.AreaId,
                    u.GrupoId,
                    u.Status,
                    u.CreatedAt,
                    u.CreatedBy,
                    u.UpdatedAt,
                    u.UpdatedBy
                })
                .FirstOrDefault();
            return Ok(new ApiResponse<object>(true, updatedUser));
        }

        // EP: Listar usuarios por rol
        [HttpPost("usuarios-por-rol")]
        [Authorize]
        public async Task<IActionResult> GetUsuariosPorRol([FromBody] UsuariosPorRolRequest request)
        {
            int? rolId = null;
            if (request.RolInt.HasValue)
            {
                if (!Enum.IsDefined(typeof(RolEnum), request.RolInt.Value))
                {
                    _logger.LogWarning("RolInt no válido en usuarios-por-rol: {RolInt}", request.RolInt);
                    return BadRequest(new ApiResponse<object>(false, null, "El rol proporcionado no es válido"));
                }
                rolId = request.RolInt.Value;
            }
            else if (!string.IsNullOrWhiteSpace(request.RolString))
            {
                // Buscar el rol por nombre en la base de datos (case-insensitive)
                var role = await _dbContext.Roles
                    .FirstOrDefaultAsync(r => r.Name.ToLower() == request.RolString.ToLower());
                if (role == null)
                {
                    _logger.LogWarning("RolString no válido en usuarios-por-rol: {RolString}", request.RolString);
                    return BadRequest(new ApiResponse<object>(false, null, "El rol proporcionado no es válido"));
                }
                rolId = role.Id;
            }
            else
            {
                _logger.LogWarning("Petición sin rol en usuarios-por-rol");
                return BadRequest(new ApiResponse<object>(false, null, "Se debe proporcionar un rol válido (string o int)"));
            }

            // Buscar usuarios activos con ese rol
            var usuarios = await _dbContext.Users
                .Include(u => u.Roles)
                .Where(u => u.Status == UserStatus.Activo && u.Roles.Any(r => r.Id == rolId))
                .Select(u => new UsuarioInfoDto
                {
                    Id = u.Id,
                    FullName = u.FullName,
                    Username = u.Username,
                    UnidadOrganizativaSap = _dbContext.Areas.Where(a => a.AreaId == u.AreaId).Select(a => a.UnidadOrganizativaSap).FirstOrDefault() ?? "NA",
                    Rol = u.Roles.FirstOrDefault(r => r.Id == rolId) != null ? u.Roles.First(r => r.Id == rolId).Name : ""
                })
                .ToListAsync();

            _logger.LogInformation("Usuarios por rol consultados. RolId: {RolId}, Total: {Total}", rolId, usuarios.Count);
            return Ok(new ApiResponse<List<UsuarioInfoDto>>(true, usuarios));
        }

        // EP: Modificar el estatus de un usuario
        [HttpPatch("change-status/{id}")]
        [Authorize(Roles = "SuperUsuario")]
        public async Task<IActionResult> ChangeUserStatus(int id, [FromBody] ChangeUserStatusRequest request)
        {
            var user = await _dbContext.Users.FindAsync(id);
            if (user == null)
            {
                _logger.LogWarning("Intento de modificar estatus de usuario inexistente. Id: {Id}", id);
                return NotFound(new ApiResponse<object>(false, null, "Usuario no encontrado"));
            }

            // Validar que el status recibido sea válido
            if (!Enum.IsDefined(typeof(UserStatus), request.NewStatus))
            {
                _logger.LogWarning("Estatus no válido al modificar usuario {Id}", id);
                return BadRequest(new ApiResponse<object>(false, null, "El estatus proporcionado no es válido"));
            }

            var newStatus = (UserStatus)request.NewStatus;
            if (user.Status == newStatus)
            {
                _logger.LogInformation("Estatus ya era el mismo para usuario {Id}", id);
                return Ok(new ApiResponse<object>(true, new { msg = "El estatus ya es el mismo, no se realizaron cambios." }));
            }

            user.Status = newStatus;
            await _dbContext.SaveChangesAsync();
            _logger.LogInformation("Estatus de usuario {Id} modificado a {Status}", id, newStatus);
            return Ok(new ApiResponse<object>(true, new { msg = "Estatus actualizado correctamente." }));
        }

        // EP Detail: Retorne los datos generales del Usuario basado en el Id recibido.
        [HttpGet("detail/{id}")]
        public async Task<IActionResult> GetUserDetail(int id)
        {
            var baseUser = await _dbContext.Users
                .Where(u => u.Id == id)
                .Select(u => new
                {
                    u.Id,
                    u.FullName,
                    u.Username,
                    u.Nomina,
                    u.Status,
                    u.AreaId,
                    u.GrupoId,
                    u.Maquina,
                    u.FechaIngreso,
                    u.CreatedAt,
                    u.CreatedBy,
                    u.UpdatedAt,
                    u.UpdatedBy,
                    Roles = u.Roles.Select(r => new UserRoleBasicDto
                    {
                        Id = r.Id,
                        Name = r.Name,
                        Abreviation = r.Abreviation
                    }).ToList()
                })
                .FirstOrDefaultAsync();

            if (baseUser == null)
            {
                _logger.LogWarning("Intento de consultar detalle de usuario inexistente. Id: {Id}", id);
                return NotFound(new ApiResponse<object>(false, null, "Usuario no encontrado"));
            }

            // Verificar si tiene roles de liderazgo para incluir áreas consolidadas.
            // Gerente BT y RH también: sus áreas vienen de AreaAsignaciones y el
            // frontend necesita la lista para el filtro por área (solo lectura).
            var hasLeadershipRole = RolesHelper.TieneRolNombres(baseUser.Roles.Select(r => r.Name),
                "Jefe De Area", "Lider De Grupo", "Ingeniero Industrial", "Gerente BT", "RH");

            _logger.LogInformation("Usuario {UserId} tiene rol de liderazgo: {HasLeadershipRole}. Roles: {Roles}",
                baseUser.Id, hasLeadershipRole, string.Join(", ", baseUser.Roles.Select(r => r.Name)));

            // Manda Users.FechaIngreso: es la que usan bloques, antigüedad y
            // constancia, y la que el superusuario corrige en reingresos. La de
            // SAP (Empleados.FechaAlta) solo suple cuando el usuario no la tiene.
            var fechaIngresoEmpleado = await ObtenerFechaAltaPorNominaAsync(baseUser.Nomina);
            var fechaIngreso = baseUser.FechaIngreso ?? fechaIngresoEmpleado;

            var user = new UserDetailDto
            {
                Id = baseUser.Id,
                FullName = baseUser.FullName,
                Username = baseUser.Username,
                Status = baseUser.Status,
                Area = baseUser.AreaId.HasValue ? await _dbContext.Areas
                    .Where(a => a.AreaId == baseUser.AreaId)
                    .Select(a => new AreaBasicDto
                    {
                        AreaId = a.AreaId,
                        NombreGeneral = a.NombreGeneral
                    }).FirstOrDefaultAsync() : null,
                Grupo = baseUser.GrupoId.HasValue ? await _dbContext.Grupos
                    .Where(g => g.GrupoId == baseUser.GrupoId)
                    .Select(g => new GrupoBasicDto
                    {
                        GrupoId = g.GrupoId,
                        Rol = g.Rol
                    }).FirstOrDefaultAsync() : null,
                Roles = baseUser.Roles,
                Maquina = baseUser.Maquina,
                FechaIngreso = fechaIngreso.HasValue ? fechaIngreso.Value.ToDateTime(TimeOnly.MinValue) : (DateTime?)null,
                CreatedAt = baseUser.CreatedAt,
                CreatedBy = baseUser.CreatedBy,
                UpdatedAt = baseUser.UpdatedAt,
                UpdatedBy = baseUser.UpdatedBy,
                Areas = hasLeadershipRole ? await BuildConsolidatedAreas(baseUser.Id) : null
            };

            _logger.LogInformation("Detalle de usuario consultado. Id: {Id}", id);
            return Ok(new ApiResponse<UserDetailDto>(true, user));
        }

        // EP UsuariosPorArea: Retorna el listado de usuarios relacionados a una área
        [HttpGet("usuarios-por-area/{areaId}")]
        public IActionResult GetUsuariosPorArea(int areaId)
        {
            var areas = _dbContext.Areas.AsNoTracking().Select(a => new
            {
                a.AreaId,
                a.UnidadOrganizativaSap
            }).ToList();

            var grupos = _dbContext.Grupos.AsNoTracking().Select(g => new
            {
                g.GrupoId,
                g.Rol,
                g.AreaId
            }).ToList();

            var usuarios = _dbContext.Users
                .Where(u => u.AreaId == areaId)
                .AsEnumerable()
                .Join(areas,
                        u => u.AreaId,
                        a => a.AreaId,
                        (u, a) => new { u, a })
                .Join(grupos,
                        ua => ua.u.GrupoId,
                        g => g.GrupoId,
                        (ua, g) => new UsuarioInfoDto
                        {
                            FullName = ua.u.FullName,
                            Username = ua.u.Username,
                            UnidadOrganizativaSap = ua.a.UnidadOrganizativaSap,
                            Rol = g.Rol
                        })
                .ToList();

            _logger.LogInformation("Usuarios por área consultados. AreaId: {AreaId}, Total: {Total}", areaId, usuarios.Count);
            return Ok(new ApiResponse<List<UsuarioInfoDto>>(true, usuarios));
        }

        // EP UsuariosPorGrupo: Retorna el listado de usuarios relacionados a un grupo
        [HttpGet("usuarios-por-grupo/{grupoId}")]
        public IActionResult GetUsuariosPorGrupo(int grupoId)
        {
            int rolId = (int)RolEnum.Empleado_Sindicalizado;
            var areas = _dbContext.Areas.AsNoTracking().Select(a => new
            {
                a.AreaId,
                a.UnidadOrganizativaSap
            }).ToList();

            var grupos = _dbContext.Grupos.AsNoTracking()
                .Where(g => g.GrupoId == grupoId)
                .Select(g => new
                {
                    g.GrupoId,
                    g.Rol,
                    g.AreaId
                }).ToList();

            var usuarios = _dbContext.Users
                .Where(u => u.GrupoId == grupoId && !u.Roles.Any(r => r.Id == rolId))
                .AsEnumerable()
                .Join(areas,
                        u => u.AreaId,
                        a => a.AreaId,
                        (u, a) => new { u, a })
                .Join(grupos,
                        ua => ua.u.GrupoId,
                        g => g.GrupoId,
                        (ua, g) => new UsuarioInfoDto
                        {
                            FullName = ua.u.FullName,
                            Username = ua.u.Username,
                            UnidadOrganizativaSap = ua.a.UnidadOrganizativaSap,
                            Rol = g.Rol
                        })
                .ToList();

            _logger.LogInformation("Usuarios por grupo consultados. GrupoId: {GrupoId}, Total: {Total}", grupoId, usuarios.Count);
            return Ok(new ApiResponse<List<UsuarioInfoDto>>(true, usuarios));
        }

        // EP EmpleadosSindicalizadosPorArea: Retorna los usuarios con rol Empleado_Sindicalizado con filtros opcionales y paginación
        [HttpPost("empleados-sindicalizados")]
        [Authorize]
        public async Task<ActionResult<ApiResponse<PaginatedEmpleadosResponse>>> GetEmpleadosSindicalizadosPorArea([FromBody] EmpleadosSindicalizadosGetListRequest request)
        {
            int rolId = (int)RolEnum.Empleado_Sindicalizado;

            // Validar paginación
            int page = request.Page ?? 1;
            int pageSize = request.PageSize ?? 10;
            if (page < 1) page = 1;
            if (pageSize < 1 || pageSize > 1000) pageSize = 10;
            // Validar área si se proporciona
            if (request.AreaId.HasValue)
            {
                var area = await _dbContext.Areas.FirstOrDefaultAsync(a => a.AreaId == request.AreaId);
                if (area == null)
                {
                    _logger.LogWarning("Petición de empleados sindicalizados con área inexistente. AreaId: {AreaId}", request.AreaId);
                    return BadRequest(new ApiResponse<object>(false, null, "Área no encontrada"));
                }
            }

            // Validar grupo si se proporciona
            if (request.GrupoId.HasValue)
            {
                var grupo = await _dbContext.Grupos.FirstOrDefaultAsync(g => g.GrupoId == request.GrupoId.Value);
                if (grupo == null)
                {
                    _logger.LogWarning("Petición de empleados sindicalizados con grupo inexistente. GrupoId: {GrupoId}", request.GrupoId);
                    return BadRequest(new ApiResponse<object>(false, null, "Grupo no encontrado"));
                }

                // Si se proporciona tanto área como grupo, validar que el grupo pertenezca al área
                if (request.AreaId.HasValue && grupo.AreaId != request.AreaId)
                {
                    _logger.LogWarning("Petición de empleados sindicalizados con grupo no válido. GrupoId: {GrupoId}, AreaId: {AreaId}", request.GrupoId, request.AreaId);
                    return BadRequest(new ApiResponse<object>(false, null, "El grupo no pertenece al área especificada"));
                }
            }

            // Construir consulta base
            var query = _dbContext.Users
                .Include(u => u.Roles)
                .Include(u => u.Grupo)
                .Where(u => u.Roles.Any(r => r.Id == rolId));

            // Aplicar filtros opcionales
            // Task #88: aceptar tanto Users.AreaId como Grupo.AreaId como fuente
            // de verdad. Users.AreaId puede quedar null/desactualizado en
            // sindicalizados que entran por SAP; la fuente confiable es Grupo.AreaId.
            if (request.AreaId.HasValue)
            {
                var areaIdVal = request.AreaId.Value;
                query = query.Where(u =>
                    u.AreaId == areaIdVal ||
                    (u.GrupoId != null && u.Grupo!.AreaId == areaIdVal));
            }

            if (request.GrupoId.HasValue)
            {
                query = query.Where(u => u.GrupoId == request.GrupoId.Value);
            }

            // Rol semanal, constancias y permutas piden solo a los activos: los
            // dados de baja (p. ej. desde el cruce contra SAP) seguían saliendo
            // ahí (15-dic-2026). Plantilla no lo manda y sigue viendo a todos.
            if (request.SoloActivos == true)
            {
                query = query.Where(u => u.Status == UserStatus.Activo);
            }

            var totalUsers = await query.CountAsync();
            var totalPages = (int)Math.Ceiling((double)totalUsers / pageSize);

            var usuarios = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(u => new UsuarioInfoDto
                {
                    Id = u.Id,
                    FullName = u.FullName,
                    Username = u.Username,
                    UnidadOrganizativaSap = _dbContext.Areas
                        .Where(a => a.AreaId == u.AreaId)
                        .Select(a => a.UnidadOrganizativaSap)
                        .FirstOrDefault() ?? "NA",
                    Rol = "Empleado_Sindicalizado",
                    FechaIngreso = u.FechaIngreso ?? _dbContext.Empleados
                        .Where(e => e.Nomina == u.Nomina)
                        .Select(e => e.FechaAlta)
                        .FirstOrDefault(),
                    Nomina = u.Nomina,
                    Area = u.AreaId > 0 ? _dbContext.Areas
                        .Where(a => a.AreaId == u.AreaId)
                        .Select(a => new AreaInfoDto
                        {
                            AreaId = a.AreaId,
                            NombreGeneral = a.NombreGeneral,
                            UnidadOrganizativaSap = a.UnidadOrganizativaSap
                        }).FirstOrDefault() : null,
                    Grupo = u.GrupoId > 0 ? _dbContext.Grupos
                        .Where(g => g.GrupoId == u.GrupoId)
                        .Select(g => new GrupoInfoDto
                        {
                            GrupoId = g.GrupoId,
                            Rol = g.Rol,
                            IdentificadorSAP = g.IdentificadorSAP,
                            PersonasPorTurno = g.PersonasPorTurno,
                            DuracionDeturno = g.DuracionDeturno
                        }).FirstOrDefault() : null
                })
                .ToListAsync();

            var response = new PaginatedEmpleadosResponse
            {
                Usuarios = usuarios,
                CurrentPage = page,
                PageSize = pageSize,
                TotalUsers = totalUsers,
                TotalPages = totalPages,
                HasNextPage = page < totalPages,
                HasPreviousPage = page > 1,
                FilteredByArea = request.AreaId,
                FilteredByGrupo = request.GrupoId
            };

            _logger.LogInformation("Empleados sindicalizados consultados. AreaId: {AreaId}, GrupoId: {GrupoId}, Page: {Page}, Total: {Total}",
                request.AreaId, request.GrupoId, page, totalUsers);

            return Ok(new ApiResponse<PaginatedEmpleadosResponse>(true, response));
        }

        // EP Perfil del usuario actual
        [HttpGet("profile")]
        public async Task<IActionResult> GetCurrentUserProfile()
        {
            var username = User.Identity?.Name;
            if (string.IsNullOrEmpty(username))
            {
                _logger.LogWarning("Intento de acceso a perfil sin sesión iniciada");
                return Unauthorized(new ApiResponse<object>(false, null, "No hay sesión iniciada"));
            }

            // Incluir los roles del usuario
            var user = _dbContext.Users.Include(u => u.Roles).FirstOrDefault(u => u.Username == username);
            if (user == null)
            {
                _logger.LogWarning("Usuario no encontrado en perfil: {Username}", username);
                return NotFound(new ApiResponse<object>(false, null, "Usuario no encontrado"));
            }
            _logger.LogInformation("Perfil consultado para usuario: {Username}", username);

            AreaProfileDto? area = null;
            if (user.AreaId > 0)
            {
                var areaEntity = _dbContext.Areas.FirstOrDefault(a => a.AreaId == user.AreaId);
                if (areaEntity != null)
                {
                    area = new AreaProfileDto
                    {
                        AreaId = areaEntity.AreaId,
                        NombreGeneral = areaEntity.NombreGeneral,
                        UnidadOrganizativaSap = areaEntity.UnidadOrganizativaSap
                    };
                }
            }
            GrupoProfileDto? grupo = null;
            if (user.GrupoId > 0)
            {
                var grupoEntity = _dbContext.Grupos.FirstOrDefault(g => g.GrupoId == user.GrupoId);
                if (grupoEntity != null)
                {
                    grupo = new GrupoProfileDto
                    {
                        GrupoId = grupoEntity.GrupoId,
                        Rol = grupoEntity.Rol,
                        IdentificadorSAP = grupoEntity.IdentificadorSAP
                    };
                }
            }

            var roles = (user.Roles ?? new List<Rol>()).Select(r => new UserProfileRolDTO
            {
                Name = r.Name,
                Description = r.Description,
                Abreviation = r.Abreviation
            }).ToList() ?? new List<UserProfileRolDTO>();

            var fechaIngresoEmpleado = await ObtenerFechaAltaPorNominaAsync(user.Nomina);
            var fechaIngreso = user.FechaIngreso ?? fechaIngresoEmpleado;

            var profile = new UserProfileDto
            {
                Id = user.Id,
                Username = user.Username,
                FullName = user.FullName,
                rols = roles,
                Area = area,
                Grupo = grupo,
                Maquina = user.Maquina,
                FechaIngreso = fechaIngreso,
                Antiguedad = fechaIngreso.HasValue ? (float?)((DateTime.UtcNow - fechaIngreso.Value.ToDateTime(TimeOnly.MinValue)).TotalDays / 365) : null
            };
            return Ok(new ApiResponse<UserProfileDto>(true, profile));
        }

        [HttpPost("invalidate-empleados-cache")]
        [Authorize(Roles = "SuperUsuario")]
        public IActionResult InvalidateEmpleadosCache()
        {
            // Este endpoint es solo para notificar al frontend que invalide su caché
            _logger.LogInformation("Solicitud de invalidación de caché de empleados");
            return Ok(new ApiResponse<object>(true, new { message = "Cache invalidation requested" }));
        }

        // EP: Actualizar suplente basado en el rol
        [HttpPost("suplente")]
        [RolesAllowedAttribute("SuperUsuario", "JefeDeArea", "LiderDeGrupo", "IngenieroIndustrial", "Super Usuario", "Jefe De Area", "Lider De Grupo", "Ingeniero Industrial")]
        public async Task<IActionResult> UpdateSuplente([FromBody] UpdateSuplenteRequest request)
        {
            var username = User.Identity?.Name;
            if (string.IsNullOrEmpty(username))
            {
                _logger.LogWarning("Intento de actualizar suplente sin sesión iniciada");
                return Unauthorized(new ApiResponse<object>(false, null, "No hay sesión iniciada"));
            }

            // Validar que el usuario tenga permisos para actualizar suplentes
            var currentUser = await _dbContext.Users.Include(u => u.Roles).FirstOrDefaultAsync(u => u.Username == username);
            if (currentUser == null)
            {
                return Unauthorized(new ApiResponse<object>(false, null, "Usuario no encontrado"));
            }

            bool hasPermission = RolesHelper.TieneRol(currentUser.Roles,
                "SuperUsuario", "Jefe De Area", "Lider De Grupo", "Ingeniero Industrial");
            if (!hasPermission)
            {
                return Forbid();
            }

            // Validar que el suplente existe y tiene el rol apropiado si se proporciona
            if (request.SuplenteId.HasValue)
            {
                var suplente = await _dbContext.Users.Include(u => u.Roles).FirstOrDefaultAsync(u => u.Id == request.SuplenteId.Value);
                if (suplente == null)
                {
                    return BadRequest(new ApiResponse<object>(false, null, "El suplente especificado no existe"));
                }

                // Validar que el suplente tenga el rol apropiado
                var requiredRoleName = request.Rol switch
                {
                    "JefeDeArea" => "Jefe De Area",
                    "LiderDeGrupo" => "Lider De Grupo",
                    "IngenieroIndustrial" => "Ingeniero Industrial",
                    _ => null
                };

                // Validar que el suplente tenga el rol apropiado
                if (requiredRoleName != null && !suplente.Roles.Any(r => r.Name == requiredRoleName))
                {
                    return BadRequest(new ApiResponse<object>(false, null, $"El usuario suplente no tiene el rol '{requiredRoleName}'"));
                }
            }

            try
            {
                switch (request.Rol)
                {
                    case "Jefe De Area":
                        if (!request.AreaId.HasValue)
                        {
                            return BadRequest(new ApiResponse<object>(false, null, "AreaId es requerido para Jefe de Area"));
                        }

                        var area = await _dbContext.Areas.FirstOrDefaultAsync(a => a.AreaId == request.AreaId.Value);
                        if (area == null)
                        {
                            return BadRequest(new ApiResponse<object>(false, null, "Area no encontrada"));
                        }

                        area.JefeSuplenteId = request.SuplenteId;
                        break;

                    case "Lider De Grupo":
                        if (!request.GrupoId.HasValue)
                        {
                            return BadRequest(new ApiResponse<object>(false, null, "GrupoId es requerido para Lider de Grupo"));
                        }

                        var grupo = await _dbContext.Grupos.FirstOrDefaultAsync(g => g.GrupoId == request.GrupoId.Value);
                        if (grupo == null)
                        {
                            return BadRequest(new ApiResponse<object>(false, null, "Grupo no encontrado"));
                        }

                        grupo.LiderSuplenteId = request.SuplenteId;
                        break;

                    case "Ingeniero Industrial":
                        if (!request.AreaId.HasValue)
                        {
                            return BadRequest(new ApiResponse<object>(false, null, "AreaId es requerido para Ingeniero Industrial"));
                        }

                        // Buscar la relación AreaIngeniero activa para el usuario actual
                        var areaIngenieroRelation = await _dbContext.AreaIngenieros
                            .AsNoTracking()
                            .FirstOrDefaultAsync(ai => ai.AreaId == request.AreaId.Value &&
                                                      ai.IngenieroId == currentUser!.Id);

                        if (areaIngenieroRelation == null)
                        {
                            return BadRequest(new ApiResponse<object>(false, null, "No se encontró una relación activa entre el ingeniero y el área especificada"));
                        }

                        // Obtener la entidad para actualizar
                        var entityToUpdate = await _dbContext.AreaIngenieros
                            .FirstOrDefaultAsync(ai => ai.Id == areaIngenieroRelation.Id);

                        if (entityToUpdate == null)
                        {
                            return BadRequest(new ApiResponse<object>(false, null, "No se pudo obtener la relación para actualizar"));
                        }

                        entityToUpdate.SuplenteId = request.SuplenteId;
                        break;

                    case "SuperUsuario":
                    case "Super Usuario":
                        // No hay columna legacy para actualizar, solo se guarda en SuplentePeriodos
                        break;

                    default:
                        return BadRequest(new ApiResponse<object>(false, null, "Rol no válido. Roles permitidos: JefeDeArea, LiderDeGrupo, IngenieroIndustrial"));
                }

                // Crear registro en SuplentePeriodos si tenemos fechas
                if (request.SuplenteId.HasValue && !string.IsNullOrEmpty(request.FechaInicio) && !string.IsNullOrEmpty(request.FechaFin))
                {
                    if (DateOnly.TryParse(request.FechaInicio, out var fechaInicio) && DateOnly.TryParse(request.FechaFin, out var fechaFin))
                    {
                        var nuevoPeriodo = new SuplentePeriodo
                        {
                            UsuarioId = currentUser.Id,
                            SuplenteId = request.SuplenteId.Value,
                            Rol = request.Rol,
                            AreaId = request.AreaId,
                            GrupoId = request.GrupoId,
                            FechaInicio = fechaInicio.ToDateTime(TimeOnly.MinValue),
                            FechaFin = fechaFin.ToDateTime(TimeOnly.MinValue).AddDays(1).AddSeconds(-1), // Final del día
                            Comentarios = request.Comentarios,
                            Activo = true,
                            CreatedAt = DateTime.UtcNow,
                            CreatedBy = username
                        };

                        _dbContext.SuplentePeriodos.Add(nuevoPeriodo);

                        // Desactivar periodos anteriores activos del mismo tipo para evitar conflictos
                        // Esto es opcional, pero recomendable para mantener consistencia
                        var periodosAnteriores = await _dbContext.SuplentePeriodos
                            .Where(sp => sp.UsuarioId == currentUser.Id
                                      && sp.Activo
                                      && sp.Rol == request.Rol
                                      && sp.AreaId == request.AreaId
                                      && sp.GrupoId == request.GrupoId)
                            .ToListAsync();

                        foreach (var p in periodosAnteriores)
                        {
                            p.Activo = false;
                        }
                    }
                    else
                    {
                        _logger.LogWarning("Fechas de suplencia inválidas: {Inicio} - {Fin}", request.FechaInicio, request.FechaFin);
                    }
                }

                await _dbContext.SaveChangesAsync();

                _logger.LogInformation("Suplente actualizado. Rol: {Rol}, AreaId: {AreaId}, GrupoId: {GrupoId}, SuplenteId: {SuplenteId}, Usuario: {Username}",
                    request.Rol, request.AreaId, request.GrupoId, request.SuplenteId, username);

                return Ok(new ApiResponse<object>(true, null, "Suplente actualizado correctamente"));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al actualizar suplente. Rol: {Rol}, AreaId: {AreaId}, GrupoId: {GrupoId}",
                    request.Rol, request.AreaId, request.GrupoId);
                return StatusCode(500, new ApiResponse<object>(false, null, "Error interno del servidor"));
            }
        }

        // EP: Listar todos los usuarios con paginación (excluyendo usuarios que solo tienen rol Empleado_Sindicalizado)
        [HttpGet("list")]
        [RolesAllowedAttribute("SuperUsuario", "JefeDeArea", "LiderDeGrupo", "IngenieroIndustrial")]
        public async Task<IActionResult> GetAllUsers([FromQuery] int page = 1, [FromQuery] int pageSize = 10)
        {
            if (page < 1) page = 1;
            if (pageSize < 1 || pageSize > 1000) pageSize = 10;
            var empleadoSindicalizadoId = (int)RolEnum.Empleado_Sindicalizado;

            // Obtener usuarios que NO solo tengan el rol Empleado_Sindicalizado
            var query = _dbContext.Users
                .Include(u => u.Roles)
                .Where(u => !u.Roles.All(r => r.Id == empleadoSindicalizadoId) || !u.Roles.Any());

            var totalUsers = await query.CountAsync();
            var totalPages = (int)Math.Ceiling((double)totalUsers / pageSize);

            var baseUsers = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(u => new
                {
                    u.Id,
                    u.Username,
                    u.FullName,
                    u.Status,
                    u.AreaId,
                    u.GrupoId,
                    u.CreatedAt,
                    u.UpdatedAt,
                    Roles = u.Roles.Select(r => new UserRoleBasicDto
                    {
                        Id = r.Id,
                        Name = r.Name,
                        Abreviation = r.Abreviation
                    }).ToList()
                })
                .ToListAsync();

            var users = new List<UserListDto>();

            foreach (var baseUser in baseUsers)
            {
                var userDto = new UserListDto
                {
                    Id = baseUser.Id,
                    Username = baseUser.Username,
                    FullName = baseUser.FullName,
                    Status = baseUser.Status,
                    Area = baseUser.AreaId.HasValue ? await _dbContext.Areas
                        .Where(a => a.AreaId == baseUser.AreaId)
                        .Select(a => new AreaBasicDto
                        {
                            AreaId = a.AreaId,
                            NombreGeneral = a.NombreGeneral
                        }).FirstOrDefaultAsync() : null,
                    Grupo = baseUser.GrupoId.HasValue ? await _dbContext.Grupos
                        .Where(g => g.GrupoId == baseUser.GrupoId)
                        .Select(g => new GrupoBasicDto
                        {
                            GrupoId = g.GrupoId,
                            Rol = g.Rol
                        }).FirstOrDefaultAsync() : null,
                    Roles = baseUser.Roles,
                    Areas = await BuildConsolidatedAreas(baseUser.Id),
                    CreatedAt = baseUser.CreatedAt,
                    UpdatedAt = baseUser.UpdatedAt
                };

                users.Add(userDto);
            }

            var response = new PaginatedUsersResponse
            {
                Users = users,
                CurrentPage = page,
                PageSize = pageSize,
                TotalUsers = totalUsers,
                TotalPages = totalPages,
                HasNextPage = page < totalPages,
                HasPreviousPage = page > 1
            };

            return Ok(new ApiResponse<PaginatedUsersResponse>(true, response));
        }

        private async Task<DateOnly?> ObtenerFechaAltaPorNominaAsync(int? nomina)
        {
            if (!nomina.HasValue)
            {
                return null;
            }

            return await _dbContext.Empleados
                .Where(e => e.Nomina == nomina.Value)
                .Select(e => e.FechaAlta)
                .FirstOrDefaultAsync();
        }

        // EP: Obtener empleados sindicalizados del área del jefe actual
        [HttpGet("empleados-sindicalizados/mi-area")]
        [Authorize]
        public async Task<ActionResult<ApiResponse<List<UsuarioInfoDto>>>> GetEmpleadosSindicalizadosMiArea()
        {
            var username = User.Identity?.Name;
            var currentUser = await _dbContext.Users
                .Include(u => u.Roles)
                .FirstOrDefaultAsync(u => u.Username == username);

            if (currentUser == null)
            {
                return Unauthorized(new ApiResponse<List<UsuarioInfoDto>>(false, null, "No hay sesión iniciada"));
            }

            var isJefe = RolesHelper.TieneRol(currentUser.Roles, "Jefe De Area");
            if (!isJefe)
            {
                return Forbid();
            }

            var areasComoJefe = await AreasVisiblesHelper.AreasVisiblesAsync(_dbContext, currentUser.Id);

            if (!areasComoJefe.Any())
            {
                return Ok(new ApiResponse<List<UsuarioInfoDto>>(true, new List<UsuarioInfoDto>()));
            }

            int rolId = (int)RolEnum.Empleado_Sindicalizado;

            // ✅ FILTRAR TAMBIÉN POR EncargadoRegistro
            var usuarios = await (from u in _dbContext.Users
                                  join e in _dbContext.Empleados on u.Nomina equals e.Nomina
                                  where u.AreaId.HasValue &&
                                        areasComoJefe.Contains(u.AreaId.Value) &&
                                        u.Roles.Any(r => r.Id == rolId) &&
                                        e.EncargadoRegistro == currentUser.Nomina.ToString()
                                  select new UsuarioInfoDto
                                  {
                                      Id = u.Id,
                                      FullName = u.FullName,
                                      Username = u.Username,
                                      Nomina = u.Nomina,
                                      UnidadOrganizativaSap = _dbContext.Areas
                                          .Where(a => a.AreaId == u.AreaId)
                                          .Select(a => a.UnidadOrganizativaSap)
                                          .FirstOrDefault() ?? "NA",
                                      Rol = e.Rol ?? "Empleado_Sindicalizado",
                                      Area = u.AreaId > 0 ? _dbContext.Areas
                                          .Where(a => a.AreaId == u.AreaId)
                                          .Select(a => new AreaInfoDto
                                          {
                                              AreaId = a.AreaId,
                                              NombreGeneral = a.NombreGeneral,
                                              UnidadOrganizativaSap = a.UnidadOrganizativaSap
                                          }).FirstOrDefault() : null,
                                      Grupo = u.GrupoId > 0 ? _dbContext.Grupos
                                          .Where(g => g.GrupoId == u.GrupoId)
                                          .Select(g => new GrupoInfoDto
                                          {
                                              GrupoId = g.GrupoId,
                                              Rol = g.Rol,
                                              IdentificadorSAP = g.IdentificadorSAP,
                                              PersonasPorTurno = g.PersonasPorTurno,
                                              DuracionDeturno = g.DuracionDeturno
                                          }).FirstOrDefault() : null
                                  })
                                  .ToListAsync();

            return Ok(new ApiResponse<List<UsuarioInfoDto>>(true, usuarios));
        }

        // EP: Eliminar usuario con confirmación de contraseña del admin
        // EP: Eliminar usuario con confirmación de contraseña del admin
        [HttpPost("delete/{id}")]
        [Authorize(Roles = "SuperUsuario")]
        public async Task<IActionResult> DeleteUser(int id, [FromBody] DeleteUserRequest request)
        {
            // Verificar que el usuario a eliminar existe
            var userToDelete = await _dbContext.Users.FindAsync(id);
            if (userToDelete == null)
                return NotFound(new ApiResponse<object>(false, null, "Usuario no encontrado"));

            // Verificar identidad del admin mediante su contraseña
            var currentUsername = User.Identity?.Name;
            var currentUser = await _dbContext.Users.FirstOrDefaultAsync(u => u.Username == currentUsername);
            if (currentUser == null)
                return Unauthorized(new ApiResponse<object>(false, null, "No hay sesión iniciada"));

            var hashedInput = PasswordHasher.HashPassword(request.AdminPassword, currentUser.PasswordSalt);
            if (hashedInput != currentUser.PasswordHash)
                return BadRequest(new ApiResponse<object>(false, null, "Contraseña incorrecta"));

            // No permitir que el admin se elimine a sí mismo
            if (currentUser.Id == id)
                return BadRequest(new ApiResponse<object>(false, null, "No puedes eliminar tu propia cuenta"));

            try
            {
                // 1. Limpiar referencias como Jefe en Áreas (JefeId, JefeSuplenteId y AreaJefes)
                var areasComoJefe = await _dbContext.Areas
                    .Where(a => a.JefeId == id || a.JefeSuplenteId == id)
                    .ToListAsync();
                foreach (var area in areasComoJefe)
                {
                    if (area.JefeId == id) area.JefeId = null;
                    if (area.JefeSuplenteId == id) area.JefeSuplenteId = null;
                }
                var areaJefesRefs = await _dbContext.AreaJefes
                    .Where(aj => aj.UserId == id)
                    .ToListAsync();
                if (areaJefesRefs.Any())
                    _dbContext.AreaJefes.RemoveRange(areaJefesRefs);

                // 2. Limpiar referencias como Líder en Grupos
                var gruposComoLider = await _dbContext.Grupos
                    .Where(g => g.LiderId == id)
                    .ToListAsync();
                foreach (var grupo in gruposComoLider)
                {
                    grupo.LiderId = null;
                    grupo.LiderSuplenteId = null;
                }

                // 3. Eliminar registros en AreaIngenieros
                var areaIngenieros = await _dbContext.AreaIngenieros
                    .Where(ai => ai.IngenieroId == id || ai.SuplenteId == id)
                    .ToListAsync();
                if (areaIngenieros.Any())
                    _dbContext.AreaIngenieros.RemoveRange(areaIngenieros);

                // 4. Eliminar SuplentePeriodos (como usuario principal o como suplente)
                var suplentePeriodos = await _dbContext.SuplentePeriodos
                    .Where(sp => sp.UsuarioId == id || sp.SuplenteId == id)
                    .ToListAsync();
                if (suplentePeriodos.Any())
                    _dbContext.SuplentePeriodos.RemoveRange(suplentePeriodos);

                // 5. Eliminar Notificaciones
                var notificaciones = await _dbContext.Notificaciones
                    .Where(n => n.IdUsuarioEmisor == id || n.IdUsuarioReceptor == id)
                    .ToListAsync();
                if (notificaciones.Any())
                    _dbContext.Notificaciones.RemoveRange(notificaciones);

                // 6. Eliminar SolicitudesReprogramacion
                var solicitudesReprog = await _dbContext.SolicitudesReprogramacion
                    .Where(sr => sr.EmpleadoId == id)
                    .ToListAsync();
                if (solicitudesReprog.Any())
                    _dbContext.SolicitudesReprogramacion.RemoveRange(solicitudesReprog);

                // 7. Eliminar SolicitudesFestivosTrabajados
                var solicitudesFestivos = await _dbContext.SolicitudesFestivosTrabajados
                    .Where(sf => sf.EmpleadoId == id)
                    .ToListAsync();
                if (solicitudesFestivos.Any())
                    _dbContext.SolicitudesFestivosTrabajados.RemoveRange(solicitudesFestivos);

                // 7b. Permutas: anular referencias como aprobador (nullable) para
                // preservar el historial de permutas entre terceros. Las permutas
                // donde el usuario es origen, destino o solicitante (FK no nullable)
                // se eliminan; el caso de "Delegado solicitante sobre permuta de
                // terceros" se pierde por limitación de esquema — habría que migrar
                // SolicitadoPorId a nullable o usar un usuario centinela.
                var permutasAprobadasPorEsteUsuario = await _dbContext.Permutas
                    .Where(p => p.EmpleadoOrigenId != id && p.EmpleadoDestinoId != id
                             && p.SolicitadoPorId != id && p.JefeAprobadorId == id)
                    .ToListAsync();
                foreach (var p in permutasAprobadasPorEsteUsuario) p.JefeAprobadorId = null;

                var permutasPropias = await _dbContext.Permutas
                    .Where(p => p.EmpleadoOrigenId == id || p.EmpleadoDestinoId == id
                             || p.SolicitadoPorId == id)
                    .ToListAsync();
                if (permutasPropias.Any())
                    _dbContext.Permutas.RemoveRange(permutasPropias);

                // 7c. Incidencias/Permisos: igual que arriba — solo borrar cuando
                // el usuario es el empleado afectado; para rol de autorizador o
                // sindicato sobre incidencias de otros empleados, anulamos.
                var incidenciasTerceros = await _dbContext.IncidenciasOPermisos
                    .Where(i => i.IdUsuarioEmpleado != id
                             && (i.IdUsuarioAutoiza == id || i.IdUsuarioSindicato == id))
                    .ToListAsync();
                foreach (var i in incidenciasTerceros)
                {
                    if (i.IdUsuarioSindicato == id) i.IdUsuarioSindicato = null;
                    // IdUsuarioAutoiza no es nullable; dejar el registro para evitar
                    // perder historial (se requiere cambio de esquema para anularlo).
                }

                var incidenciasPropias = await _dbContext.IncidenciasOPermisos
                    .Where(i => i.IdUsuarioEmpleado == id)
                    .ToListAsync();
                if (incidenciasPropias.Any())
                    _dbContext.IncidenciasOPermisos.RemoveRange(incidenciasPropias);

                // 8. Eliminar AsignacionesBloque y CambiosBloque
                var asignacionesBloque = await _dbContext.AsignacionesBloque
                    .Where(ab => ab.EmpleadoId == id || ab.AsignedoPor == id)
                    .ToListAsync();
                if (asignacionesBloque.Any())
                    _dbContext.AsignacionesBloque.RemoveRange(asignacionesBloque);

                var cambiosBloque = await _dbContext.CambiosBloque
                    .Where(cb => cb.EmpleadoId == id || cb.AutorizadoPor == id)
                    .ToListAsync();
                if (cambiosBloque.Any())
                    _dbContext.CambiosBloque.RemoveRange(cambiosBloque);

                // 9. Eliminar VacacionesProgramadas
                var vacaciones = await _dbContext.VacacionesProgramadas
                    .Where(v => v.EmpleadoId == id)
                    .ToListAsync();
                if (vacaciones.Any())
                    _dbContext.VacacionesProgramadas.RemoveRange(vacaciones);

                // 10. Eliminar DiasCalendarioEmpleado y CalendarioEmpleados
                var diasCalendario = await _dbContext.DiasCalendarioEmpleado
                    .Where(d => d.IdUsuarioEmpleadoSindicalizado == id)
                    .ToListAsync();
                if (diasCalendario.Any())
                    _dbContext.DiasCalendarioEmpleado.RemoveRange(diasCalendario);

                var calendarios = await _dbContext.CalendarioEmpleados
                    .Where(c => c.IdUsuarioEmpleadoSindicalizado == id)
                    .ToListAsync();
                if (calendarios.Any())
                    _dbContext.CalendarioEmpleados.RemoveRange(calendarios);

                // 11. Eliminar DiasFestivosTrabajados
                var festivosTrabajados = await _dbContext.DiasFestivosTrabajados
                    .Where(d => d.IdUsuarioEmpleadoSindicalizado == id)
                    .ToListAsync();
                if (festivosTrabajados.Any())
                    _dbContext.DiasFestivosTrabajados.RemoveRange(festivosTrabajados);

                // 12. Eliminar ReservacionesDeVacacionesPorEmpleado
                var reservaciones = await _dbContext.ReservacionesDeVacacionesPorEmpleado
                    .Where(r => r.IdEmpleadoSindicalizado == id)
                    .ToListAsync();
                if (reservaciones.Any())
                    _dbContext.ReservacionesDeVacacionesPorEmpleado.RemoveRange(reservaciones);

                // 13. Eliminar EmpleadosXBloquesDeTurnos
                var bloquesTurnos = await _dbContext.EmpleadosXBloquesDeTurnos
                    .Where(e => e.IdEmpleadoSindicalAgendara == id)
                    .ToListAsync();
                if (bloquesTurnos.Any())
                    _dbContext.EmpleadosXBloquesDeTurnos.RemoveRange(bloquesTurnos);

                // Guardar limpieza de dependencias primero
                await _dbContext.SaveChangesAsync();

                // Ahora sí eliminar el usuario
                _dbContext.Users.Remove(userToDelete);
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation("Usuario {Id} eliminado por {Admin}", id, currentUsername);
                return Ok(new ApiResponse<object>(true, null, "Usuario eliminado correctamente"));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al eliminar usuario {Id}", id);
                return StatusCode(500, new ApiResponse<object>(false, null, "Error al eliminar el usuario: " + ex.Message));
            }
        }

        private async Task<List<AreaWithRoleDto>> BuildConsolidatedAreas(int userId)
        {
            _logger.LogInformation("BuildConsolidatedAreas llamado para usuario {UserId}", userId);
            var consolidatedAreas = new List<AreaWithRoleDto>();

            // Gerente BT / RH "puro": su alcance son solo sus AreaAsignaciones.
            // Con la unión completa heredaba áreas por jefatura legacy o por
            // Grupos.LiderId, y esas áreas aparecían en el selector y en las
            // consultas aunque nadie se las hubiera asignado. Misma regla que
            // AreasVisiblesHelper; las dos fuentes tienen que coincidir.
            var rolesUsuario = await _dbContext.Users
                .Where(u => u.Id == userId)
                .SelectMany(u => u.Roles)
                .Select(r => r.Name)
                .ToListAsync();

            var soloAsignaciones =
                Helpers.RolesHelper.TieneRolNombres(rolesUsuario, "Gerente BT", "RH") &&
                !Helpers.RolesHelper.TieneRolNombres(
                    rolesUsuario, "Jefe De Area", "Lider De Grupo", "Ingeniero Industrial", "Super Usuario");

            if (soloAsignaciones)
            {
                var soloAsignadas = await _dbContext.Areas
                    .Where(a => a.Asignaciones.Any(aa => aa.UserId == userId))
                    .Select(a => new AreaWithRoleDto
                    {
                        AreaId = a.AreaId,
                        NombreGeneral = a.NombreGeneral,
                        UserRole = "Asignado",
                        Grupos = a.Grupos.Select(g => new GrupoBasicDto
                        {
                            GrupoId = g.GrupoId,
                            Rol = g.Rol
                        }).ToList()
                    })
                    .ToListAsync();

                _logger.LogInformation(
                    "BuildConsolidatedAreas: usuario {UserId} es Gerente BT / RH sin otro rol de alcance; {Count} area(s) asignada(s)",
                    userId, soloAsignadas.Count);
                return soloAsignadas;
            }

            // 1. Áreas donde es jefe - incluir todos los grupos del área
            var areasAsJefe = await _dbContext.Areas
                .Where(a => a.Jefes.Any(aj => aj.UserId == userId) ||
                            (!a.Jefes.Any() &&
                             (a.JefeId == userId ||
                              a.JefeSuplenteId == userId)))
                .Select(a => new
                {
                    a.AreaId,
                    a.NombreGeneral,
                    Grupos = a.Grupos.Select(g => new GrupoBasicDto
                    {
                        GrupoId = g.GrupoId,
                        Rol = g.Rol
                    }).ToList()
                })
                .ToListAsync();

            foreach (var area in areasAsJefe)
            {
                consolidatedAreas.Add(new AreaWithRoleDto
                {
                    AreaId = area.AreaId,
                    NombreGeneral = area.NombreGeneral,
                    UserRole = "Jefe",
                    Grupos = area.Grupos
                });
            }

            // 2. Grupos donde es líder - incluir solo el área y esos grupos específicos
            var gruposAsLider = await _dbContext.Grupos
                .Where(g => g.LiderId == userId)
                .Select(g => new
                {
                    g.AreaId,
                    Area = g.Area.NombreGeneral,
                    Grupo = new GrupoBasicDto
                    {
                        GrupoId = g.GrupoId,
                        Rol = g.Rol
                    }
                })
                .ToListAsync();

            var gruposGroupedByArea = gruposAsLider.GroupBy(g => new { g.AreaId, g.Area });
            foreach (var areaGroup in gruposGroupedByArea)
            {
                // Verificar si ya existe el área como jefe para no duplicar
                if (!consolidatedAreas.Any(ca => ca.AreaId == areaGroup.Key.AreaId))
                {
                    consolidatedAreas.Add(new AreaWithRoleDto
                    {
                        AreaId = areaGroup.Key.AreaId,
                        NombreGeneral = areaGroup.Key.Area,
                        UserRole = "Lider",
                        Grupos = areaGroup.Select(g => g.Grupo).ToList()
                    });
                }
            }

            // 3. Áreas donde es ingeniero - incluir todos los grupos del área
            var areasAsIngeniero = await _dbContext.AreaIngenieros
                .Where(ai => ai.IngenieroId == userId && ai.Activo)
                .Select(ai => new
                {
                    ai.Area.AreaId,
                    ai.Area.NombreGeneral,
                    Grupos = ai.Area.Grupos.Select(g => new GrupoBasicDto
                    {
                        GrupoId = g.GrupoId,
                        Rol = g.Rol
                    }).ToList()
                })
                .ToListAsync();

            foreach (var area in areasAsIngeniero)
            {
                // Verificar si ya existe el área como jefe o líder para no duplicar
                if (!consolidatedAreas.Any(ca => ca.AreaId == area.AreaId))
                {
                    consolidatedAreas.Add(new AreaWithRoleDto
                    {
                        AreaId = area.AreaId,
                        NombreGeneral = area.NombreGeneral,
                        UserRole = "Ingeniero",
                        Grupos = area.Grupos
                    });
                }
            }

            // 4. Áreas asignadas vía AreaAsignaciones (Gerente BT / RH).
            // DEBE estar aquí: AreasVisiblesHelper ya cuenta estas áreas para
            // las consultas de solicitudes; si no aparecen también en el
            // selector, el usuario ve solicitudes de áreas que "no existen"
            // en su filtro (o al revés, no puede filtrar por sus áreas).
            var areasAsignadas = await _dbContext.Areas
                .Where(a => a.Asignaciones.Any(aa => aa.UserId == userId))
                .Select(a => new
                {
                    a.AreaId,
                    a.NombreGeneral,
                    Grupos = a.Grupos.Select(g => new GrupoBasicDto
                    {
                        GrupoId = g.GrupoId,
                        Rol = g.Rol
                    }).ToList()
                })
                .ToListAsync();

            foreach (var area in areasAsignadas)
            {
                if (!consolidatedAreas.Any(ca => ca.AreaId == area.AreaId))
                {
                    consolidatedAreas.Add(new AreaWithRoleDto
                    {
                        AreaId = area.AreaId,
                        NombreGeneral = area.NombreGeneral,
                        UserRole = "Asignado",
                        Grupos = area.Grupos
                    });
                }
            }

            _logger.LogInformation("BuildConsolidatedAreas para usuario {UserId} devolvió {Count} áreas",
                userId, consolidatedAreas.Count);
            return consolidatedAreas;
        }

        /// <summary>
        /// Reseteo general de contraseñas de los operadores (nov-2026, pedido del
        /// cliente): a todos los empleados sindicalizados su contraseña vuelve a ser su
        /// número de nómina (la misma con la que se dan de alta) y, al entrar, la
        /// pantalla les pide una nueva. No toca a quien además tiene un rol de
        /// administración (superusuario, jefe de área, líder de grupo, ingeniería
        /// industrial, gerente o RH): esas cuentas no son "solo operador".
        /// Pide la contraseña de quien lo hace, como eliminar un empleado.
        /// </summary>
        [HttpPost("resetear-passwords-sindicalizados")]
        [Authorize(Roles = "SuperUsuario,Super Usuario")]
        public async Task<IActionResult> ResetearPasswordsSindicalizados([FromBody] DeleteUserRequest request)
        {
            var currentUsername = User.Identity?.Name;
            var currentUser = await _dbContext.Users.FirstOrDefaultAsync(u => u.Username == currentUsername);
            if (currentUser == null)
                return Unauthorized(new ApiResponse<object>(false, null, "No hay sesión iniciada"));
            if (!PasswordHasher.VerifyPassword(request.AdminPassword ?? "", currentUser.PasswordSalt, currentUser.PasswordHash))
                return BadRequest(new ApiResponse<object>(false, null, "Contraseña incorrecta"));

            var sindicalizado = (int)RolEnum.Empleado_Sindicalizado;
            var administrativos = new[]
            {
                (int)RolEnum.Super_Usuario, (int)RolEnum.Jefe_De_Area, (int)RolEnum.Lider_De_Grupo,
                (int)RolEnum.Ingeniero_Industrial, (int)RolEnum.Gerente_BT, (int)RolEnum.RH
            };

            var candidatos = await _dbContext.Users
                .Include(u => u.Roles)
                .Where(u => u.Nomina.HasValue && u.Roles.Any(r => r.Id == sindicalizado))
                .ToListAsync();
            var operadores = candidatos.Where(u => !u.Roles.Any(r => administrativos.Contains(r.Id))).ToList();
            var omitidos = candidatos.Count - operadores.Count;

            var ahora = DateTime.UtcNow;
            foreach (var u in operadores)
            {
                var nomina = u.Nomina!.Value.ToString();
                var salt = Guid.NewGuid().ToString();
                u.PasswordSalt = salt;
                u.PasswordHash = PasswordHasher.HashPassword(nomina, salt);
                // Sin inicio de sesión registrado: al entrar se le pide contraseña nueva.
                u.UltimoInicioSesion = null;
                u.UpdatedAt = ahora;
                u.UpdatedBy = currentUser.Username;
            }
            await _dbContext.SaveChangesAsync();

            _logger.LogWarning(
                "Reseteo general de contraseñas de operadores por {Usuario}: {Total} reseteadas, {Omitidos} omitidas por tener rol administrativo.",
                currentUser.Username, operadores.Count, omitidos);

            var mensaje = $"Se resetearon {operadores.Count} contraseñas de operadores: ahora es su número de nómina " +
                          "y al entrar tendrán que poner una nueva." +
                          (omitidos > 0 ? $" No se tocaron {omitidos} cuentas que además tienen un rol de administración." : "");
            return Ok(new ApiResponse<object>(true, new { reseteadas = operadores.Count, omitidas = omitidos }, mensaje));
        }

        // EP: Eliminar empleado sindicalizado (tabla Users + tabla Empleados)
        [HttpPost("delete-sindicalizado/{id}")]
        [RolesAllowedAttribute("SuperUsuario", "Jefe De Area", "JefeDeArea", "IngenieroIndustrial", "Ingeniero Industrial")]
        public async Task<IActionResult> DeleteSindicalizado(int id, [FromBody] DeleteUserRequest request)
        {
            var userToDelete = await _dbContext.Users
                .Include(u => u.Roles)
                .FirstOrDefaultAsync(u => u.Id == id);

            if (userToDelete == null)
                return NotFound(new ApiResponse<object>(false, null, "Empleado no encontrado"));

            // Verificar que sea Empleado_Sindicalizado
            int rolId = (int)RolEnum.Empleado_Sindicalizado;
            if (!userToDelete.Roles.Any(r => r.Id == rolId))
                return BadRequest(new ApiResponse<object>(false, null, "El usuario no es un empleado sindicalizado"));

            // Verificar identidad del admin
            var currentUsername = User.Identity?.Name;
            var currentUser = await _dbContext.Users.FirstOrDefaultAsync(u => u.Username == currentUsername);
            if (currentUser == null)
                return Unauthorized(new ApiResponse<object>(false, null, "No hay sesión iniciada"));

            var hashedInput = PasswordHasher.HashPassword(request.AdminPassword, currentUser.PasswordSalt);
            if (hashedInput != currentUser.PasswordHash)
                return BadRequest(new ApiResponse<object>(false, null, "Contraseña incorrecta"));

            try
            {
                // Eliminar registro en tabla Empleados por Nomina
                if (userToDelete.Nomina.HasValue)
                {
                    var empleado = await _dbContext.Empleados
                        .FirstOrDefaultAsync(e => e.Nomina == userToDelete.Nomina.Value);
                    if (empleado != null)
                        _dbContext.Empleados.Remove(empleado);
                }

                // Limpiar dependencias del User
                var notificaciones = await _dbContext.Notificaciones
                    .Where(n => n.IdUsuarioEmisor == id || n.IdUsuarioReceptor == id)
                    .ToListAsync();
                if (notificaciones.Any()) _dbContext.Notificaciones.RemoveRange(notificaciones);

                var solicitudesReprog = await _dbContext.SolicitudesReprogramacion
                    .Where(sr => sr.EmpleadoId == id).ToListAsync();
                if (solicitudesReprog.Any()) _dbContext.SolicitudesReprogramacion.RemoveRange(solicitudesReprog);

                var solicitudesFestivos = await _dbContext.SolicitudesFestivosTrabajados
                    .Where(sf => sf.EmpleadoId == id).ToListAsync();
                if (solicitudesFestivos.Any()) _dbContext.SolicitudesFestivosTrabajados.RemoveRange(solicitudesFestivos);

                // Ver DeleteUser para la justificación: preservar historial entre
                // terceros cuando este usuario solo figura como aprobador/sindicato.
                var permutasAprobadasPorEsteUsuario = await _dbContext.Permutas
                    .Where(p => p.EmpleadoOrigenId != id && p.EmpleadoDestinoId != id
                             && p.SolicitadoPorId != id && p.JefeAprobadorId == id)
                    .ToListAsync();
                foreach (var p in permutasAprobadasPorEsteUsuario) p.JefeAprobadorId = null;

                var permutas = await _dbContext.Permutas
                    .Where(p => p.EmpleadoOrigenId == id || p.EmpleadoDestinoId == id
                             || p.SolicitadoPorId == id)
                    .ToListAsync();
                if (permutas.Any()) _dbContext.Permutas.RemoveRange(permutas);

                var incidenciasTerceros = await _dbContext.IncidenciasOPermisos
                    .Where(i => i.IdUsuarioEmpleado != id
                             && (i.IdUsuarioAutoiza == id || i.IdUsuarioSindicato == id))
                    .ToListAsync();
                foreach (var i in incidenciasTerceros)
                {
                    if (i.IdUsuarioSindicato == id) i.IdUsuarioSindicato = null;
                }

                var incidencias = await _dbContext.IncidenciasOPermisos
                    .Where(i => i.IdUsuarioEmpleado == id)
                    .ToListAsync();
                if (incidencias.Any()) _dbContext.IncidenciasOPermisos.RemoveRange(incidencias);

                var asignacionesBloque = await _dbContext.AsignacionesBloque
                    .Where(ab => ab.EmpleadoId == id).ToListAsync();
                if (asignacionesBloque.Any()) _dbContext.AsignacionesBloque.RemoveRange(asignacionesBloque);

                var cambiosBloque = await _dbContext.CambiosBloque
                    .Where(cb => cb.EmpleadoId == id).ToListAsync();
                if (cambiosBloque.Any()) _dbContext.CambiosBloque.RemoveRange(cambiosBloque);

                var vacaciones = await _dbContext.VacacionesProgramadas
                    .Where(v => v.EmpleadoId == id).ToListAsync();
                if (vacaciones.Any()) _dbContext.VacacionesProgramadas.RemoveRange(vacaciones);

                var diasCalendario = await _dbContext.DiasCalendarioEmpleado
                    .Where(d => d.IdUsuarioEmpleadoSindicalizado == id).ToListAsync();
                if (diasCalendario.Any()) _dbContext.DiasCalendarioEmpleado.RemoveRange(diasCalendario);

                var calendarios = await _dbContext.CalendarioEmpleados
                    .Where(c => c.IdUsuarioEmpleadoSindicalizado == id).ToListAsync();
                if (calendarios.Any()) _dbContext.CalendarioEmpleados.RemoveRange(calendarios);

                var festivosTrabajados = await _dbContext.DiasFestivosTrabajados
                    .Where(d => d.IdUsuarioEmpleadoSindicalizado == id).ToListAsync();
                if (festivosTrabajados.Any()) _dbContext.DiasFestivosTrabajados.RemoveRange(festivosTrabajados);

                var reservaciones = await _dbContext.ReservacionesDeVacacionesPorEmpleado
                    .Where(r => r.IdEmpleadoSindicalizado == id).ToListAsync();
                if (reservaciones.Any()) _dbContext.ReservacionesDeVacacionesPorEmpleado.RemoveRange(reservaciones);

                var bloquesTurnos = await _dbContext.EmpleadosXBloquesDeTurnos
                    .Where(e => e.IdEmpleadoSindicalAgendara == id).ToListAsync();
                if (bloquesTurnos.Any()) _dbContext.EmpleadosXBloquesDeTurnos.RemoveRange(bloquesTurnos);

                await _dbContext.SaveChangesAsync();

                _dbContext.Users.Remove(userToDelete);
                await _dbContext.SaveChangesAsync();

                _logger.LogInformation("Empleado sindicalizado {Id} eliminado por {Admin}", id, currentUsername);
                return Ok(new ApiResponse<object>(true, null, "Empleado eliminado correctamente"));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al eliminar empleado sindicalizado {Id}", id);
                return StatusCode(500, new ApiResponse<object>(false, null, "Error interno: " + ex.Message));
            }
        }
    }

    #region DTOs for UserController
    public class UsuariosPorRolRequest
    {
        public int? RolInt { get; set; }
        public string? RolString { get; set; }
    }

    public class UpdateMaquinaRequest
    {
        public required string Maquina { get; set; }
    }

    public class UpdateFechaIngresoRequest
    {
        public required DateOnly FechaIngreso { get; set; }
    }

    public class ChangeUserStatusRequest
    {
        public required int NewStatus { get; set; }
    }

    public class UserProfileRolDTO
    {
        public required string Name { get; set; }
        public required string Description { get; set; }
        public required string Abreviation { get; set; }
    }

    public class UpdateUserRequest
    {
        public required string Username { get; set; }
        public required string FullName { get; set; }
        public int? AreaId { get; set; }
        public int? GrupoId { get; set; }
        public required List<int> Roles { get; set; }
        public UserStatus Status { get; set; }
    }

    public class UserProfileDto
    {
        public int Id { get; set; }
        public required string Username { get; set; }
        public required string FullName { get; set; }
        public AreaProfileDto? Area { get; set; }
        public GrupoProfileDto? Grupo { get; set; }
        public string? Maquina { get; set; }
        public DateOnly? FechaIngreso { get; set; }
        public float? Antiguedad { get; set; }
        public List<UserProfileRolDTO> rols { get; set; } = new();
    }

    public class AreaProfileDto
    {
        public int AreaId { get; set; }
        public required string NombreGeneral { get; set; }
        public string? UnidadOrganizativaSap { get; set; }
    }

    public class GrupoProfileDto
    {
        public int GrupoId { get; set; }
        public required string Rol { get; set; }
        public string? IdentificadorSAP { get; set; }
    }

    public class UserListDto
    {
        public int Id { get; set; }
        public required string Username { get; set; }
        public required string FullName { get; set; }
        public UserStatus Status { get; set; }
        public AreaBasicDto? Area { get; set; }
        public GrupoBasicDto? Grupo { get; set; }
        public required List<UserRoleBasicDto> Roles { get; set; }
        // Áreas consolidadas con sus grupos según el rol del usuario
        public List<AreaWithRoleDto> Areas { get; set; } = new();
        public DateTime CreatedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
    }

    public class AreaBasicDto
    {
        public int AreaId { get; set; }
        public required string NombreGeneral { get; set; }
    }

    public class GrupoBasicDto
    {
        public int GrupoId { get; set; }
        public required string Rol { get; set; }
    }

    public class AreaWithRoleDto
    {
        public int AreaId { get; set; }
        public required string NombreGeneral { get; set; }
        public required string UserRole { get; set; } // "Jefe", "Lider", "Ingeniero"
        public List<GrupoBasicDto> Grupos { get; set; } = new();
    }

    public class UserRoleBasicDto
    {
        public int Id { get; set; }
        public required string Name { get; set; }
        public required string Abreviation { get; set; }
    }

    public class PaginatedUsersResponse
    {
        public required List<UserListDto> Users { get; set; }
        public int CurrentPage { get; set; }
        public int PageSize { get; set; }
        public int TotalUsers { get; set; }
        public int TotalPages { get; set; }
        public bool HasNextPage { get; set; }
        public bool HasPreviousPage { get; set; }
    }

    public class UserDetailDto
    {
        public int Id { get; set; }
        public required string FullName { get; set; }
        public required string Username { get; set; }
        public UserStatus Status { get; set; }
        public AreaBasicDto? Area { get; set; }
        public GrupoBasicDto? Grupo { get; set; }
        public required List<UserRoleBasicDto> Roles { get; set; }
        public string? Maquina { get; set; }
        public DateTime? FechaIngreso { get; set; }
        public DateTime CreatedAt { get; set; }
        public int CreatedBy { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        // Áreas consolidadas solo para roles de liderazgo
        public List<AreaWithRoleDto>? Areas { get; set; }
    }

    public class EmpleadosSindicalizadosGetListRequest
    {
        public int? AreaId { get; set; }
        public int? GrupoId { get; set; }
        public int? Page { get; set; }
        public int? PageSize { get; set; }
        /// <summary>true = sin dados de baja. Sin mandar = todos (como antes).</summary>
        public bool? SoloActivos { get; set; }
    }

    public class PaginatedEmpleadosResponse
    {
        public List<UsuarioInfoDto> Usuarios { get; set; }
        public int CurrentPage { get; set; }
        public int PageSize { get; set; }
        public int TotalUsers { get; set; }
        public int TotalPages { get; set; }
        public bool HasNextPage { get; set; }
        public bool HasPreviousPage { get; set; }
        public int? FilteredByArea { get; set; }
        public int? FilteredByGrupo { get; set; }
    }

    public class DeleteUserRequest
    {
        [System.Text.Json.Serialization.JsonPropertyName("adminPassword")]
        public required string AdminPassword { get; set; }
    }
    #endregion
}
