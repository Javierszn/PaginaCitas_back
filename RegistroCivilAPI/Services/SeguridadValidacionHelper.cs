using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using RegistroCivilAPI.Models;

namespace RegistroCivilAPI.Services;

public static class SeguridadValidacionHelper
{
    public static readonly string[] EstatusActivos =
    {
        "PROGRAMADA",
        "CONFIRMADA",
        "REPROGRAMADA",
        "CANCELADA_INHABIL",
        "PRESENCIAL_PENDIENTE"
    };

    public static DateTime AhoraMexico() => DateTime.UtcNow.AddHours(-6);

    public static string NormalizarIp(string? rawIp)
    {
        var texto = (rawIp ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(texto)) return "Desconocida";

        if (IPAddress.TryParse(texto, out var parsed))
        {
            if (parsed.IsIPv4MappedToIPv6)
                return parsed.MapToIPv4().ToString();
            return parsed.ToString();
        }

        return texto.Length > 50 ? texto.Substring(0, 50) : texto;
    }

    public static string NormalizarCorreo(string? correo)
    {
        var limpio = (correo ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(limpio)) return string.Empty;

        int arroba = limpio.IndexOf('@');
        if (arroba <= 0 || arroba == limpio.Length - 1) return limpio;

        string local = limpio.Substring(0, arroba);
        string dominio = limpio.Substring(arroba + 1);

        // Ignorar subdirecciones tipo usuario+etiqueta@dominio
        int mas = local.IndexOf('+');
        if (mas > 0)
            local = local.Substring(0, mas);

        // En Gmail/Googlemail los puntos en la parte local no cambian el buzón
        if (dominio == "gmail.com" || dominio == "googlemail.com")
            local = local.Replace(".", string.Empty);

        return $"{local}@{dominio}";
    }

    private static volatile bool _ipsTableVerified;

    public static async Task EnsureIpsTableAsync(RegistroCivilCitasContext context, CancellationToken cancellationToken = default)
    {
        if (_ipsTableVerified) return;

        const string sql = @"
IF OBJECT_ID(N'dbo.Ips_Bloqueadas', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Ips_Bloqueadas (
        id_bloqueo INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        ip_origen VARCHAR(50) NOT NULL,
        id_sede INT NULL,
        motivo VARCHAR(255) NOT NULL,
        bloqueado_por VARCHAR(50) NOT NULL,
        fecha_bloqueo DATETIME NOT NULL,
        fecha_expiracion DATETIME NOT NULL,
        activo BIT NOT NULL CONSTRAINT DF_Ips_Bloqueadas_Activo DEFAULT (1),
        fecha_desbloqueo DATETIME NULL,
        desbloqueado_por VARCHAR(50) NULL,
        CONSTRAINT FK_Ips_Bloqueadas_Sedes FOREIGN KEY (id_sede) REFERENCES dbo.Sedes(id_sede)
    );
    CREATE INDEX IX_Ips_Bloqueadas_Ip_Activo ON dbo.Ips_Bloqueadas (ip_origen, activo, fecha_expiracion);
END";
        await context.Database.ExecuteSqlRawAsync(sql, cancellationToken);
        _ipsTableVerified = true;
    }

    public static async Task ExpirarBloqueosIpAsync(RegistroCivilCitasContext context, CancellationToken cancellationToken = default)
    {
        DateTime ahora = AhoraMexico();
        await context.Database.ExecuteSqlRawAsync(
            "UPDATE Ips_Bloqueadas SET activo = 0, fecha_desbloqueo = {0}, desbloqueado_por = 'SISTEMA (AUTO 24H)' WHERE activo = 1 AND fecha_expiracion <= {0}",
            new object[] { ahora },
            cancellationToken);
    }

    public static async Task<IpBloqueada?> ObtenerBloqueoActivoAsync(RegistroCivilCitasContext context, string ipNormalizada, int idSede, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ipNormalizada) || ipNormalizada == "Desconocida")
            return null;

        DateTime ahora = AhoraMexico();
        return await context.IpsBloqueadas
            .AsNoTracking()
            .Where(b => b.Activo
                && b.FechaExpiracion > ahora
                && b.IpOrigen == ipNormalizada
                && (b.IdSede == null || b.IdSede == idSede))
            .OrderByDescending(b => b.FechaExpiracion)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
