using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessCloud.Application.Auth.Dtos;
using BusinessCloud.Application.Auth.Interfaces;
using BusinessCloud.Domain.Common.Entities;
using BusinessCloud.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BusinessCloud.Infrastructure.Common.Services;

public sealed class AppSwitchService(
    IdentityDbContext db,
    JwtTokenService jwt,
    IConfiguration configuration,
    IHostEnvironment environment,
    TimeProvider clock,
    ILogger<AppSwitchService> logger) : IAppSwitchService
{
    private const string Provider = "BusinessCloud.AppSwitch";
    private const string InvalidCode = "El enlace de acceso ya fue utilizado, vencio o no es valido. Vuelve a abrirlo desde la aplicacion de origen.";

    private sealed record Grant(
        string TenantId, string? SecurityStamp, string TargetModule,
        DateTimeOffset ExpiresAt, DateTimeOffset SessionExpiresAt);

    public async Task<IReadOnlyList<AppSwitchApplicationResponse>> GetApplicationsAsync(
        string userId, string tenantId, CancellationToken cancellationToken)
    {
        var user = await GetUserAsync(userId, tenantId, cancellationToken);
        return await CanSwitchAsync(user, cancellationToken)
            ? [new(SystemModules.Payments), new(SystemModules.Catalogs)]
            : [];
    }

    public async Task<AppSwitchLinkResponse> CreateAsync(
        string userId, string tenantId, string targetModule, DateTimeOffset sessionExpiresAt,
        CancellationToken cancellationToken)
    {
        var destination = Destination(targetModule);
        var user = await GetUserAsync(userId, tenantId, cancellationToken);
        await RequireAccessAsync(user, cancellationToken);
        var now = clock.GetUtcNow();
        if (sessionExpiresAt <= now)
            throw new UnauthorizedAccessException("La sesion de origen vencio. Inicia sesion nuevamente.");

        var expiresAt = now.AddSeconds(60);
        if (sessionExpiresAt < expiresAt) expiresAt = sessionExpiresAt;
        var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var grant = new Grant(user.TenantId, user.SecurityStamp, targetModule, expiresAt, sessionExpiresAt);

        // Identity ya proporciona almacenamiento persistente con clave unica, sin migraciones.
        await CleanupAsync(user.Id, now, cancellationToken);
        db.UserTokens.Add(new IdentityUserToken<string>
        {
            UserId = user.Id,
            LoginProvider = Provider,
            Name = Hash(code),
            Value = JsonSerializer.Serialize(grant)
        });
        await db.SaveChangesAsync(cancellationToken);

        return new($"{destination}#code={code}", expiresAt);
    }

    public async Task<AppSwitchSessionResponse> RedeemAsync(
        string code, string targetModule, CancellationToken cancellationToken)
    {
        _ = Destination(targetModule);
        if (string.IsNullOrWhiteSpace(code) || code.Length != 43)
            throw new UnauthorizedAccessException(InvalidCode);

        var hash = Hash(code);
        var ticket = await db.UserTokens
            .SingleOrDefaultAsync(t => t.LoginProvider == Provider && t.Name == hash, cancellationToken);
        if (ticket?.Value is null)
            throw new UnauthorizedAccessException(InvalidCode);

        var grant = JsonSerializer.Deserialize<Grant>(ticket.Value)
            ?? throw new InvalidOperationException("No se pudo leer el acceso entre aplicaciones.");
        var now = clock.GetUtcNow();
        if (grant.TargetModule != targetModule || grant.ExpiresAt <= now || grant.SessionExpiresAt <= now)
            throw new UnauthorizedAccessException(InvalidCode);

        // EF comprueba la fila eliminada: dos instancias no pueden canjear el mismo codigo.
        db.UserTokens.Remove(ticket);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning("Intento de reutilizar un acceso entre aplicaciones");
            throw new UnauthorizedAccessException(InvalidCode);
        }

        var user = await GetUserAsync(ticket.UserId, grant.TenantId, cancellationToken);
        await RequireAccessAsync(user, cancellationToken);
        if (user.SecurityStamp != grant.SecurityStamp)
            throw new UnauthorizedAccessException(InvalidCode);

        var token = await jwt.GenerateTokenAsync(user,
            expiresAtUtc: grant.SessionExpiresAt.UtcDateTime, cancellationToken: cancellationToken);
        return new(token, user.Email, user.FirstName, user.LastName, user.TenantId, user.Role);
    }

    private async Task<ApplicationUser> GetUserAsync(string userId, string tenantId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || user.TenantId != tenantId || !user.IsActive
            || (user.LockoutEnabled && user.LockoutEnd > clock.GetUtcNow()))
            throw new UnauthorizedAccessException("La cuenta ya no tiene acceso. Inicia sesion nuevamente.");
        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId && t.IsActive, ct))
            throw new UnauthorizedAccessException("La empresa no esta activa.");
        return user;
    }

    private async Task<bool> CanSwitchAsync(ApplicationUser user, CancellationToken ct)
    {
        // El enlace entra a la administracion del catalogo, no a su tienda publica.
        if (user.Role != SystemRoles.SuperAdmin || user.MustChangePassword)
            return false;
        var modules = await db.TenantModules.AsNoTracking()
            .Where(m => m.TenantId == user.TenantId && m.IsActive)
            .Select(m => m.Module).ToListAsync(ct);
        if (!modules.Contains(SystemModules.Payments) || !modules.Contains(SystemModules.Catalogs))
            return false;
        var subscription = await db.TenantSubscriptions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.TenantId == user.TenantId, ct);
        return subscription is null || subscription.AllowsAccess(clock.GetUtcNow().UtcDateTime);
    }

    private async Task RequireAccessAsync(ApplicationUser user, CancellationToken ct)
    {
        if (!await CanSwitchAsync(user, ct))
            throw new UnauthorizedAccessException(
                "Se requiere una cuenta administradora con acceso vigente a Payments y Catalogs. Revisa los modulos, la suscripcion y si debes cambiar tu contrasena.");
    }

    private string Destination(string module)
    {
        var fallback = module switch
        {
            SystemModules.Payments => environment.IsDevelopment()
                ? "http://localhost:5173" : "https://payments.bcloud.com.mx",
            SystemModules.Catalogs => environment.IsDevelopment()
                ? "http://localhost:5175" : "https://catalogos.bcloud.com.mx",
            _ => throw new ArgumentException("Aplicacion de destino no valida.")
        };
        var configured = configuration[$"AppSwitch:{module}Url"] ?? fallback;
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException($"AppSwitch:{module}Url debe ser una URL HTTPS (HTTP solo en localhost), sin credenciales, consulta ni fragmento.");
        var path = module == SystemModules.Catalogs ? "/admin/auth/switch" : "/auth/switch";
        return uri.AbsoluteUri.TrimEnd('/') + path;
    }

    private async Task CleanupAsync(string userId, DateTimeOffset now, CancellationToken ct)
    {
        var tickets = await db.UserTokens
            .Where(t => t.UserId == userId && t.LoginProvider == Provider).ToListAsync(ct);
        var expired = tickets.Where(t => t.Value is not null
            && JsonSerializer.Deserialize<Grant>(t.Value) is { } grant && grant.ExpiresAt <= now).ToList();
        if (expired.Count == 0) return;
        db.UserTokens.RemoveRange(expired);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Otra instancia pudo limpiar los mismos accesos vencidos.
            foreach (var ticket in expired) db.Entry(ticket).State = EntityState.Detached;
            logger.LogWarning("Otra solicitud ya limpio accesos vencidos entre aplicaciones");
        }
    }

    private static string Hash(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
}
