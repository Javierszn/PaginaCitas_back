using System;

namespace RegistroCivilAPI.Models;

public partial class IpBloqueada
{
    public int IdBloqueo { get; set; }
    public string IpOrigen { get; set; } = null!;
    public int? IdSede { get; set; }
    public string Motivo { get; set; } = null!;
    public string BloqueadoPor { get; set; } = null!;
    public DateTime FechaBloqueo { get; set; }
    public DateTime FechaExpiracion { get; set; }
    public bool Activo { get; set; }
    public DateTime? FechaDesbloqueo { get; set; }
    public string? DesbloqueadoPor { get; set; }

    public virtual Sede? IdSedeNavigation { get; set; }
}
