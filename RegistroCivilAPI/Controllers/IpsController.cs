using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RegistroCivilAPI.Models;
using RegistroCivilAPI.Services;

namespace RegistroCivilAPI.Controllers;

[Authorize(Roles = "Super Administrador")]
[Route("api/[controller]")]
[ApiController]
public class IpsController : ControllerBase
{
    private readonly RegistroCivilCitasContext _context;

    public IpsController(RegistroCivilCitasContext context)
    {
        _context = context;
    }

    [HttpGet("Panel")]
    public async Task<ActionResult> ObtenerPanelIps(
        [FromQuery] int idSede = 0,
        [FromQuery] string? busquedaIp = null,
        [FromQuery] string vista = "sospechosas",
        [FromQuery] int umbral = 2, DateTime? desde = null, DateTime? hasta = null)
    {
        await SeguridadValidacionHelper.EnsureIpsTableAsync(_context);
        await SeguridadValidacionHelper.ExpirarBloqueosIpAsync(_context);

        DateTime ahora = SeguridadValidacionHelper.AhoraMexico();
        DateTime inicioHoy = ahora.Date;
        DateTime finHoy = inicioHoy.AddDays(1);
        int umbralSeguro = Math.Clamp(umbral, 1, 50);
        string filtroIp = (busquedaIp ?? string.Empty).Trim();

        var citasQuery = _context.Citas
            .AsNoTracking()
            .Include(c => c.IdCiudadanoNavigation)
            .Include(c => c.IdSedeNavigation)
            .Where(c => c.IpOrigen != null && c.IpOrigen != "" && c.IpOrigen != "Desconocida");

        if (idSede > 0)
            citasQuery = citasQuery.Where(c => c.IdSede == idSede);

        if (desde > hasta) return BadRequest(new { mensaje = "Rango de fechas inválido." });
        var fin = hasta?.Date.AddDays(1);
        if (desde.HasValue) citasQuery = citasQuery.Where(c => c.FechaHoraInicio >= desde.Value.Date);
        if (fin.HasValue) citasQuery = citasQuery.Where(c => c.FechaHoraInicio < fin.Value);
        var citasRaw = await citasQuery
            .Select(c => new
            {
                c.IdCita,
                c.IpOrigen,
                c.Estatus,
                c.FechaHoraInicio,
                c.IdSede,
                SedeNombre = c.IdSedeNavigation.Nombre,
                Curp = c.IdCiudadanoNavigation.Curp,
                Telefono = c.IdCiudadanoNavigation.Telefono,
                Correo = c.CorreoCita ?? c.IdCiudadanoNavigation.Correo,
                c.Navegador,
                c.SistemaOperativo
            })
            .ToListAsync();

        var bloqueosActivos = await _context.IpsBloqueadas
            .AsNoTracking()
            .Include(b => b.IdSedeNavigation)
            .Where(b => b.Activo && b.FechaExpiracion > ahora)
            .OrderByDescending(b => b.FechaBloqueo)
            .ToListAsync();

        var bloqueosFiltrados = bloqueosActivos
            .Where(b => (!desde.HasValue || b.FechaBloqueo >= desde.Value.Date) && (!fin.HasValue || b.FechaBloqueo < fin.Value))
            .Where(b => idSede <= 0 || b.IdSede == null || b.IdSede == idSede)
            .Where(b => string.IsNullOrEmpty(filtroIp) || b.IpOrigen.Contains(filtroIp, StringComparison.OrdinalIgnoreCase))
            .Select(b => MapearBloqueo(b, ahora))
            .ToList();

        var gruposPorIp = citasRaw
            .GroupBy(c => SeguridadValidacionHelper.NormalizarIp(c.IpOrigen))
            .Select(g =>
            {
                string ip = g.Key;
                var activas = g.Where(x => SeguridadValidacionHelper.EstatusActivos.Contains(x.Estatus)).ToList();
                var bloqueo = bloqueosActivos.FirstOrDefault(b =>
                    b.IpOrigen == ip && (idSede <= 0 || b.IdSede == null || b.IdSede == idSede));

                int citasActivas = activas.Count;
                int citasTotales = g.Count();
                int citasHoy = g.Count(x => x.FechaHoraInicio >= inicioHoy && x.FechaHoraInicio < finHoy);
                int citasNoAsistio = g.Count(x => x.Estatus == "NO_ASISTIO");
                int telefonosDistintos = g
                    .Select(x => new string((x.Telefono ?? string.Empty).Where(char.IsDigit).ToArray()))
                    .Where(t => t.Length > 0)
                    .Distinct()
                    .Count();
                int correosDistintos = g
                    .Select(x => SeguridadValidacionHelper.NormalizarCorreo(x.Correo))
                    .Where(m => m.Length > 0)
                    .Distinct()
                    .Count();
                int curpsDistintas = g
                    .Select(x => (x.Curp ?? string.Empty).Trim().ToUpperInvariant())
                    .Where(k => k.Length > 0)
                    .Distinct()
                    .Count();

                bool esSospechosa = citasActivas >= umbralSeguro
                    || citasNoAsistio >= umbralSeguro;

                var ultima = g.OrderByDescending(x => x.FechaHoraInicio).First();

                return new IpResumenView
                {
                    IpOrigen = ip,
                    CitasActivas = citasActivas,
                    CitasTotales = citasTotales,
                    CitasHoy = citasHoy,
                    CitasNoAsistio = citasNoAsistio,
                    TelefonosDistintos = telefonosDistintos,
                    CorreosDistintos = correosDistintos,
                    CurpsDistintas = curpsDistintas,
                    SedesNombres = string.Join(", ", g.Select(x => x.SedeNombre).Distinct()),
                    UltimaCitaFecha = ultima.FechaHoraInicio,
                    UltimoNavegador = ultima.Navegador ?? "Desconocido",
                    UltimoSistemaOperativo = ultima.SistemaOperativo ?? "Desconocido",
                    EsSospechosa = esSospechosa,
                    EstaBloqueada = bloqueo != null,
                    BloqueoActivo = bloqueo == null ? null : MapearBloqueo(bloqueo, ahora)
                };
            })
            .ToList();

        // Incluir IPs bloqueadas manualmente aunque no tengan citas registradas todavía en esa sede
        foreach (var b in bloqueosFiltrados)
        {
            if (!gruposPorIp.Any(x => x.IpOrigen == b.IpOrigen))
            {
                gruposPorIp.Add(new IpResumenView
                {
                    IpOrigen = b.IpOrigen,
                    CitasActivas = 0,
                    CitasTotales = 0,
                    CitasHoy = 0,
                    CitasNoAsistio = 0,
                    TelefonosDistintos = 0,
                    CorreosDistintos = 0,
                    CurpsDistintas = 0,
                    SedesNombres = b.SedeNombre,
                    UltimaCitaFecha = b.FechaBloqueo,
                    UltimoNavegador = "—",
                    UltimoSistemaOperativo = "—",
                    EsSospechosa = false,
                    EstaBloqueada = true,
                    BloqueoActivo = b
                });
            }
        }

        IEnumerable<IpResumenView> ipsFiltradas = gruposPorIp;
        if (!string.IsNullOrEmpty(filtroIp))
        {
            ipsFiltradas = ipsFiltradas.Where(x => x.IpOrigen.Contains(filtroIp, StringComparison.OrdinalIgnoreCase));
        }

        string vistaNorm = (vista ?? "sospechosas").Trim().ToLowerInvariant();
        if (vistaNorm == "sospechosas")
        {
            ipsFiltradas = ipsFiltradas.Where(x => x.EsSospechosa);
        }
        else if (vistaNorm == "bloqueadas")
        {
            ipsFiltradas = ipsFiltradas.Where(x => x.EstaBloqueada);
        }

        var listaFinal = ipsFiltradas
            .OrderByDescending(x => x.EstaBloqueada)
            .ThenByDescending(x => x.CitasActivas)
            .ThenByDescending(x => x.CitasTotales)
            .ToList();

        return Ok(new
        {
            resumenTiempoReal = new
            {
                totalIpsRegistradas = gruposPorIp.Count,
                ipsSospechosasCount = gruposPorIp.Count(x => x.EsSospechosa),
                totalCitasActivasAnalizadas = gruposPorIp.Sum(x => x.CitasActivas),
                ipsBloqueadasActivasCount = bloqueosFiltrados.Count,
                ultimaActualizacion = ahora
            },
            ips = listaFinal,
            bloqueadas = bloqueosFiltrados
        });
    }

    [HttpGet("Historial")]
    public async Task<ActionResult> ObtenerHistorialIp([FromQuery] string ip, [FromQuery] int idSede = 0, DateTime? desde = null, DateTime? hasta = null)
    {
        await SeguridadValidacionHelper.EnsureIpsTableAsync(_context);
        await SeguridadValidacionHelper.ExpirarBloqueosIpAsync(_context);

        string ipNormalizada = SeguridadValidacionHelper.NormalizarIp(ip);
        if (string.IsNullOrWhiteSpace(ipNormalizada) || ipNormalizada == "Desconocida")
            return BadRequest(new { mensaje = "Ingrese una dirección IP válida para consultar su historial." });

        DateTime ahora = SeguridadValidacionHelper.AhoraMexico();
        string ipBuscada = (ip ?? string.Empty).Trim();

        var citasQuery = _context.Citas
            .AsNoTracking()
            .Include(c => c.IdCiudadanoNavigation)
            .Include(c => c.IdTramiteNavigation)
            .Include(c => c.IdSedeNavigation)
            .Where(c => c.IpOrigen != null && (c.IpOrigen == ipNormalizada || c.IpOrigen == ipBuscada || c.IpOrigen == $"::ffff:{ipNormalizada}"));

        if (idSede > 0)
            citasQuery = citasQuery.Where(c => c.IdSede == idSede);

        var fin = hasta?.Date.AddDays(1);
        if (desde.HasValue) citasQuery = citasQuery.Where(c => c.FechaHoraInicio >= desde.Value.Date);
        if (fin.HasValue) citasQuery = citasQuery.Where(c => c.FechaHoraInicio < fin.Value);
        var citasRaw = await citasQuery
            .OrderByDescending(c => c.FechaHoraInicio)
            .ToListAsync();

        var citas = citasRaw.Select(c => new
        {
            folio = c.IdCita,
            fechaHoraInicio = c.FechaHoraInicio,
            estatus = c.Estatus,
            ciudadano = $"{c.IdCiudadanoNavigation.Nombre} {c.IdCiudadanoNavigation.PrimerApellido} {c.IdCiudadanoNavigation.SegundoApellido}".Trim(),
            curp = c.IdCiudadanoNavigation.Curp,
            telefono = c.IdCiudadanoNavigation.Telefono,
            correo = c.CorreoCita ?? c.IdCiudadanoNavigation.Correo,
            tramite = c.IdTramiteNavigation.NombreTramite,
            idSede = c.IdSede,
            sede = c.IdSedeNavigation.Nombre,
            navegador = c.Navegador ?? "Desconocido",
            sistemaOperativo = c.SistemaOperativo ?? "Desconocido"
        }).ToList();

        var historialBloqueos = await _context.IpsBloqueadas
            .AsNoTracking()
            .Include(b => b.IdSedeNavigation)
            .Where(b => b.IpOrigen == ipNormalizada && (idSede <= 0 || b.IdSede == null || b.IdSede == idSede))
            .OrderByDescending(b => b.FechaBloqueo)
            .ToListAsync();

        var bloqueoActivo = historialBloqueos.FirstOrDefault(b => b.Activo && b.FechaExpiracion > ahora);
        var activas = citas.Where(c => SeguridadValidacionHelper.EstatusActivos.Contains(c.estatus)).ToList();

        return Ok(new
        {
            ipOrigen = ipNormalizada,
            resumen = new
            {
                totalCitas = citas.Count,
                citasActivas = activas.Count,
                citasAtendidas = citas.Count(c => c.estatus == "ATENDIDA"),
                citasCanceladas = citas.Count(c => c.estatus == "CANCELADA"),
                citasNoAsistio = citas.Count(c => c.estatus == "NO_ASISTIO"),
                telefonosDistintos = citas.Select(x => x.telefono).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().Count(),
                correosDistintos = citas.Select(x => SeguridadValidacionHelper.NormalizarCorreo(x.correo)).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct().Count(),
                curpsDistintas = citas.Select(x => x.curp).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().Count()
            },
            bloqueoActivo = bloqueoActivo == null ? null : MapearBloqueo(bloqueoActivo, ahora),
            historialBloqueos = historialBloqueos.Where(b => (!desde.HasValue || b.FechaBloqueo >= desde.Value.Date) && (!fin.HasValue || b.FechaBloqueo < fin.Value)).Select(b => MapearBloqueo(b, ahora)).ToList(),
            citas
        });
    }

    [HttpPost("Bloquear")]
    public async Task<ActionResult> BloquearIp([FromBody] BloqueoIpDTO dto)
    {
        await SeguridadValidacionHelper.EnsureIpsTableAsync(_context);
        await SeguridadValidacionHelper.ExpirarBloqueosIpAsync(_context);

        if (dto == null || string.IsNullOrWhiteSpace(dto.IpOrigen))
            return BadRequest(new { mensaje = "La dirección IP es obligatoria." });

        string ipNormalizada = SeguridadValidacionHelper.NormalizarIp(dto.IpOrigen);
        if (!IPAddress.TryParse(ipNormalizada, out _))
            return BadRequest(new { mensaje = "El formato de la dirección IP no es válido (ej. 201.144.10.5)." });

        string motivo = string.IsNullOrWhiteSpace(dto.Motivo)
            ? "Posible acaparamiento / actividad de gestor externo (bloqueo temporal 24h)"
            : dto.Motivo.Trim();
        if (motivo.Length > 255) motivo = motivo.Substring(0, 255);

        int? idSede = dto.IdSede.HasValue && dto.IdSede.Value > 0 ? dto.IdSede.Value : null;
        string nombreSede = "Todas las sedes (Global)";
        if (idSede.HasValue)
        {
            var sede = await _context.Sedes.AsNoTracking().FirstOrDefaultAsync(s => s.IdSede == idSede.Value);
            if (sede == null)
                return BadRequest(new { mensaje = "La sede seleccionada no existe." });
            nombreSede = sede.Nombre;
        }

        DateTime ahora = SeguridadValidacionHelper.AhoraMexico();
        bool yaBloqueada = await _context.IpsBloqueadas.AnyAsync(b =>
            b.Activo && b.FechaExpiracion > ahora && b.IpOrigen == ipNormalizada && b.IdSede == idSede);

        if (yaBloqueada)
            return Conflict(new { mensaje = $"La IP {ipNormalizada} ya cuenta con un bloqueo activo para {nombreSede}." });

        string actor = User.FindFirst(ClaimTypes.Name)?.Value ?? "SuperAdmin";
        DateTime expiracion = ahora.AddHours(24);

        var nuevoBloqueo = new IpBloqueada
        {
            IpOrigen = ipNormalizada,
            IdSede = idSede,
            Motivo = motivo,
            BloqueadoPor = actor,
            FechaBloqueo = ahora,
            FechaExpiracion = expiracion,
            Activo = true
        };

        _context.IpsBloqueadas.Add(nuevoBloqueo);
        await _context.SaveChangesAsync();

        _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(
            User, _context, "Ips_Bloqueadas", "INSERT", nuevoBloqueo.IdBloqueo.ToString(),
            null,
            $"IP bloqueada: {ipNormalizada}; Alcance: {nombreSede}; Motivo: {motivo}; Expira: {expiracion:dd/MM/yyyy HH:mm}"));
        await _context.SaveChangesAsync();

        return Ok(new
        {
            mensaje = $"IP {ipNormalizada} bloqueada temporalmente por 24 horas (hasta el {expiracion:dd/MM/yyyy HH:mm} hrs).",
            bloqueo = MapearBloqueo(nuevoBloqueo, ahora, nombreSede)
        });
    }

    [HttpPut("{idBloqueo}/desbloquear")]
    public async Task<ActionResult> DesbloquearIp(int idBloqueo)
    {
        await SeguridadValidacionHelper.EnsureIpsTableAsync(_context);

        var bloqueo = await _context.IpsBloqueadas
            .Include(b => b.IdSedeNavigation)
            .FirstOrDefaultAsync(b => b.IdBloqueo == idBloqueo);

        if (bloqueo == null)
            return NotFound(new { mensaje = "Registro de bloqueo no encontrado." });

        if (!bloqueo.Activo)
            return BadRequest(new { mensaje = "Esta IP ya había sido desbloqueada." });

        DateTime ahora = SeguridadValidacionHelper.AhoraMexico();
        string actor = User.FindFirst(ClaimTypes.Name)?.Value ?? "SuperAdmin";

        bloqueo.Activo = false;
        bloqueo.FechaDesbloqueo = ahora;
        bloqueo.DesbloqueadoPor = actor;

        string alcance = bloqueo.IdSedeNavigation?.Nombre ?? "Todas las sedes (Global)";
        _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(
            User, _context, "Ips_Bloqueadas", "UPDATE", bloqueo.IdBloqueo.ToString(),
            $"IP bloqueada: {bloqueo.IpOrigen}; Alcance: {alcance}",
            $"IP desbloqueada manualmente por {actor}"));

        await _context.SaveChangesAsync();

        return Ok(new { mensaje = $"La IP {bloqueo.IpOrigen} ha sido desbloqueada." });
    }

    private static BloqueoIpView MapearBloqueo(IpBloqueada b, DateTime ahora, string? sedeOverride = null)
    {
        int minutosRestantes = b.Activo && b.FechaExpiracion > ahora
            ? (int)Math.Max(0, Math.Ceiling((b.FechaExpiracion - ahora).TotalMinutes))
            : 0;
        int horas = minutosRestantes / 60;
        int mins = minutosRestantes % 60;
        string tiempoRestante = b.Activo && minutosRestantes > 0
            ? $"{horas}h {mins:D2}m"
            : (b.DesbloqueadoPor ?? "Expirado");

        return new BloqueoIpView
        {
            IdBloqueo = b.IdBloqueo,
            IpOrigen = b.IpOrigen,
            IdSede = b.IdSede,
            SedeNombre = sedeOverride ?? b.IdSedeNavigation?.Nombre ?? "Todas las sedes (Global)",
            Motivo = b.Motivo,
            BloqueadoPor = b.BloqueadoPor,
            FechaBloqueo = b.FechaBloqueo,
            FechaExpiracion = b.FechaExpiracion,
            Activo = b.Activo && b.FechaExpiracion > ahora,
            FechaDesbloqueo = b.FechaDesbloqueo,
            DesbloqueadoPor = b.DesbloqueadoPor,
            MinutosRestantes = minutosRestantes,
            TiempoRestanteTexto = tiempoRestante
        };
    }
}

public class BloqueoIpDTO
{
    public string IpOrigen { get; set; } = string.Empty;
    public int? IdSede { get; set; }
    public string? Motivo { get; set; }
}

public sealed class BloqueoIpView
{
    public int IdBloqueo { get; set; }
    public string IpOrigen { get; set; } = string.Empty;
    public int? IdSede { get; set; }
    public string SedeNombre { get; set; } = string.Empty;
    public string Motivo { get; set; } = string.Empty;
    public string BloqueadoPor { get; set; } = string.Empty;
    public DateTime FechaBloqueo { get; set; }
    public DateTime FechaExpiracion { get; set; }
    public bool Activo { get; set; }
    public DateTime? FechaDesbloqueo { get; set; }
    public string? DesbloqueadoPor { get; set; }
    public int MinutosRestantes { get; set; }
    public string TiempoRestanteTexto { get; set; } = string.Empty;
}

public sealed class IpResumenView
{
    public string IpOrigen { get; set; } = string.Empty;
    public int CitasActivas { get; set; }
    public int CitasTotales { get; set; }
    public int CitasHoy { get; set; }
    public int CitasNoAsistio { get; set; }
    public int TelefonosDistintos { get; set; }
    public int CorreosDistintos { get; set; }
    public int CurpsDistintas { get; set; }
    public string SedesNombres { get; set; } = string.Empty;
    public DateTime UltimaCitaFecha { get; set; }
    public string UltimoNavegador { get; set; } = string.Empty;
    public string UltimoSistemaOperativo { get; set; } = string.Empty;
    public bool EsSospechosa { get; set; }
    public bool EstaBloqueada { get; set; }
    public BloqueoIpView? BloqueoActivo { get; set; }
}
