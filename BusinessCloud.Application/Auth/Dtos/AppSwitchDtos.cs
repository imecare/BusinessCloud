using System.ComponentModel.DataAnnotations;

namespace BusinessCloud.Application.Auth.Dtos;

/// <summary>Aplicacion disponible para la empresa y el usuario actuales.</summary>
public sealed record AppSwitchApplicationResponse(string Module);

/// <summary>Solicitud de acceso a otra aplicacion de la misma empresa.</summary>
public sealed record CreateAppSwitchRequest
{
    [Required]
    [RegularExpression("^(Payments|Catalogs)$")]
    public required string TargetModule { get; init; }
}

/// <summary>Direccion de acceso con un codigo temporal, nunca con el JWT.</summary>
public sealed record AppSwitchLinkResponse(string Url, DateTimeOffset ExpiresAt);

/// <summary>Canje de un codigo de un solo uso en la aplicacion de destino.</summary>
public sealed record RedeemAppSwitchRequest
{
    [Required, StringLength(100, MinimumLength = 40)]
    public required string Code { get; init; }

    [Required]
    [RegularExpression("^(Payments|Catalogs)$")]
    public required string TargetModule { get; init; }
}

/// <summary>Sesion de la misma identidad y empresa en la aplicacion de destino.</summary>
public sealed record AppSwitchSessionResponse(
    string Token, string? Email, string FirstName, string LastName, string TenantId, string Role);
