using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RegistroCivilAPI.Models;

namespace RegistroCivilAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AvisosController : ControllerBase
    {
        private readonly RegistroCivilCitasContext _context;

        public AvisosController(RegistroCivilCitasContext context)
        {
            _context = context;
        }

        [HttpGet("Activo")]
        public async Task<ActionResult> GetAvisoActivo()
        {
            var aviso = await _context.AvisosGlobales
                .Where(a => a.Activo == true)
                .OrderByDescending(a=>a.IdAviso).FirstOrDefaultAsync();

            if (aviso == null) return NoContent();

            return Ok(new { aviso.Titulo, imagenUrl = aviso.ImagenUrl == "archivo" ? aviso.Mensaje :
                aviso.ImagenUrl?.StartsWith("https://") == true ? aviso.ImagenUrl : "images/aviso-horas.jpeg" });
        }

        [HttpGet("Activos")]
        public async Task<IActionResult> Activos()
        {
            var filas = await _context.AvisosGlobales.AsNoTracking().Where(a=>a.Activo==true)
                .OrderByDescending(a=>a.IdAviso).ToListAsync();
            return Ok(filas.Select(a=>new {a.IdAviso,a.Titulo,imagenUrl=a.ImagenUrl=="archivo" ? a.Mensaje :
                a.ImagenUrl?.StartsWith("https://")==true ? a.ImagenUrl : "images/aviso-horas.jpeg"}));
        }

        public record Publicacion(string? Imagen, bool Retirar, int? IdAviso);
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize(Roles="Super Administrador,Dirección")]
        [RequestSizeLimit(4300000)]
        public async Task<IActionResult> Publicar(Publicacion datos)
        {
            var src = datos.Imagen?.Trim() ?? "";
            bool archivo = src.StartsWith("data:image/");
            if (!datos.Retirar)
            {
                if (archivo)
                {
                    var partes = src.Split(',',2);
                    if (partes.Length != 2 || partes[0] is not ("data:image/png;base64" or "data:image/jpeg;base64"))
                        return BadRequest();
                    byte[] bytes;
                    try { bytes = Convert.FromBase64String(partes[1]); } catch (FormatException) { return BadRequest(); }
                    if (bytes.Length > 3145728 || !(partes[0].Contains("png")
                        ? bytes.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10})
                        : bytes.AsSpan().StartsWith(new byte[]{255,216,255}))) return BadRequest();
                }
                else if (src.Length > 500 || !src.StartsWith("https://") || !Uri.TryCreate(src,UriKind.Absolute,out var url) || url.UserInfo.Length > 0)
                    return BadRequest();
            }
            await using var tx = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            if (datos.Retirar)
            {
                if (!datos.IdAviso.HasValue) return BadRequest();
                await _context.AvisosGlobales.Where(a=>a.IdAviso==datos.IdAviso.Value)
                    .ExecuteUpdateAsync(x=>x.SetProperty(a=>a.Activo,false));
            }
            if (!datos.Retirar) _context.AvisosGlobales.Add(new AvisoGlobal {
                Activo=true,Titulo="Aviso del Registro Civil",ImagenUrl=archivo?"archivo":src,Mensaje=archivo?src:"Aviso"
            });
            await _context.SaveChangesAsync();
            await tx.CommitAsync();
            return NoContent();
        }
    }
}