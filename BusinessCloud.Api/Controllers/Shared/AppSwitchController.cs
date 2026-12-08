using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using BusinessCloud.Application.Auth.Dtos;
using BusinessCloud.Application.Auth.Interfaces;
using BusinessCloud.Application.Common.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace BusinessCloud.Api.Controllers.Shared;

[ApiController]
[Authorize]
[Route("api/Auth/app-switch")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AppSwitchController(
    IAppSwitchService service, ICurrentUserService currentUser, ILogger<AppSwitchController> logger) : ControllerBase
{
    /// <summary>Consulta las aplicaciones disponibles para el administrador de la empresa.</summary>
    [HttpGet("apps")]
    [ProducesResponseType<IReadOnlyList<AppSwitchApplicationResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<AppSwitchApplicationResponse>>> Applications(CancellationToken ct)
        => await WithAccessAsync(() => service.GetApplicationsAsync(UserId(), currentUser.GetRequiredTenantId(), ct));

    /// <summary>Genera un acceso temporal de un solo uso a otra aplicacion.</summary>
    [HttpPost]
    [EnableRateLimiting("auth")]
    [ProducesResponseType<AppSwitchLinkResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<AppSwitchLinkResponse>> Create(CreateAppSwitchRequest request, CancellationToken ct)
    {
        var exp = User.FindFirst(JwtRegisteredClaimNames.Exp)?.Value;
        if (!long.TryParse(exp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds <= 0 || seconds > 253402300799)
            return Problem(statusCode: StatusCodes.Status401Unauthorized, detail: "La sesion no tiene una expiracion valida.");
        return await WithAccessAsync(() => service.CreateAsync(UserId(), currentUser.GetRequiredTenantId(),
            request.TargetModule, DateTimeOffset.FromUnixTimeSeconds(seconds), ct));
    }

    /// <summary>Canjea un codigo una sola vez; comprueba nuevamente empresa, cuenta y modulos.</summary>
    [AllowAnonymous]
    [HttpPost("redeem")]
    [EnableRateLimiting("auth")]
    [ProducesResponseType<AppSwitchSessionResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<AppSwitchSessionResponse>> Redeem(RedeemAppSwitchRequest request, CancellationToken ct)
        => await WithAccessAsync(() => service.RedeemAsync(request.Code, request.TargetModule, ct));

    private string UserId() => currentUser.UserId
        ?? throw new UnauthorizedAccessException("La sesion no contiene un usuario valido.");

    private async Task<ActionResult<T>> WithAccessAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return Ok(await action());
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning("Acceso entre aplicaciones denegado: {Reason}", ex.Message);
            return Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message);
        }
    }
}
