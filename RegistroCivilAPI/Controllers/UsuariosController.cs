using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RegistroCivilAPI.Models;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using System.ComponentModel.DataAnnotations;
using System;
using System.Security.Claims;
using System.Net.Mail;
using RegistroCivilAPI.Services;

namespace RegistroCivilAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class UsuariosController : ControllerBase
    {
        private readonly RegistroCivilCitasContext _context;
        private readonly IEmailService _emailService;

        public UsuariosController(RegistroCivilCitasContext context, IEmailService emailService)
        {
            _context = context;
            _emailService = emailService;
        }

        [HttpGet]
        [Authorize(Roles = "Super Administrador")]
        public async Task<ActionResult<IEnumerable<object>>> GetUsuarios()
        {
            return await _context.UsuariosInternos
                .Include(u => u.IdRolNavigation)
                .Include(u => u.IdSedeNavigation)
                .Select(u => new
                {
                    u.IdUsuario,
                    u.Username,
                    u.NombreCompleto,
                    u.Correo,
                    u.Telefono,
                    u.Activo,
                    u.IdSede,
                    u.IdRol,
                    Rol = u.IdRolNavigation.NombreRol,
                    Sede = u.IdSedeNavigation.Nombre
                }).ToListAsync();
        }

[HttpGet("Roles")]
        [Authorize(Roles = "Super Administrador")]
        public async Task<ActionResult> GetRoles()
        {
            var roles = await _context.Roles.OrderBy(r => r.IdRol)
                .Select(r => new { idRol = r.IdRol, nombreRol = r.NombreRol })
                .ToListAsync();
            return Ok(roles);
        }

        [HttpPost]
        [Authorize(Roles = "Super Administrador")]
        public async Task<ActionResult> CrearUsuario([FromBody] NuevoUsuarioDTO dto)
        {
            dto.Username = dto.Username.Trim();
            dto.NombreCompleto = dto.NombreCompleto.Trim();
            dto.Correo = dto.Correo?.Trim();

            if (string.IsNullOrWhiteSpace(dto.Username) || string.IsNullOrWhiteSpace(dto.NombreCompleto))
                return BadRequest(new { mensaje = "El nombre de usuario y el nombre completo son obligatorios." });
            if (!string.IsNullOrWhiteSpace(dto.Correo) && !MailAddress.TryCreate(dto.Correo, out _))
                return BadRequest(new { mensaje = "El correo electrónico no es válido." });

            if (await _context.UsuariosInternos.AnyAsync(u => u.Username.ToUpper() == dto.Username.ToUpper()))
                return BadRequest(new { mensaje = "El nombre de usuario ya existe." });

            var rol = await _context.Roles
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.IdRol == dto.IdRol);
            if (rol == null)
                return BadRequest(new { mensaje = "El rol seleccionado no existe." });

            var sede = await _context.Sedes
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.IdSede == dto.IdSede);
            if (sede == null)
                return BadRequest(new { mensaje = "La sede seleccionada no existe o ya no está disponible." });

            var usr = new UsuariosInterno
            {
                Username = dto.Username,
                NombreCompleto = dto.NombreCompleto,
                Correo = string.IsNullOrWhiteSpace(dto.Correo) ? null : dto.Correo,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password),
                IdRol = dto.IdRol,
                IdSede = dto.IdSede,
                Activo = true,
                RequiereCambioPassword = true
            };

            _context.UsuariosInternos.Add(usr);
            var detalleCreacion = $"Usuario: {usr.Username}; nombre: {usr.NombreCompleto}; rol: {rol.NombreRol}; sede: {sede.Nombre}";
            _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(User, _context, "Usuarios_Internos", "INSERT", dto.Username, null, detalleCreacion));
            await _context.SaveChangesAsync();

            return Ok(new { mensaje = "Usuario creado exitosamente." });
        }

        [HttpPut("{id}/activar-cuenta")]
        [Authorize]
        public async Task<ActionResult> ActivarCuenta(int id, [FromBody] ActivarCuentaDTO dto)
        {
            var idAutenticado = await ObtenerIdUsuarioAutenticadoAsync();
            if (idAutenticado != id)
                return Forbid();

            var usuario = await _context.UsuariosInternos.FindAsync(id);
            if (usuario == null) return NotFound(new { mensaje = "Usuario no encontrado." });
            var correo = dto.Correo?.Trim();
            var telefono = dto.Telefono?.Trim();
            if (!MailAddress.TryCreate(correo, out _))
                return BadRequest(new { mensaje = "Captura un correo electrónico válido." });
            if (!TelefonoValido(telefono))
                return BadRequest(new { mensaje = "Captura un teléfono válido de 7 a 20 caracteres." });

            usuario.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password);
            usuario.Correo = correo;
            usuario.Telefono = telefono;
            usuario.RequiereCambioPassword = false;
            _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(
                User, _context, "Usuarios_Internos", "UPDATE", id.ToString(), null,
                $"Contraseña personal y datos de contacto actualizados para {usuario.Username}; nombre: {usuario.NombreCompleto}."));
            await _context.SaveChangesAsync();
            return Ok(new { mensaje = "Contraseña y datos de seguridad actualizados." });
        }

        [HttpPut("{id}/perfil")]
        [Authorize]
        public async Task<ActionResult> ActualizarPerfil(int id, [FromBody] PerfilUsuarioDTO dto)
        {
            var idAutenticado = await ObtenerIdUsuarioAutenticadoAsync();
            if (idAutenticado != id)
                return Forbid();

            var usuario = await _context.UsuariosInternos.FindAsync(id);
            if (usuario == null) return NotFound(new { mensaje = "Usuario no encontrado." });
            var correo = dto.Correo?.Trim();
            var telefono = dto.Telefono?.Trim();
            if (!MailAddress.TryCreate(correo, out _))
                return BadRequest(new { mensaje = "Captura un correo electrónico válido." });
            if (!TelefonoValido(telefono))
                return BadRequest(new { mensaje = "Captura un teléfono válido de 7 a 20 caracteres." });

            var correoAnterior = usuario.Correo;
            var telefonoAnterior = usuario.Telefono;
            usuario.Correo = correo;
            usuario.Telefono = telefono;
            _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(
                User, _context, "Usuarios_Internos", "UPDATE", id.ToString(),
                $"Correo: {correoAnterior ?? "Sin correo"}; teléfono: {telefonoAnterior ?? "Sin teléfono"}",
                $"Correo: {correo}; teléfono: {telefono}"));
            await _context.SaveChangesAsync();
            return Ok(new { mensaje = "Datos de contacto actualizados.", correo = usuario.Correo, telefono = usuario.Telefono });
        }

        private static bool TelefonoValido(string? telefono) =>
            !string.IsNullOrWhiteSpace(telefono) && telefono.Trim().Length is >= 7 and <= 20 && telefono.Any(char.IsDigit);

        private async Task<int?> ObtenerIdUsuarioAutenticadoAsync()
        {
            var tiposId = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ClaimTypes.NameIdentifier, "nameid", "nameidentifier", "id_usuario", "IdUsuario"
            };
            var id = User.Claims
                .Where(claim => tiposId.Contains(claim.Type))
                .Select(claim => int.TryParse(claim.Value, out var parsed) ? (int?)parsed : null)
                .FirstOrDefault(value => value.HasValue);
            if (id.HasValue) return id;

            var username = User.FindFirst(ClaimTypes.Name)?.Value
                ?? User.FindFirst("unique_name")?.Value
                ?? User.FindFirst("sub")?.Value;
            if (string.IsNullOrWhiteSpace(username)) return null;

            return await _context.UsuariosInternos.AsNoTracking()
                .Where(user => user.Username == username)
                .Select(user => (int?)user.IdUsuario)
                .SingleOrDefaultAsync();
        }

        [HttpPut("{id}/estado")]
        [Authorize(Roles = "Super Administrador")]
        public async Task<ActionResult> ToggleEstado(int id)
        {
            var usr = await _context.UsuariosInternos.FindAsync(id);
            if (usr == null) return NotFound();

            var estadoAnterior = usr.Activo;
            usr.Activo = usr.Activo != true;
            var cuentaActiva = usr.Activo == true;
            var accionCuenta = cuentaActiva ? "Cuenta activada" : "Cuenta desactivada";
            _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(
                User, _context, "Usuarios_Internos", "UPDATE", id.ToString(),
                estadoAnterior == true ? "Cuenta activa" : "Cuenta desactivada",
                $"{accionCuenta}; usuario: {usr.Username}; nombre: {usr.NombreCompleto}"));
            await _context.SaveChangesAsync();
            return Ok();
        }

        [HttpPut("{id}/password")]
        [Authorize]
        public async Task<ActionResult> CambiarPassword(int id, [FromBody] PasswordDTO dto)
        {
            
            var esSuperAdmin = User.IsInRole("Super Administrador");
            var idClaim = User.Claims
                .Where(claim => claim.Type == ClaimTypes.NameIdentifier
                    || string.Equals(claim.Type, "nameid", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(claim.Type, "nameidentifier", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(claim.Type, "id_usuario", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(claim.Type, "IdUsuario", StringComparison.OrdinalIgnoreCase))
                .Select(claim => int.TryParse(claim.Value, out var parsedId) ? (int?)parsedId : null)
                .FirstOrDefault(parsedId => parsedId.HasValue);

            if (!esSuperAdmin)
            {
                if (idClaim != id)
                {
                    return Forbid();
                }
            }

            var usr = await _context.UsuariosInternos.FindAsync(id);
            if (usr == null) return NotFound(new { mensaje = "Usuario no encontrado." });

            bool requiereCambioEnSiguienteIngreso = esSuperAdmin && idClaim != id;
            if (requiereCambioEnSiguienteIngreso &&
                (string.IsNullOrWhiteSpace(usr.Correo) || !MailAddress.TryCreate(usr.Correo, out _)))
                return BadRequest(new { mensaje = "La cuenta no tiene un correo válido registrado. Actualice sus datos de contacto antes de restablecer la contraseña." });

            await using var transaction = await _context.Database.BeginTransactionAsync();
            usr.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password);
            usr.RequiereCambioPassword = requiereCambioEnSiguienteIngreso;
            string detalleBitacora = requiereCambioEnSiguienteIngreso
                ? $"Contraseña temporal restablecida para {usr.Username}; nombre: {usr.NombreCompleto}. Se solicitará una contraseña personal al ingresar."
                : $"Contraseña personal actualizada para {usr.Username}; nombre: {usr.NombreCompleto}.";
            _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(User, _context, "Usuarios_Internos", "UPDATE", id.ToString(), null, detalleBitacora));

            await _context.SaveChangesAsync();
            if (requiereCambioEnSiguienteIngreso)
            {
                bool correoEnviado = await _emailService.EnviarCorreoRecuperacionAsync(
                    usr.Correo!, usr.NombreCompleto, usr.Username, dto.Password);
                if (!correoEnviado)
                {
                    await transaction.RollbackAsync();
                    return StatusCode(502, new { mensaje = "No se pudo enviar el correo. No se cambió la contraseña. Verifique la configuración de correo e inténtelo de nuevo." });
                }
            }
            await transaction.CommitAsync();
            return Ok(new { mensaje = requiereCambioEnSiguienteIngreso
                ? "Contraseña temporal actualizada y enviada al correo registrado. El usuario deberá crear su contraseña personal al iniciar sesión."
                : "Contraseña actualizada correctamente." });
        }

        [HttpPut("{id}/sede")]
        [Authorize(Roles = "Super Administrador")]
        public async Task<ActionResult> CambiarSede(int id, [FromBody] SedeDTO dto)
        {
            var usr = await _context.UsuariosInternos.FindAsync(id);
            if (usr == null) return NotFound();

            var sedeAnterior = await _context.Sedes
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.IdSede == usr.IdSede);
            var sedeNueva = await _context.Sedes
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.IdSede == dto.IdSede);
            if (sedeNueva == null)
                return BadRequest(new { mensaje = "La sede seleccionada no existe o ya no está disponible." });

            usr.IdSede = dto.IdSede;
            var anterior = sedeAnterior?.Nombre ?? "Sin sede registrada";
            var nuevo = sedeNueva.Nombre;
            _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(
                User, _context, "Usuarios_Internos", "UPDATE", id.ToString(),
                $"Usuario: {usr.Username}; nombre: {usr.NombreCompleto}; sede: {anterior}",
                $"Usuario: {usr.Username}; nombre: {usr.NombreCompleto}; sede: {nuevo}"));
            await _context.SaveChangesAsync();
            return Ok(new { mensaje = "Sede actualizada." });
        }

        [HttpPut("{id}/rol")]
        [Authorize(Roles = "Super Administrador")]
        public async Task<ActionResult> CambiarRol(int id, [FromBody] CambiarRolDTO dto)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var usuario = await _context.UsuariosInternos.Include(u => u.IdRolNavigation)
                .FirstOrDefaultAsync(u => u.IdUsuario == id);
            if (usuario == null) return NotFound(new { mensaje = "Usuario no encontrado." });

            var rolNuevo = await _context.Roles.AsNoTracking().FirstOrDefaultAsync(rol => rol.IdRol == dto.IdRol);
            if (rolNuevo == null) return BadRequest(new { mensaje = "El rol seleccionado no existe." });
            if (usuario.IdRol == rolNuevo.IdRol) return Ok(new { mensaje = "Este usuario ya tiene ese rol." });

            string rolAnterior = usuario.IdRolNavigation.NombreRol;
            if (rolAnterior == "Super Administrador" && usuario.Activo != false &&
                !await _context.UsuariosInternos.AnyAsync(u => u.IdUsuario != id && u.Activo != false &&
                    u.IdRolNavigation.NombreRol == "Super Administrador"))
            {
                return Conflict(new { mensaje = "Debe quedar al menos un Super Administrador activo." });
            }

            usuario.IdRol = rolNuevo.IdRol;
            _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(
                User, _context, "Usuarios_Internos", "UPDATE", id.ToString(),
                $"Usuario: {usuario.Username}; rol: {rolAnterior}",
                $"Usuario: {usuario.Username}; rol: {rolNuevo.NombreRol}"));

            await _context.SaveChangesAsync();
            var horaMexico = DateTime.UtcNow.AddHours(-6);
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Registro_Accesos SET fecha_logout = {horaMexico} WHERE username = {usuario.Username} AND fecha_logout IS NULL");
            await transaction.CommitAsync();

            return Ok(new { mensaje = "Rol actualizado. El usuario debe volver a iniciar sesión para usar sus nuevos permisos." });
        }

        [HttpGet("Soporte")]
        [Authorize]  
        public async Task<ActionResult> GetUsuariosSoporte()
        {
            var usuarios = await _context.UsuariosInternos
                .Select(u => new { u.Username, u.NombreCompleto })
                .ToListAsync();
            return Ok(usuarios);
        }
        [HttpGet("Accesos")]
        [Authorize(Roles = "Super Administrador")]
        public async Task<ActionResult> GetAccesos([FromQuery] int page = 1, [FromQuery] int pageSize = 10, string? estado = null, DateTime? desde = null, DateTime? hasta = null, [FromQuery] string? fecha = null, [FromQuery] string? busqueda = null, [FromQuery] int? idSede = null)
        {
            DateTime horaMexico = DateTime.UtcNow.AddHours(-6);
            await _context.Database.ExecuteSqlRawAsync(
                "UPDATE Registro_Accesos SET fecha_logout = {0} WHERE fecha_logout IS NULL AND fecha_login <= {1}",
                horaMexico, horaMexico.AddHours(-8));

            await _context.Database.ExecuteSqlRawAsync(
                ";WITH SesionesAbiertas AS (" +
                "SELECT id_acceso, username, fecha_login, ROW_NUMBER() OVER (PARTITION BY username ORDER BY fecha_login DESC, id_acceso DESC) AS numero " +
                "FROM Registro_Accesos WHERE fecha_logout IS NULL) " +
                "UPDATE anterior SET fecha_logout = COALESCE(ultima.fecha_login, {0}) " +
                "FROM Registro_Accesos anterior " +
                "INNER JOIN SesionesAbiertas vieja ON vieja.id_acceso = anterior.id_acceso " +
                "INNER JOIN SesionesAbiertas ultima ON ultima.username = vieja.username AND ultima.numero = 1 " +
                "WHERE vieja.numero > 1",
                horaMexico);

            var query = _context.RegistroAccesos.AsQueryable();

            if (idSede.HasValue && idSede.Value > 0)
            {
                var usernamesDeSede = _context.UsuariosInternos
                    .Where(u => u.IdSede == idSede.Value)
                    .Select(u => u.Username);
                query = query.Where(a => usernamesDeSede.Contains(a.Username));
            }

            if (!string.IsNullOrWhiteSpace(busqueda))
            {
                var nombres = _context.UsuariosInternos.Where(u => EF.Functions.Collate(u.NombreCompleto, "Latin1_General_CI_AI").Contains(busqueda.Trim())).Select(u => u.Username);
                query = query.Where(a => nombres.Contains(a.Username) || a.Username.ToLower().Contains(busqueda.ToLower()) || a.IdAcceso.ToString() == busqueda);
            }
            if (estado == "abierta") query = query.Where(a => a.FechaLogout == null);
            if (estado == "cerrada") query = query.Where(a => a.FechaLogout != null);
            if (!desde.HasValue && !hasta.HasValue && DateTime.TryParse(fecha, out var dia)) desde = hasta = dia.Date;
            if (desde > hasta) return BadRequest(new { mensaje = "El inicio debe ser anterior o igual al fin." });
            var fin = hasta?.Date.AddDays(1);
            if (desde.HasValue) query = query.Where(x => x.FechaLogin >= desde.Value.Date);
            if (fin.HasValue) query = query.Where(x => x.FechaLogin < fin.Value);

            int total = await query.CountAsync();
            var accesos = await query.OrderByDescending(a => a.FechaLogin).ThenByDescending(a => a.IdAcceso)
                                     .Skip((page - 1) * pageSize)
                                     .Take(pageSize)
                                     .ToListAsync();

            return Ok(new
            {
                TotalRegistros = total,
                PaginaActual = page,
                TotalPaginas = (int)System.Math.Ceiling((double)total / pageSize),
                Datos = accesos
            });
        }

        [HttpPut("Accesos/{idAcceso}/cerrar")]
        [Authorize(Roles = "Super Administrador")]
        public async Task<ActionResult> CerrarSesionRemota(int idAcceso)
        {
            var acceso = await _context.RegistroAccesos.FindAsync(idAcceso);
            if (acceso == null) return NotFound(new { mensaje = "Registro no encontrado." });
            if (acceso.FechaLogout != null) return BadRequest(new { mensaje = "La sesión ya se encontraba cerrada." });

            acceso.FechaLogout = DateTime.UtcNow.AddHours(-6);
            _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(User, _context, "Registro_Accesos", "UPDATE", idAcceso.ToString(), "Sesión abierta", "Sesión cerrada remotamente"));
            await _context.SaveChangesAsync();
            return Ok(new { mensaje = "Sesión cerrada remotamente de forma exitosa." });
        }

        [HttpGet("EstadoSesion/{username}")]
        [Authorize]
        public async Task<ActionResult> VerificarEstadoSesionUsuario(string username)
        {
            var usernameToken = User.FindFirst(ClaimTypes.Name)?.Value;
            var accesoClaim = User.FindFirst("AccesoId")?.Value;
            if (!string.Equals(usernameToken, username, StringComparison.OrdinalIgnoreCase) || !int.TryParse(accesoClaim, out int idAcceso))
                return Ok(new { activa = false });

            var acceso = await _context.RegistroAccesos
                .FirstOrDefaultAsync(a => a.IdAcceso == idAcceso && a.Username == usernameToken);

            return Ok(new { activa = acceso != null && acceso.FechaLogout == null });
        }
    }

   

    public record CambiarRolDTO(int IdRol);

    public class NuevoUsuarioDTO
    {
        [Required(ErrorMessage = "El nombre de usuario es obligatorio.")]
        public string Username { get; set; }

        [Required(ErrorMessage = "La contraseña es obligatoria.")]
        [RegularExpression(@"^(?=.*[A-Z])(?=.*\d)(?=.*[\W_]).{6,}$", ErrorMessage = "La contraseña debe tener mínimo 6 caracteres, 1 mayúscula, 1 número y 1 carácter especial.")]
        public string Password { get; set; }

        [Required(ErrorMessage = "El nombre completo es obligatorio.")]
        public string NombreCompleto { get; set; }

        [EmailAddress(ErrorMessage = "El correo electrónico no es válido.")]
        [MaxLength(100)]
        public string? Correo { get; set; }

        public int IdRol { get; set; }
        public int IdSede { get; set; }
    }

    public class ActivarCuentaDTO
    {
        [Required]
        [RegularExpression(@"^(?=.*[A-Z])(?=.*\d)(?=.*[\W_]).{6,}$", ErrorMessage = "La contraseña debe tener mínimo 6 caracteres, 1 mayúscula, 1 número y 1 carácter especial.")]
        public string Password { get; set; }
        [Required, EmailAddress, MaxLength(100)] public string Correo { get; set; }
        [Required, MaxLength(20)] public string Telefono { get; set; }
    }

    public class PerfilUsuarioDTO
    {
        [Required, EmailAddress, MaxLength(100)] public string Correo { get; set; }
        [Required, MaxLength(20)] public string Telefono { get; set; }
    }

    public class PasswordDTO
    {
        [Required(ErrorMessage = "La contraseña es obligatoria.")]
        [RegularExpression(@"^(?=.*[A-Z])(?=.*\d)(?=.*[\W_]).{6,}$", ErrorMessage = "La contraseña debe tener mínimo 6 caracteres, 1 mayúscula, 1 número y 1 carácter especial.")]
        public string Password { get; set; }
    }

    public class SedeDTO
    {
        public int IdSede { get; set; }
    }
}

