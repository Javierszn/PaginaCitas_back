using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Microsoft.EntityFrameworkCore.Storage;
using RegistroCivilAPI.Models;
using System.Data;
using System;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;

namespace RegistroCivilAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AuthController : ControllerBase
    {
        private const int MaxIntentosFallidos = 5;
        private static readonly TimeSpan Pausa = TimeSpan.FromMinutes(5);
        private readonly RegistroCivilCitasContext _context;
        private readonly IConfiguration _config;

        public AuthController(RegistroCivilCitasContext context, IConfiguration config)
        {
            _context = context;
            _config = config;
        }

        private ActionResult Esperar(TimeSpan restante)
        {
            Response.Headers["Retry-After"] = ((int)Math.Ceiling(restante.TotalSeconds)).ToString();
            int minutos = (int)Math.Ceiling(restante.TotalMinutes);
            string espera = minutos == 1 ? "hasta un minuto" : $"{minutos} minutos";
            return StatusCode(429, new { mensaje = $"Demasiados intentos fallidos. Espera {espera} antes de volver a intentar." });
        }

        [HttpPost("login")]
        [EnableRateLimiting("Login")]
        public async Task<ActionResult> Login([FromBody] LoginDTO dto)
        {
            await using var controlIntentos = await _context.Database.BeginTransactionAsync();
            var user = await _context.UsuariosInternos
                .FromSqlInterpolated($"SELECT * FROM dbo.Usuarios_Internos WITH (UPDLOCK) WHERE username = {dto.Username}")
                .Include(u => u.IdRolNavigation).Include(u => u.IdSedeNavigation)
                .FirstOrDefaultAsync();

            if (user == null) return Unauthorized(new { mensaje = "Usuario o contraseña incorrectos." });
            if (user.Activo == false) return Unauthorized(new { mensaje = "Usuario bloqueado." });

            var ahora = DateTime.Now;
            if (user.BloqueadoHasta is DateTime hasta)
            {
                if (hasta > ahora)
                    return Esperar(hasta - ahora);

                user.IntentosFallidos = 0;
                user.BloqueadoHasta = null;
            }

            bool isPasswordValid = false;
            try
            {
                // Validación original con BCrypt conservada
                isPasswordValid = BCrypt.Net.BCrypt.Verify(dto.Password, user.PasswordHash);
            }
            catch
            {
                isPasswordValid = false;
            }

            if (!isPasswordValid)
            {
                user.IntentosFallidos++;
                bool pausaActiva = user.IntentosFallidos >= MaxIntentosFallidos;
                if (pausaActiva) user.BloqueadoHasta = ahora.Add(Pausa);

                await _context.SaveChangesAsync();
                await controlIntentos.CommitAsync();
                if (pausaActiva) return Esperar(Pausa);
                return Unauthorized(new { mensaje = $"Usuario o contraseña incorrectos. Intentos restantes: {MaxIntentosFallidos - user.IntentosFallidos}." });
            }

            user.IntentosFallidos = 0;
            user.BloqueadoHasta = null;
            await _context.SaveChangesAsync();
            await controlIntentos.CommitAsync();

            // Cierra accesos anteriores abandonados y crea el acceso actual en una sola transacción.
            int idAcceso = 0;
            DateTime horaMexico = DateTime.UtcNow.AddHours(-6);
            await using (var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable))
            {
                try
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "UPDATE Registro_Accesos SET fecha_logout = {0} WHERE fecha_logout IS NULL AND fecha_login <= {1}",
                        horaMexico, horaMexico.AddHours(-8));
                    await _context.Database.ExecuteSqlRawAsync(
                        "UPDATE Registro_Accesos SET fecha_logout = {0} WHERE username = {1} AND fecha_logout IS NULL",
                        horaMexico, user.Username);

                    await using var cmd = _context.Database.GetDbConnection().CreateCommand();
                    cmd.Transaction = transaction.GetDbTransaction();
                    cmd.CommandText = "INSERT INTO Registro_Accesos (username, fecha_login) OUTPUT INSERTED.id_acceso VALUES (@username, @fechaLogin)";

                    var paramUsername = cmd.CreateParameter();
                    paramUsername.ParameterName = "@username";
                    paramUsername.Value = user.Username;
                    cmd.Parameters.Add(paramUsername);

                    var paramFechaLogin = cmd.CreateParameter();
                    paramFechaLogin.ParameterName = "@fechaLogin";
                    paramFechaLogin.Value = horaMexico;
                    cmd.Parameters.Add(paramFechaLogin);

                    idAcceso = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                    await transaction.CommitAsync();
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }
            }

            var tokenString = GenerarTokenJWT(user, idAcceso);

            // Payload original conservado
            return Ok(new
            {
                idUsuario = user.IdUsuario,
                username = user.Username,
                nombreCompleto = user.NombreCompleto,
                correo = user.Correo,
                telefono = user.Telefono,
                rol = user.IdRolNavigation.NombreRol,
                idSede = user.IdSede,
                sede = user.IdSedeNavigation.Nombre,
                requiereCambioPassword = user.RequiereCambioPassword ?? true,
                idAcceso = idAcceso,
                token = tokenString
            });
        }


        [HttpPost("logout/{idAcceso}")]
        [Authorize]
        public async Task<ActionResult> Logout(int idAcceso)
        {

            var usernameClaim = User.FindFirst(ClaimTypes.Name)?.Value;
            var accesoClaim = User.FindFirst("AccesoId")?.Value;

            if (string.IsNullOrEmpty(usernameClaim) || !int.TryParse(accesoClaim, out int idAccesoToken) || idAccesoToken != idAcceso)
                return Unauthorized();

            await _context.Database.ExecuteSqlRawAsync(
                "UPDATE Registro_Accesos SET fecha_logout = {0} WHERE id_acceso = {1} AND username = {2} AND fecha_logout IS NULL",
                DateTime.UtcNow.AddHours(-6), idAcceso, usernameClaim);

            return Ok();
        }

        private string GenerarTokenJWT(UsuariosInterno user, int idAcceso)
        {
            var jwtSettings = _config.GetSection("JwtSettings");
            var keyBytes = Encoding.UTF8.GetBytes(jwtSettings["SecretKey"]);

            var claims = new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, user.Username),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
                new Claim(ClaimTypes.Name, user.Username),
                new Claim(ClaimTypes.NameIdentifier, user.IdUsuario.ToString()),
                new Claim("id_usuario", user.IdUsuario.ToString()),
                new Claim("AccesoId", idAcceso.ToString()),
                new Claim(ClaimTypes.Role, user.IdRolNavigation.NombreRol),
                new Claim("SedeId", user.IdSede.ToString())
            };

            var key = new SymmetricSecurityKey(keyBytes);
            var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

            var tokenDescriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Expires = DateTime.UtcNow.AddHours(8),
                Issuer = jwtSettings["Issuer"],
                Audience = jwtSettings["Audience"],
                SigningCredentials = creds
            };

            var tokenHandler = new JwtSecurityTokenHandler();
            var token = tokenHandler.CreateToken(tokenDescriptor);

            return tokenHandler.WriteToken(token);
        }
    }

    public class LoginDTO { public string Username { get; set; } public string Password { get; set; } }
}
