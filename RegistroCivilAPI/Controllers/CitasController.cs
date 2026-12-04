using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;
using RegistroCivilAPI.Models;
using RegistroCivilAPI.Services;

namespace RegistroCivilAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class CitasController : ControllerBase
    {
        private readonly RegistroCivilCitasContext _context;
        private readonly IConfiguration _config;
        private readonly IEmailService _emailService;
        private readonly IHttpClientFactory _httpClientFactory;

        private static List<string> ObtenerVariantesTelefono(string? telefono)
        {
            string digitos = new string((telefono ?? string.Empty).Where(char.IsDigit).ToArray());
            var variantes = new HashSet<string>(StringComparer.Ordinal) { digitos };

            // Compatibilidad entre registros mexicanos guardados con y sin lada +52.
            if (digitos.StartsWith("52", StringComparison.Ordinal) && digitos.Length == 12)
                variantes.Add(digitos.Substring(2));
            else if (digitos.Length == 10)
                variantes.Add("52" + digitos);

            variantes.Remove(string.Empty);
            return variantes.ToList();
        }

        public CitasController(RegistroCivilCitasContext context, IConfiguration config, IEmailService emailService, IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _config = config;
            _emailService = emailService;
            _httpClientFactory = httpClientFactory;
        }

        private async Task AutoActualizarInasistenciasAsync()
        {
            // Informes debe confirmar la llegada dentro de los 25 minutos posteriores a la hora de inicio.
            // Sin confirmación se convierte en inasistencia y aplica la sanción vigente.
            DateTime limiteConfirmacionMexico = DateTime.UtcNow.AddHours(-6).AddMinutes(-25);
            await _context.Database.ExecuteSqlRawAsync(
                "UPDATE Citas SET estatus = 'NO_ASISTIO' WHERE estatus IN ('PROGRAMADA', 'REPROGRAMADA') AND fecha_hora_inicio <= {0}",
                limiteConfirmacionMexico);

            DateTime ahoraMexico = DateTime.UtcNow.AddHours(-6);
            await _context.Database.ExecuteSqlRawAsync(
                "UPDATE Citas SET estatus = 'CANCELADA' WHERE estatus IN ('CANCELADA_INHABIL', 'PRESENCIAL_PENDIENTE') AND fecha_limite_resolucion_inhabil < {0}",
                ahoraMexico);
        }

        [HttpGet("Horarios")]
        public async Task<ActionResult<IEnumerable<string>>> ObtenerHorariosDisponibles(int idSede, int idTramite, [FromQuery] string fecha, string? folioReagendar = null)
        {
            await AutoActualizarInasistenciasAsync();

            if (!DateTime.TryParse(fecha, out DateTime fechaCita))
                return BadRequest("Formato de fecha inválido.");

            var slots = await Disponibles(idSede, idTramite, fechaCita.Date, folioReagendar);
            return Ok(slots.Select(h => h.ToString("HH:mm")).ToList());
        }

        private async Task<List<DateTime>> Disponibles(int idSede, int idTramite, DateTime fechaCita, string? excluir = null)
        {
            DateTime hoyMexicoFecha = DateTime.UtcNow.AddHours(-6).Date;
            if (fechaCita.Date < hoyMexicoFecha) return [];

            var inhabil = await _context.DiasInhabiles.AnyAsync(d => d.FechaBloqueada == DateOnly.FromDateTime(fechaCita) && (d.IdSede == idSede || d.IdSede == null));
            if (inhabil) return [];

            byte diaSemana = (byte)(fechaCita.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)fechaCita.DayOfWeek);
            var horarioSede = await _context.HorariosSedes.FirstOrDefaultAsync(h => h.IdSede == idSede && h.DiaSemana == diaSemana);
            if (horarioSede == null) return [];

            var tramite = await _context.Tramites.AsNoTracking().SingleOrDefaultAsync(t => t.IdTramite == idTramite);
            if (tramite?.Activo != true) return [];
            if (tramite.IdSede.HasValue && tramite.IdSede.Value != idSede) return [];
            if (tramite.IdSede.HasValue && fechaCita.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                return [];

            var general = await _context.ConfiguracionAgendas.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1);
            var desde = tramite.FechaInicioPermitida ?? general?.FechaInicio;
            var hasta = tramite.FechaFinPermitida ?? general?.FechaFin;
            if (fechaCita < desde?.Date || fechaCita > hasta?.Date) return [];

            int minutos = tramite.DuracionMinutos > 0 ? tramite.DuracionMinutos : 30;
            var inicio = fechaCita.Add((tramite.HoraApertura ?? horarioSede.HoraApertura).ToTimeSpan());
            var cierre = fechaCita.Add((tramite.HoraCierre ?? horarioSede.HoraCierre).ToTimeSpan());
            var ocupadas = await _context.Citas
                .Where(c => c.IdSede == idSede && c.IdTramite == idTramite && (excluir == null || c.IdCita != excluir) &&
                    c.FechaHoraInicio < fechaCita.AddDays(1) && c.FechaHoraFin > fechaCita &&
                    !c.Estatus.StartsWith("CANCELADA") && c.Estatus != "PRESENCIAL_PENDIENTE")
                .Select(c => new { c.FechaHoraInicio, c.FechaHoraFin }).ToListAsync();
            int libres = tramite.LimiteDiarioSede - ocupadas.Count(c => c.FechaHoraInicio >= fechaCita);
            var ahora = DateTime.UtcNow.AddHours(-6);
            DateTime? anterior = null;
            if (!string.IsNullOrWhiteSpace(excluir))
                anterior = await _context.Citas.Where(c => c.IdCita == excluir && c.IdTramite == idTramite && c.IdSede == idSede)
                    .Select(c => (DateTime?)c.FechaHoraInicio).SingleOrDefaultAsync();
            var horarios = new List<DateTime>();
            for (var hora = inicio; horarios.Count < libres && hora.AddMinutes(minutos) <= cierre; hora = hora.AddMinutes(minutos))
            {
                var fin = hora.AddMinutes(minutos);
                if (hora != anterior && hora > ahora && !ocupadas.Any(c => c.FechaHoraInicio < fin && c.FechaHoraFin > hora))
                    horarios.Add(hora);
            }
            return horarios;
        }

        [HttpPost]
        public async Task<ActionResult> AgendarCita([FromBody] CitaDTO solicitud)
        {
            if (!await ValidarReCaptcha(solicitud.CaptchaToken))
                return BadRequest(new { mensaje = "Por favor, complete la verificación de seguridad reCAPTCHA para continuar." });

            string ipCliente = SeguridadValidacionHelper.NormalizarIp(HttpContext.Connection.RemoteIpAddress?.ToString());
            var bloqueoIp = await SeguridadValidacionHelper.ObtenerBloqueoActivoAsync(_context, ipCliente, solicitud.IdSede);
            if (bloqueoIp != null)
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    mensaje = $"Esta conexión tiene una restricción temporal para agendar citas hasta el {bloqueoIp.FechaExpiracion:dd/MM/yyyy HH:mm} hrs. Motivo: {bloqueoIp.Motivo}."
                });

            DateTime horaMexicoActual = DateTime.UtcNow.AddHours(-6);
            if (solicitud.FechaHora <= horaMexicoActual)
                return BadRequest(new { mensaje = "La fecha y hora seleccionadas ya pasaron. Seleccione un horario futuro." });

            if (solicitud.Asistida && (!User.IsInRole("Informes-Agendador") ||
                !int.TryParse(User.FindFirst("id_usuario")?.Value, out var empleado) ||
                !await _context.UsuariosInternos.AnyAsync(u => u.IdUsuario == empleado && u.Activo == true &&
                    u.IdRolNavigation.NombreRol == "Informes-Agendador"))) return Forbid();
            string correoDestino = solicitud.Correo?.Trim() ?? "";
            if (correoDestino.Length == 0 ? !solicitud.Asistida :
                !System.Net.Mail.MailAddress.TryCreate(correoDestino, out var mail) || mail.Address != correoDestino || !mail.Host.Contains('.'))
                return BadRequest(new { mensaje = "Escribe un correo electrónico válido para recibir la confirmación de la cita." });
            if (correoDestino.Length > 100)
                return BadRequest(new { mensaje = "El correo electrónico no puede superar los 100 caracteres." });
            string correoNormalizado = SeguridadValidacionHelper.NormalizarCorreo(correoDestino);

            await AutoActualizarInasistenciasAsync();

            try
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                string curpBuscado = string.IsNullOrWhiteSpace(solicitud.Curp) ? null : solicitud.Curp.Trim().ToUpperInvariant();
                string nombreBuscado = CompactarEspaciosNombre(solicitud.Nombre ?? string.Empty);
                string telLimpio = new string((solicitud.Telefono ?? string.Empty).Where(char.IsDigit).ToArray());

                // El portal envía la lada internacional junto con los 10 dígitos nacionales.
                // Se aceptan también los teléfonos locales de 10 dígitos guardados por versiones anteriores.
                if (telLimpio.Length < 10 || telLimpio.Length > 15)
                    return BadRequest(new { mensaje = "El teléfono debe incluir 10 dígitos nacionales y su lada, con un máximo de 15 dígitos." });

                if (string.IsNullOrWhiteSpace(curpBuscado) && string.IsNullOrWhiteSpace(nombreBuscado))
                    return BadRequest(new { mensaje = "Debe proporcionar la CURP o el nombre completo para identificar a la persona." });

                Ciudadano ciudadano = null;
                if (!string.IsNullOrWhiteSpace(curpBuscado))
                    ciudadano = await _context.Ciudadanos.FirstOrDefaultAsync(c => c.Curp == curpBuscado);

                if (ciudadano == null && string.IsNullOrWhiteSpace(curpBuscado) && !string.IsNullOrWhiteSpace(nombreBuscado))
                {
                    var tokensNombre = nombreBuscado.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var candidatosNombre = await _context.Ciudadanos
                        .Where(c => c.Nombre.ToUpper() == tokensNombre[0].ToUpper())
                        .ToListAsync();
                    var coincidenciasNombre = candidatosNombre
                        .Where(c => NombreCoincide(c, nombreBuscado))
                        .ToList();

                    if (coincidenciasNombre.Count > 1)
                        return BadRequest(new { mensaje = "Hay más de un registro con ese nombre. Capture la CURP para identificar correctamente a la persona." });

                    if (coincidenciasNombre.Count == 1)
                        ciudadano = coincidenciasNombre[0];
                }

                if (ciudadano == null)
                {
                    string curpFinal = curpBuscado ?? "ENM" + Guid.NewGuid().ToString("N").Substring(0, 15).ToUpperInvariant();
                    string nombreSeguro = nombreBuscado ?? string.Empty;
                    var partesNombre = nombreSeguro.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                    string origenRegistro = string.IsNullOrWhiteSpace(solicitud.EstadoRegistro) ? solicitud.MunicipioRegistro : $"{solicitud.EstadoRegistro} - {solicitud.MunicipioRegistro}";
                    if (string.IsNullOrWhiteSpace(origenRegistro)) origenRegistro = "MANUAL";
                    if (origenRegistro.Length > 145) origenRegistro = origenRegistro.Substring(0, 145);

                    ciudadano = new Ciudadano
                    {
                        Curp = curpFinal,
                        Nombre = partesNombre.Length > 0 ? partesNombre[0].Substring(0, Math.Min(partesNombre[0].Length, 50)) : "",
                        PrimerApellido = partesNombre.Length > 1 ? partesNombre[1].Substring(0, Math.Min(partesNombre[1].Length, 50)) : "",
                        SegundoApellido = partesNombre.Length > 2 ? string.Join(" ", partesNombre.Skip(2)).Substring(0, Math.Min(string.Join(" ", partesNombre.Skip(2)).Length, 50)) : "",
                        Correo = correoDestino,
                        Telefono = telLimpio,
                        OrigenRegistro = origenRegistro
                    };
                    _context.Ciudadanos.Add(ciudadano);
                    await _context.SaveChangesAsync();
                }
                else
                {
                    ciudadano.Telefono = telLimpio;
                    if (correoDestino.Length > 0) ciudadano.Correo = correoDestino;
                    if (string.IsNullOrWhiteSpace(ciudadano.Nombre) && !string.IsNullOrWhiteSpace(nombreBuscado))
                    {
                        var partes = nombreBuscado.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                        ciudadano.Nombre = new string(partes[0].Take(50).ToArray());
                        ciudadano.PrimerApellido = new string((partes.ElementAtOrDefault(1) ?? "").Take(50).ToArray());
                        ciudadano.SegundoApellido = new string((partes.ElementAtOrDefault(2) ?? "").Take(50).ToArray());
                    }
                }

                var telefonosParaComparar = ObtenerVariantesTelefono(telLimpio);
                var ciudadanosMismoNombreTelefono = await _context.Ciudadanos
                    .Where(c => c.Telefono != null && telefonosParaComparar.Contains(c.Telefono))
                    .ToListAsync();
                var idsCiudadanoMismoNombreTelefono = ciudadanosMismoNombreTelefono
                    .Where(c => NombreCoincide(c, nombreBuscado))
                    .Select(c => c.IdCiudadano)
                    .Append(ciudadano.IdCiudadano)
                    .Distinct()
                    .ToList();

                // El mismo teléfono no puede mantener dos citas activas del mismo trámite,
                // aunque se capture otra CURP, fecha u oficina. Al terminar/cancelar la cita,
                // el teléfono vuelve a estar disponible porque solo se consulta en citas activas.
                bool telefonoYaTieneEsteTramiteActivo = await _context.Citas.AnyAsync(c =>
                    c.IdTramite == solicitud.IdTramite &&
                    (c.Estatus == "PROGRAMADA" || c.Estatus == "CONFIRMADA" || c.Estatus == "REPROGRAMADA" ||
                     c.Estatus == "CANCELADA_INHABIL" || c.Estatus == "PRESENCIAL_PENDIENTE") &&
                    c.IdCiudadanoNavigation.Telefono != null &&
                    telefonosParaComparar.Contains(c.IdCiudadanoNavigation.Telefono));

                if (telefonoYaTieneEsteTramiteActivo)
                    return BadRequest(new { mensaje = "Este teléfono ya tiene una cita activa para este trámite. Debe resolverse antes de reservar otra." });

                var correosMismoTramiteActivos = await _context.Citas
                    .Where(c =>
                        c.IdTramite == solicitud.IdTramite &&
                        SeguridadValidacionHelper.EstatusActivos.Contains(c.Estatus) &&
                        (c.CorreoCita ?? c.IdCiudadanoNavigation.Correo) != null)
                    .Select(c => (c.CorreoCita ?? c.IdCiudadanoNavigation.Correo)!)
                    .ToListAsync();

                if (correoDestino.Length > 0 && correosMismoTramiteActivos.Any(m => SeguridadValidacionHelper.NormalizarCorreo(m) == correoNormalizado))
                    return BadRequest(new { mensaje = "Este correo electrónico ya tiene una cita activa para este trámite. Debe resolverse antes de reservar otra." });

                DateTime limiteCastigo = DateTime.UtcNow.AddHours(-6).AddDays(-7);
                var penalizado = await _context.Citas.AnyAsync(c => c.IdCiudadano == ciudadano.IdCiudadano && c.Estatus == "NO_ASISTIO" && c.FechaHoraInicio >= limiteCastigo);
                if (penalizado)
                {
                    return BadRequest(new { mensaje = "Sistema de Penalización: Usted cuenta con una inasistencia reciente. Podrá agendar nuevas citas al transcurrir 1 semana." });
                }

                var citaMismoTramite = await _context.Citas.AnyAsync(c =>
                    idsCiudadanoMismoNombreTelefono.Contains(c.IdCiudadano) &&
                    c.IdTramite == solicitud.IdTramite &&
                    (c.Estatus == "PROGRAMADA" || c.Estatus == "CONFIRMADA" || c.Estatus == "REPROGRAMADA" ||
                     c.Estatus == "CANCELADA_INHABIL" || c.Estatus == "PRESENCIAL_PENDIENTE"));

                if (citaMismoTramite) return BadRequest(new { mensaje = "Ya existe una cita activa para este trámite con esta CURP o con el mismo nombre y teléfono. Debes resolverla antes de reservar otra." });
                var tramiteEntity = await _context.Tramites.FindAsync(solicitud.IdTramite);
                if (tramiteEntity == null) return BadRequest(new { mensaje = "Trámite no encontrado." });
                if (tramiteEntity.IdSede.HasValue && tramiteEntity.IdSede.Value != solicitud.IdSede)
                    return BadRequest(new { mensaje = "Este trámite solo está disponible en la sede de la Dirección del Registro Civil, Zona Centro." });
                if (string.Equals(tramiteEntity.NombreTramite, "CURP BIOMÉTRICA", StringComparison.OrdinalIgnoreCase) && solicitud.FechaHora.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                    return BadRequest(new { mensaje = "La CURP Biométrica solo se atiende de lunes a viernes." });

                if (!(await Disponibles(solicitud.IdSede, solicitud.IdTramite, solicitud.FechaHora.Date)).Contains(solicitud.FechaHora))
                    return Conflict(new { mensaje = "Horario sin disponibilidad. Actualice los horarios y seleccione otro." });

                int duracion = tramiteEntity.DuracionMinutos > 0 ? tramiteEntity.DuracionMinutos : 30;
                DateTime fechaFin = solicitud.FechaHora.AddMinutes(duracion);

                string folio;

                try
                {
                    var inicioDia = solicitud.FechaHora.Date;
                    var finDia = inicioDia.AddDays(1);

                    bool telefonoYaAgendadoEnEseBloque = await _context.Citas
                        .AnyAsync(c =>
                            c.FechaHoraInicio >= inicioDia && c.FechaHoraInicio < finDia &&
                            c.FechaHoraInicio < fechaFin && c.FechaHoraFin > solicitud.FechaHora &&
                            (c.Estatus == "PROGRAMADA" || c.Estatus == "CONFIRMADA" || c.Estatus == "REPROGRAMADA" ||
                             c.Estatus == "CANCELADA_INHABIL" || c.Estatus == "PRESENCIAL_PENDIENTE") &&
                            c.IdCiudadanoNavigation.Telefono != null &&
                            telefonosParaComparar.Contains(c.IdCiudadanoNavigation.Telefono));

                    if (telefonoYaAgendadoEnEseBloque)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new { mensaje = "Este teléfono ya tiene una cita activa en ese día y horario, aunque sea para otro trámite o sede." });
                    }

                    var correosEnEseBloque = await _context.Citas
                        .Where(c =>
                            c.FechaHoraInicio >= inicioDia && c.FechaHoraInicio < finDia &&
                            c.FechaHoraInicio < fechaFin && c.FechaHoraFin > solicitud.FechaHora &&
                            SeguridadValidacionHelper.EstatusActivos.Contains(c.Estatus) &&
                            (c.CorreoCita ?? c.IdCiudadanoNavigation.Correo) != null)
                        .Select(c => (c.CorreoCita ?? c.IdCiudadanoNavigation.Correo)!)
                        .ToListAsync();

                    if (correoDestino.Length > 0 && correosEnEseBloque.Any(m => SeguridadValidacionHelper.NormalizarCorreo(m) == correoNormalizado))
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new { mensaje = "Este correo electrónico ya tiene una cita activa en ese día y horario, aunque sea para otro trámite o sede." });
                    }

                    bool solapada = await _context.Citas.AnyAsync(c =>
                        c.IdSede == solicitud.IdSede &&
                        c.IdTramite == solicitud.IdTramite &&
                        (c.Estatus == "PROGRAMADA" || c.Estatus == "CONFIRMADA" || c.Estatus == "REPROGRAMADA") &&
                        c.FechaHoraInicio < fechaFin &&
                        c.FechaHoraFin > solicitud.FechaHora);

                    if (solapada)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest(new { mensaje = "Ese horario acaba de ser tomado por otro ciudadano. Por favor seleccione otro horario disponible." });
                    }

                    bool ciudadanoYaTieneCitaEnEseHorario = await _context.Citas.AnyAsync(c =>
                        c.IdCiudadano == ciudadano.IdCiudadano &&
                        (c.Estatus == "PROGRAMADA" || c.Estatus == "CONFIRMADA" || c.Estatus == "REPROGRAMADA" ||
                         c.Estatus == "CANCELADA_INHABIL" || c.Estatus == "PRESENCIAL_PENDIENTE") &&
                        c.FechaHoraInicio < fechaFin && c.FechaHoraFin > solicitud.FechaHora);

                    if (ciudadanoYaTieneCitaEnEseHorario)
                    {
                        await transaction.RollbackAsync();
                        return Conflict(new { mensaje = "Ya tienes otra cita activa a esa hora. Elige un horario distinto." });
                    }

                    folio = Guid.NewGuid().ToString().Substring(0, 8);
                    string ip = ipCliente;

                    await _context.Database.ExecuteSqlRawAsync(
                        "INSERT INTO Citas (id_cita, id_ciudadano, id_tramite, id_sede, fecha_hora_inicio, fecha_hora_fin, estatus, ip_origen, navegador, sistema_operativo, correo_cita) VALUES ({0}, {1}, {2}, {3}, {4}, {5}, 'PROGRAMADA', {6}, {7}, {8}, {9})",
                        folio, ciudadano.IdCiudadano, solicitud.IdTramite, solicitud.IdSede, solicitud.FechaHora, fechaFin, ip, solicitud.Navegador ?? "Desconocido", solicitud.SistemaOperativo ?? "Desconocido", correoDestino);

                    if (solicitud.Asistida)
                    {
                        _context.BitacoraAuditoria.Add(await BitacoraHelper.CrearAsync(User, _context, "Citas", "INSERT", folio, null, "Agenda asistida"));
                    }
                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();
                }
                catch
                {
                    await transaction.RollbackAsync();
                    throw;
                }

                var sedeEntity = await _context.Sedes.FindAsync(solicitud.IdSede);

                string nombreSede = sedeEntity?.Nombre ?? "Oficina del Registro Civil";
                string requisitosTramite = tramiteEntity.Requisitos ?? "Por favor comuníquese a la sede para confirmar los requisitos obligatorios.";

                string nombreCompleto = $"{ciudadano.Nombre} {ciudadano.PrimerApellido} {ciudadano.SegundoApellido}".Trim();
                string identificadorParaCorreo = !string.IsNullOrWhiteSpace(nombreCompleto) ? nombreCompleto : $"CURP: {ciudadano.Curp}";

                if (correoDestino.Length > 0) await _emailService.EnviarCorreoConfirmacionAsync(correoDestino, identificadorParaCorreo, folio, solicitud.FechaHora, tramiteEntity.NombreTramite, tramiteEntity.Costo, nombreSede, requisitosTramite);

                return Ok(new { mensaje = "Cita agendada con éxito", folio = folio });
            }
            catch (Exception)
            {
                return StatusCode(500, new { mensaje = "Ha ocurrido un error interno en el servidor." });
            }
        }

        [HttpGet("{folio}")]
        public async Task<ActionResult> ObtenerCita(string folio, [FromQuery] string captchaToken)
        {
            if (!await ValidarReCaptcha(captchaToken))
                return BadRequest(new { mensaje = "Por favor, complete la verificación de seguridad reCAPTCHA para continuar." });

            await AutoActualizarInasistenciasAsync();

            var cita = await _context.Citas
                .Include(c => c.IdCiudadanoNavigation)
                .Include(c => c.IdTramiteNavigation)
                .Include(c => c.IdSedeNavigation)
                .FirstOrDefaultAsync(c => c.IdCita == folio);

            if (cita == null) return NotFound(new { mensaje = "No se encontró ninguna cita registrada con este folio." });

            return Ok(new
            {
                folio = cita.IdCita,
                estatus = cita.Estatus,
                fechaLimiteResolucion = cita.FechaLimiteResolucionInhabil,
                fecha = cita.FechaHoraInicio.ToString("yyyy-MM-dd"),
                hora = cita.FechaHoraInicio.ToString("HH:mm"),
                idTramite = cita.IdTramite,
                tramite = cita.IdTramiteNavigation.NombreTramite,
                requisitos = cita.IdTramiteNavigation.Requisitos,
                costo = cita.IdTramiteNavigation.Costo,
                duracion = cita.IdTramiteNavigation.DuracionMinutos,
                cita.IdTramiteNavigation.FechaInicioPermitida,
                cita.IdTramiteNavigation.FechaFinPermitida,
                cita.IdTramiteNavigation.LimiteDiarioSede,
                idSede = cita.IdSede,
                sede = cita.IdSedeNavigation.Nombre,
                direccion = cita.IdSedeNavigation.Direccion,
                ciudadano = $"{cita.IdCiudadanoNavigation.Nombre} {cita.IdCiudadanoNavigation.PrimerApellido} {cita.IdCiudadanoNavigation.SegundoApellido}".Trim(),
                curp = cita.IdCiudadanoNavigation.Curp
            });
        }

        [HttpPut("{folio}/cancelar")]
        public async Task<ActionResult> CancelarCita(string folio)
        {
            var cita = await _context.Citas
                .Include(c => c.IdCiudadanoNavigation)
                .Include(c => c.IdTramiteNavigation)
                .Include(c => c.IdSedeNavigation)
                .FirstOrDefaultAsync(c => c.IdCita == folio);
            if (cita == null) return NotFound(new { mensaje = "Cita no encontrada." });
            bool esCierreInstitucional = cita.Estatus == "CANCELADA_INHABIL" && cita.FechaLimiteResolucionInhabil >= DateTime.UtcNow.AddHours(-6);
            if (cita.Estatus == "CANCELADA" || cita.Estatus == "ATENDIDA" || cita.Estatus == "NO_ASISTIO") return BadRequest(new { mensaje = "La cita ya no se puede cancelar." });

            DateTime horaMexico = DateTime.UtcNow.AddHours(-6);
            if (!esCierreInstitucional && cita.FechaHoraInicio < horaMexico) return BadRequest(new { mensaje = "No se puede cancelar una cita de una fecha que ya pasó." });
            if (!esCierreInstitucional && cita.FechaHoraInicio - horaMexico < TimeSpan.FromHours(2))
                return BadRequest(new { mensaje = "Solo se puede cancelar una cita con al menos 2 horas de anticipación." });

            cita.Estatus = "CANCELADA";
            cita.FechaLimiteResolucionInhabil = null;

            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return StatusCode(StatusCodes.Status409Conflict, new { mensaje = "Alerta de Concurrencia: Otro empleado acaba de modificar el estatus de esta cita." });
            }

            string nombreCompleto = $"{cita.IdCiudadanoNavigation.Nombre} {cita.IdCiudadanoNavigation.PrimerApellido} {cita.IdCiudadanoNavigation.SegundoApellido}".Trim();
            string identificadorParaCorreo = !string.IsNullOrWhiteSpace(nombreCompleto) ? nombreCompleto : $"CURP: {cita.IdCiudadanoNavigation.Curp}";
            if (!string.IsNullOrWhiteSpace((cita.CorreoCita ?? cita.IdCiudadanoNavigation.Correo))) await _emailService.EnviarCorreoCancelacionAsync(
                (cita.CorreoCita ?? cita.IdCiudadanoNavigation.Correo),
                identificadorParaCorreo,
                cita.IdCita,
                cita.FechaHoraInicio,
                cita.IdTramiteNavigation.NombreTramite,
                cita.IdSedeNavigation.Nombre);

            return Ok(new { mensaje = "Su cita ha sido cancelada con éxito. El espacio ha sido liberado." });
        }

        [HttpPut("{folio}/atencion-presencial")]
        public async Task<ActionResult> ElegirAtencionPresencial(string folio)
        {
            var cita = await _context.Citas.Include(c => c.IdSedeNavigation).FirstOrDefaultAsync(c => c.IdCita == folio);
            if (cita == null) return NotFound(new { mensaje = "Cita no encontrada." });
            DateTime ahoraMexico = DateTime.UtcNow.AddHours(-6);
            if (cita.Estatus != "CANCELADA_INHABIL" || cita.FechaLimiteResolucionInhabil <= ahoraMexico)
                return BadRequest(new { mensaje = "La opción de conservar el turno presencial ya no está disponible." });

            cita.Estatus = "PRESENCIAL_PENDIENTE";
            await _context.SaveChangesAsync();
            return Ok(new { mensaje = $"Su turno quedó protegido en {cita.IdSedeNavigation?.Nombre ?? "la sede original"}. Preséntese con su folio antes del {cita.FechaLimiteResolucionInhabil:dd/MM/yyyy}; tiene siete días hábiles." });
        }

        [HttpPut("{folio}/reagendar")]
        public async Task<ActionResult> ReagendarCita(string folio, [FromBody] ReagendarDTO dto)
        {
            var cita = await _context.Citas
                .Include(c => c.IdCiudadanoNavigation)
                .Include(c => c.IdTramiteNavigation)
                .Include(c => c.IdSedeNavigation)
                .FirstOrDefaultAsync(c => c.IdCita == folio);

            if (cita == null) return NotFound(new { mensaje = "Cita no encontrada." });

            string ipCliente = SeguridadValidacionHelper.NormalizarIp(HttpContext.Connection.RemoteIpAddress?.ToString());
            var bloqueoIp = await SeguridadValidacionHelper.ObtenerBloqueoActivoAsync(_context, ipCliente, cita.IdSede);
            if (bloqueoIp != null)
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    mensaje = $"Esta conexión tiene una restricción temporal para modificar citas hasta el {bloqueoIp.FechaExpiracion:dd/MM/yyyy HH:mm} hrs. Motivo: {bloqueoIp.Motivo}."
                });

            bool esCierreInstitucional = cita.Estatus == "CANCELADA_INHABIL" && cita.FechaLimiteResolucionInhabil > DateTime.UtcNow.AddHours(-6);
            if ((!esCierreInstitucional && cita.Estatus != "PROGRAMADA") || cita.Estatus == "ATENDIDA" || cita.Estatus == "NO_ASISTIO" || cita.Estatus == "CANCELADA" || cita.Estatus == "PRESENCIAL_PENDIENTE" || cita.Estatus == "REPROGRAMADA")
                return BadRequest(new { mensaje = "Esta cita no puede reagendarse con su estatus actual: " + cita.Estatus });

            DateTime horaMexicoActual = DateTime.UtcNow.AddHours(-6);
            if (dto.NuevaFechaHora <= horaMexicoActual)
                return BadRequest(new { mensaje = "La fecha y hora seleccionadas ya pasaron. Seleccione un horario futuro." });
            if (!esCierreInstitucional && cita.FechaHoraInicio <= horaMexicoActual)
                return BadRequest(new { mensaje = "No se puede reprogramar una cita cuya hora ya comenzó o pasó." });
            if (!esCierreInstitucional && cita.FechaHoraInicio - horaMexicoActual < TimeSpan.FromHours(2))
                return BadRequest(new { mensaje = "Solo se puede reprogramar una cita con al menos 2 horas de anticipación." });



            await using var transaction = await _context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            try
            {
                await _context.Entry(cita.IdTramiteNavigation).ReloadAsync();
                var nuevaFechaFin = dto.NuevaFechaHora.AddMinutes(cita.IdTramiteNavigation.DuracionMinutos > 0 ? cita.IdTramiteNavigation.DuracionMinutos : 30);
                if (!(await Disponibles(cita.IdSede, cita.IdTramite, dto.NuevaFechaHora.Date, folio)).Contains(dto.NuevaFechaHora))
                    return Conflict(new { mensaje = "El horario ya no está disponible." });
                bool solapada = await _context.Citas.AnyAsync(c =>
                    c.IdCita != folio &&
                    c.IdSede == cita.IdSede &&
                    c.IdTramite == cita.IdTramite &&
                    (c.Estatus == "PROGRAMADA" || c.Estatus == "CONFIRMADA" || c.Estatus == "REPROGRAMADA") &&
                    c.FechaHoraInicio < nuevaFechaFin &&
                    c.FechaHoraFin > dto.NuevaFechaHora);

                if (solapada)
                {
                    await transaction.RollbackAsync();
                    return BadRequest(new { mensaje = "Ese horario acaba de ser tomado por otro ciudadano. Por favor seleccione otro horario disponible." });
                }

                bool ciudadanoOcupadoEnNuevoHorario = await _context.Citas.AnyAsync(c =>
                    c.IdCita != folio &&
                    c.IdCiudadano == cita.IdCiudadano &&
                    (c.Estatus == "PROGRAMADA" || c.Estatus == "CONFIRMADA" || c.Estatus == "REPROGRAMADA" ||
                     c.Estatus == "CANCELADA_INHABIL" || c.Estatus == "PRESENCIAL_PENDIENTE") &&
                    c.FechaHoraInicio < nuevaFechaFin && c.FechaHoraFin > dto.NuevaFechaHora);

                if (ciudadanoOcupadoEnNuevoHorario)
                {
                    await transaction.RollbackAsync();
                    return Conflict(new { mensaje = "Ya tienes otra cita activa a esa hora. Elige un horario distinto." });
                }

                var telefonosParaComparar = ObtenerVariantesTelefono(cita.IdCiudadanoNavigation.Telefono);
                var inicioDiaNuevo = dto.NuevaFechaHora.Date;
                var finDiaNuevo = inicioDiaNuevo.AddDays(1);
                bool telefonoOcupadoEnNuevoHorario = await _context.Citas.AnyAsync(c =>
                    c.IdCita != folio &&
                    c.FechaHoraInicio >= inicioDiaNuevo && c.FechaHoraInicio < finDiaNuevo &&
                    c.FechaHoraInicio < nuevaFechaFin && c.FechaHoraFin > dto.NuevaFechaHora &&
                    (c.Estatus == "PROGRAMADA" || c.Estatus == "CONFIRMADA" || c.Estatus == "REPROGRAMADA" ||
                     c.Estatus == "CANCELADA_INHABIL" || c.Estatus == "PRESENCIAL_PENDIENTE") &&
                    c.IdCiudadanoNavigation.Telefono != null &&
                    telefonosParaComparar.Contains(c.IdCiudadanoNavigation.Telefono));

                if (telefonoOcupadoEnNuevoHorario)
                {
                    await transaction.RollbackAsync();
                    return Conflict(new { mensaje = "Este teléfono ya tiene una cita activa en ese día y horario, aunque sea para otro trámite o sede." });
                }

                string correoReagendarNorm = SeguridadValidacionHelper.NormalizarCorreo((cita.CorreoCita ?? cita.IdCiudadanoNavigation.Correo));
                if (!string.IsNullOrEmpty(correoReagendarNorm))
                {
                    var correosEnNuevoHorario = await _context.Citas
                        .Where(c =>
                            c.IdCita != folio &&
                            c.FechaHoraInicio >= inicioDiaNuevo && c.FechaHoraInicio < finDiaNuevo &&
                            c.FechaHoraInicio < nuevaFechaFin && c.FechaHoraFin > dto.NuevaFechaHora &&
                            SeguridadValidacionHelper.EstatusActivos.Contains(c.Estatus) &&
                            (c.CorreoCita ?? c.IdCiudadanoNavigation.Correo) != null)
                        .Select(c => (c.CorreoCita ?? c.IdCiudadanoNavigation.Correo)!)
                        .ToListAsync();

                    if (correosEnNuevoHorario.Any(m => SeguridadValidacionHelper.NormalizarCorreo(m) == correoReagendarNorm))
                    {
                        await transaction.RollbackAsync();
                        return Conflict(new { mensaje = "Este correo electrónico ya tiene una cita activa en ese día y horario, aunque sea para otro trámite o sede." });
                    }
                }

                cita.FechaHoraInicio = dto.NuevaFechaHora;
                cita.FechaHoraFin = nuevaFechaFin;
                cita.Estatus = "REPROGRAMADA";
                cita.FechaLimiteResolucionInhabil = null;

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                await transaction.RollbackAsync();
                return StatusCode(StatusCodes.Status409Conflict, new { mensaje = "Alerta de Concurrencia: Otro empleado modificó la cita." });
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }

            string nombreCompleto = $"{cita.IdCiudadanoNavigation.Nombre} {cita.IdCiudadanoNavigation.PrimerApellido} {cita.IdCiudadanoNavigation.SegundoApellido}".Trim();
            string identificadorParaCorreo = !string.IsNullOrWhiteSpace(nombreCompleto) ? nombreCompleto : $"CURP: {cita.IdCiudadanoNavigation.Curp}";

            if (!string.IsNullOrWhiteSpace((cita.CorreoCita ?? cita.IdCiudadanoNavigation.Correo))) await _emailService.EnviarCorreoConfirmacionAsync((cita.CorreoCita ?? cita.IdCiudadanoNavigation.Correo), identificadorParaCorreo, folio, dto.NuevaFechaHora, cita.IdTramiteNavigation.NombreTramite, cita.IdTramiteNavigation.Costo, cita.IdSedeNavigation.Nombre, cita.IdTramiteNavigation.Requisitos, true);

            return Ok(new { mensaje = "Cita reagendada con éxito." });
        }

        [HttpGet("PorSede/{idSede}")]
        [Authorize(Roles = "Super Administrador,Administrador,Ventanilla,Empleado Ventanilla,Informes,Informes-Agendador")]
        public async Task<ActionResult> ObtenerCitasPorSede(int idSede, string? estatus = null, DateTime? desde = null, DateTime? hasta = null, string? tramite = null, bool pendientes = false, [FromQuery] string? fecha = null, [FromQuery] string? busqueda = null, [FromQuery] int pagina = 1, [FromQuery] int registrosPorPagina = 50)
        {
            var userSedeClaim = User.FindFirst("SedeId")?.Value;
            var userRole = User.FindFirst(ClaimTypes.Role)?.Value;

            if (userRole != "Super Administrador" && userSedeClaim != idSede.ToString())
            {
                return StatusCode(403, new { mensaje = "Acceso denegado. No tienes permisos para consultar las citas de otra sede." });
            }

            var query = _context.Citas.Include(c => c.IdCiudadanoNavigation).Include(c => c.IdTramiteNavigation).AsQueryable();
            if (idSede > 0) query = query.Where(c => c.IdSede == idSede);

            foreach (var palabra in (busqueda ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                query = query.Where(c => c.IdCita.Contains(palabra) || c.IdCiudadanoNavigation.Curp.Contains(palabra) ||
                    EF.Functions.Collate((c.IdCiudadanoNavigation.Nombre ?? "") + " " +
                        (c.IdCiudadanoNavigation.PrimerApellido ?? "") + " " +
                        (c.IdCiudadanoNavigation.SegundoApellido ?? ""), "Latin1_General_CI_AI").Contains(palabra));
            }
            var ahora = DateTime.UtcNow.AddHours(-6);
            if (!string.IsNullOrEmpty(estatus)) query = query.Where(c => c.Estatus == estatus);
            if (!desde.HasValue && !hasta.HasValue && DateTime.TryParse(fecha, out var dia)) desde = hasta = dia.Date;
            if (desde > hasta) return BadRequest(new { mensaje = "El inicio debe ser anterior o igual al fin." });
            var fin = hasta?.Date.AddDays(1);
            if (desde.HasValue) query = query.Where(x => x.FechaHoraInicio >= desde.Value.Date || (pendientes && x.Estatus == "PRESENCIAL_PENDIENTE" && x.FechaLimiteResolucionInhabil > ahora));
            if (fin.HasValue) query = query.Where(x => x.FechaHoraInicio < fin.Value || (pendientes && x.Estatus == "PRESENCIAL_PENDIENTE" && x.FechaLimiteResolucionInhabil > ahora));

            var tramites = await query.Select(c => c.IdTramiteNavigation.NombreTramite).Distinct().OrderBy(t => t).ToListAsync();
            if (!string.IsNullOrWhiteSpace(tramite)) query = query.Where(c => c.IdTramiteNavigation.NombreTramite == tramite);
            bool isSuperAdmin = userRole == "Super Administrador";

            int totalRegistros = await query.CountAsync();
            int totalPaginas = (int)Math.Ceiling(totalRegistros / (double)registrosPorPagina);
            pagina = Math.Clamp(pagina, 1, Math.Max(1, totalPaginas));
            int registrosASaltar = (pagina - 1) * registrosPorPagina;

            var citas = await query
                .OrderBy(c => c.FechaHoraInicio).ThenBy(c => c.IdCita)
                .Skip(registrosASaltar)
                .Take(registrosPorPagina)
                .Select(c => new {
                    folio = c.IdCita,
                    ciudadano = $"{c.IdCiudadanoNavigation.Nombre} {c.IdCiudadanoNavigation.PrimerApellido} {c.IdCiudadanoNavigation.SegundoApellido}".Trim(),
                    curp = c.IdCiudadanoNavigation.Curp,
                    tramite = c.IdTramiteNavigation.NombreTramite,
                    sede = c.IdSedeNavigation.Nombre,
                    fechaStr = c.FechaHoraInicio.ToString("dd/MM/yyyy"),
                    hora = c.FechaHoraInicio.ToString("HH:mm"),
                  estatus = c.Estatus,
                    fechaLimiteResolucion = c.FechaLimiteResolucionInhabil,
                    ip = isSuperAdmin ? c.IpOrigen : null,
                    navegador = isSuperAdmin ? c.Navegador : null,
                    so = isSuperAdmin ? c.SistemaOperativo : null
                })
                .ToListAsync();

            return Ok(new
            {
                totalRegistros = totalRegistros,
                totalPaginas = totalPaginas,
                paginaActual = pagina,
                tramites, datos = citas
            });
        }

        [HttpPut("{folio}/actualizarEstatus")]
        [Authorize(Roles = "Super Administrador,Administrador,Ventanilla,Empleado Ventanilla,Informes,Informes-Agendador")]
        public async Task<ActionResult> ActualizarEstatus(string folio, [FromBody] CambioEstatusDTO dto)
        {
            var cita = await _context.Citas.FirstOrDefaultAsync(c => c.IdCita == folio);
            if (cita == null) return NotFound(new { mensaje = "Cita no encontrada." });

            var usernameClaim = User.FindFirst(ClaimTypes.Name)?.Value;
            var userSedeClaim = User.FindFirst("SedeId")?.Value;
            var userRole = User.FindFirst(ClaimTypes.Role)?.Value;

            if (string.IsNullOrEmpty(usernameClaim)) return Unauthorized(new { mensaje = "Token inválido." });
            if (userRole == "Dirección") return Forbid();
            if ((userRole == "Informes" || userRole == "Informes-Agendador") && !string.Equals(dto.NuevoEstatus, "CONFIRMADA", StringComparison.OrdinalIgnoreCase))
                return StatusCode(403, new { mensaje = "El rol Informes solo puede confirmar citas." });
            if (string.Equals(dto.NuevoEstatus, "CONFIRMADA", StringComparison.OrdinalIgnoreCase) && userRole != "Informes" && userRole != "Informes-Agendador")
                return StatusCode(403, new { mensaje = "Solo el personal de Informes puede confirmar la llegada del ciudadano." });
            if (userRole != "Super Administrador" && userSedeClaim != cita.IdSede.ToString()) return StatusCode(403, new { mensaje = "Acceso denegado. Esta cita pertenece a otra sede." });

            string nuevoEstatus = dto.NuevoEstatus?.Trim().ToUpperInvariant() ?? string.Empty;
            bool transicionValida = (cita.Estatus == "PROGRAMADA" || cita.Estatus == "REPROGRAMADA" || cita.Estatus == "PRESENCIAL_PENDIENTE") && nuevoEstatus == "CONFIRMADA"
                || cita.Estatus == "CONFIRMADA" && (nuevoEstatus == "ATENDIDA" || nuevoEstatus == "NO_ASISTIO");
            if (!transicionValida)
                return Conflict(new { mensaje = $"No se permite cambiar la cita de {cita.Estatus} a {dto.NuevoEstatus}." });
            if (cita.Estatus == "PRESENCIAL_PENDIENTE" && cita.FechaLimiteResolucionInhabil <= DateTime.UtcNow.AddHours(-6))
                return Conflict(new { mensaje = "Venció el plazo para presentarse presencialmente." });

            var usuarioReal = await _context.UsuariosInternos.FirstOrDefaultAsync(u => u.Username == usernameClaim);
            if (usuarioReal == null) return Unauthorized(new { mensaje = "Usuario no encontrado en el sistema." });

            int idUsuarioReal = usuarioReal.IdUsuario;
            string valorAnterior = cita.Estatus;
            cita.Estatus = nuevoEstatus;
            if (valorAnterior == "PRESENCIAL_PENDIENTE")
                cita.FechaLimiteResolucionInhabil = null;

            var bitacora = new BitacoraAuditorium
            {
                IdUsuarioInterno = idUsuarioReal,
                TablaAfectada = "Citas",
                AccionRealizada = "UPDATE",
                RegistroId = folio,
                ValorAnterior = $"Estatus: {valorAnterior}",
                ValorNuevo = $"Estatus: {nuevoEstatus}",
                FechaCambio = DateTime.Now
            };
            _context.BitacoraAuditoria.Add(bitacora);

            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return StatusCode(StatusCodes.Status409Conflict, new { mensaje = "Alerta de Concurrencia: Otro empleado acaba de modificar el estatus de esta cita." });
            }

            return Ok(new { mensaje = $"La cita se ha marcado como {nuevoEstatus} correctamente." });
        }

        private static string CompactarEspaciosNombre(string nombre)
        {
            var sinEspaciosInvisibles = nombre.Replace("\u200B", "").Replace("\uFEFF", "");
            return string.Join(" ", sinEspaciosInvisibles.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }

        private static bool NombreCoincide(Ciudadano ciudadano, string? nombreCapturado)
        {
            if (ciudadano == null || string.IsNullOrWhiteSpace(nombreCapturado)) return false;

            static string Normalizar(string valor)
            {
                string descompuesto = valor.Normalize(System.Text.NormalizationForm.FormD);
                var caracteres = descompuesto
                    .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
                    .ToArray();
                return CompactarEspaciosNombre(new string(caracteres).Normalize(System.Text.NormalizationForm.FormC)
                    .ToUpperInvariant());
            }

            string nombreRegistrado = $"{ciudadano.Nombre} {ciudadano.PrimerApellido} {ciudadano.SegundoApellido}";
            return Normalizar(nombreRegistrado) == Normalizar(nombreCapturado);
        }
        private async Task<bool> ValidarReCaptcha(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;

            var secret = _config["RecaptchaSettings:SecretKey"];
            if (string.IsNullOrWhiteSpace(secret))
            {
                Console.WriteLine("[reCAPTCHA] Falta configurar RecaptchaSettings:SecretKey.");
                return false;
            }

            var client = _httpClientFactory.CreateClient();
            var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["secret"] = secret,
                ["response"] = token
            });
            var response = await client.PostAsync("https://www.google.com/recaptcha/api/siteverify", content);
            var json = await response.Content.ReadAsStringAsync();
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            bool ok = doc.RootElement.TryGetProperty("success", out var prop) && prop.GetBoolean();
            if (!ok)
            {
                Console.WriteLine($"[reCAPTCHA] Google rechazó validación: {json}");
            }
            return ok;
        }
    }

    public class CambioEstatusDTO { public string NuevoEstatus { get; set; } public int IdUsuarioInterno { get; set; } }
    public class ReagendarDTO { public DateTime NuevaFechaHora { get; set; } }
    public class CitaDTO
    {
        public string Curp { get; set; }
        public string Nombre { get; set; }
        public bool Asistida { get; set; }
        public string? Correo { get; set; }
        public string Telefono { get; set; }
        public string MunicipioRegistro { get; set; }
        public string EstadoRegistro { get; set; }
        public int IdTramite { get; set; }
        public int IdSede { get; set; }
        public DateTime FechaHora { get; set; }
        public string Navegador { get; set; }
        public string SistemaOperativo { get; set; }
        public string CaptchaToken { get; set; }
    }
}

