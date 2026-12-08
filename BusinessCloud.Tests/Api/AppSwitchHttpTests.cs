using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using BusinessCloud.Api.Controllers.Shared;
using BusinessCloud.Application.Auth.Dtos;
using BusinessCloud.Application.Auth.Interfaces;
using BusinessCloud.Application.Common.Interfaces;
using BusinessCloud.Domain.Common.Entities;
using BusinessCloud.Infrastructure.Common.Services;
using BusinessCloud.Infrastructure.Data;
using BusinessCloud.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace BusinessCloud.Tests.Api;

public class AppSwitchHttpTests
{
    [Fact]
    public async Task HttpEndpoints_EnforceAuthentication_ValidateInput_AndExchangeBothWays()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = "app-switch-http-test-key-at-least-thirty-two-bytes",
            ["Jwt:Issuer"] = "BusinessCloud.Api",
            ["Jwt:Audience"] = "BusinessCloud.App",
            ["Jwt:ExpireMinutes"] = "120"
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddDbContext<IdentityDbContext>(o => o.UseInMemoryDatabase($"http-switch-{_databaseId}"));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
        builder.Services.AddScoped<JwtTokenService>();
        builder.Services.AddScoped<IAppSwitchService, AppSwitchService>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddRateLimiter(o => o.AddFixedWindowLimiter("auth", limiter =>
        {
            limiter.PermitLimit = 100;
            limiter.Window = TimeSpan.FromMinutes(1);
        }));
        var mvc = builder.Services.AddControllers();
        mvc.PartManager.ApplicationParts.Clear();
        mvc.PartManager.ApplicationParts.Add(new AppSwitchPart());
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen();

        await using var app = builder.Build();
        app.UseSwagger();
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            db.Tenants.Add(new Tenant { Id = "http-company", Name = "HTTP test" });
            db.Users.Add(new ApplicationUser
            {
                Id = "http-admin", TenantId = "http-company", Role = SystemRoles.SuperAdmin,
                Email = "http@example.test", FirstName = "HTTP", LastName = "Admin"
            });
            db.TenantModules.AddRange(
                new TenantModule { TenantId = "http-company", Module = "Payments", IsActive = true },
                new TenantModule { TenantId = "http-company", Module = "Catalogs", IsActive = true });
            await db.SaveChangesAsync();
        }
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/Auth/app-switch/apps")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "app-switch-http-test");
        var apps = await client.GetFromJsonAsync<AppSwitchApplicationResponse[]>("/api/Auth/app-switch/apps");
        Assert.Equal(2, apps!.Length);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/Auth/app-switch",
            new { targetModule = "https://example.test" })).StatusCode);

        foreach (var target in new[] { "Payments", "Catalogs" })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "app-switch-http-test");
            var created = await client.PostAsJsonAsync("/api/Auth/app-switch", new { targetModule = target });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            Assert.True(created.Headers.CacheControl!.NoStore);
            var link = (await created.Content.ReadFromJsonAsync<AppSwitchLinkResponse>())!;
            var code = new Uri(link.Url).Fragment["#code=".Length..];
            client.DefaultRequestHeaders.Authorization = null;
            var redeemed = await client.PostAsJsonAsync("/api/Auth/app-switch/redeem", new { code, targetModule = target });
            Assert.Equal(HttpStatusCode.OK, redeemed.StatusCode);
            var session = await redeemed.Content.ReadFromJsonAsync<AppSwitchSessionResponse>();
            Assert.Equal("http-company", session!.TenantId);
            Assert.False(string.IsNullOrEmpty(session.Token));
            var replay = await client.PostAsJsonAsync("/api/Auth/app-switch/redeem", new { code, targetModule = target });
            Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode);
            Assert.Equal("application/problem+json", replay.Content.Headers.ContentType!.MediaType);
            using var problem = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
            Assert.Contains("ya fue utilizado", problem.RootElement.GetProperty("detail").GetString());
        }

        using var swagger = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        Assert.True(swagger.RootElement.GetProperty("paths").TryGetProperty("/api/Auth/app-switch/redeem", out _));
        await app.StopAsync();
    }

    private readonly string _databaseId = Guid.NewGuid().ToString("N");

    private sealed class AppSwitchPart : ApplicationPart, IApplicationPartTypeProvider
    {
        public override string Name => nameof(AppSwitchController);
        public IEnumerable<TypeInfo> Types => [typeof(AppSwitchController).GetTypeInfo()];
    }

    private sealed class TestAuthentication(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers.Authorization != "Bearer app-switch-http-test")
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, "http-admin"),
                new Claim("tenant_id", "http-company"),
                new Claim("exp", DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
