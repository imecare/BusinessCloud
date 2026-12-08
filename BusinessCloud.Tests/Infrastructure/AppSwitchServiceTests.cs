using System.IdentityModel.Tokens.Jwt;
using BusinessCloud.Infrastructure.Common.Services;
using BusinessCloud.Infrastructure.Data;
using BusinessCloud.Domain.Common.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BusinessCloud.Tests.Infrastructure;

public class AppSwitchServiceTests
{
    private readonly DbContextOptions<IdentityDbContext> _options =
        new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase($"app-switch-{Guid.NewGuid():N}").Options;
    private readonly Mock<TimeProvider> _clock = new();
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = "app-switch-test-key-at-least-thirty-two-bytes-long",
            ["Jwt:Issuer"] = "BusinessCloud.Api",
            ["Jwt:Audience"] = "BusinessCloud.App",
            ["Jwt:ExpireMinutes"] = "120"
        }).Build();

    public AppSwitchServiceTests() => _clock.Setup(c => c.GetUtcNow()).Returns(_now);

    private AppSwitchService Service(IdentityDbContext db, IConfiguration? configuration = null)
    {
        var env = Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Production);
        var config = configuration ?? _configuration;
        return new(db, new JwtTokenService(config, db), config, env, _clock.Object,
            NullLogger<AppSwitchService>.Instance);
    }

    private async Task SeedAsync(IdentityDbContext db)
    {
        db.Tenants.Add(new Tenant { Id = "company", Name = "Empresa de prueba" });
        db.Users.Add(new ApplicationUser
        {
            Id = "admin", TenantId = "company", Role = SystemRoles.SuperAdmin,
            Email = "admin@example.test", FirstName = "Ana", LastName = "Perez", SecurityStamp = "stamp"
        });
        db.TenantModules.AddRange(
            new TenantModule { TenantId = "company", Module = "Payments", IsActive = true },
            new TenantModule { TenantId = "company", Module = "Catalogs", IsActive = true });
        db.TenantSubscriptions.Add(new TenantSubscription { TenantId = "company", PaidUntil = _now.UtcDateTime.AddDays(30) });
        await db.SaveChangesAsync();
    }

    private static string Code(string url) => new Uri(url).Fragment["#code=".Length..];

    [Theory]
    [InlineData("Catalogs", "https://catalogos.bcloud.com.mx/admin/auth/switch")]
    [InlineData("Payments", "https://payments.bcloud.com.mx/auth/switch")]
    public async Task Switch_PersistsAcrossContexts_PreservesIdentityAndExpiry_AndCannotBeReused(
        string target, string expectedCallback)
    {
        string code;
        var originalExpiry = _now.AddMinutes(5);
        await using (var issuer = new IdentityDbContext(_options))
        {
            await SeedAsync(issuer);
            var link = await Service(issuer).CreateAsync("admin", "company", target, originalExpiry, default);
            Assert.StartsWith(expectedCallback + "#code=", link.Url);
            Assert.Equal(_now.AddSeconds(60), link.ExpiresAt);
            code = Code(link.Url);
            var stored = await issuer.UserTokens.SingleAsync();
            Assert.DoesNotContain(code, stored.Name);
            Assert.DoesNotContain(code, stored.Value!);
        }

        await using (var receiver = new IdentityDbContext(_options))
        {
            var session = await Service(receiver).RedeemAsync(code, target, default);
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(session.Token);
            Assert.Equal("company", session.TenantId);
            Assert.Equal("admin", jwt.Claims.Single(c => c.Type == System.Security.Claims.ClaimTypes.NameIdentifier).Value);
            Assert.Equal("company", jwt.Claims.Single(c => c.Type == "tenant_id").Value);
            Assert.True(jwt.ValidTo <= originalExpiry.UtcDateTime);
            Assert.True(jwt.ValidTo > _now.UtcDateTime);
        }
        await using var replay = new IdentityDbContext(_options);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Service(replay).RedeemAsync(code, target, default));
    }

    [Fact]
    public async Task Switch_CodeCannotOutliveTheSourceSession()
    {
        await using var db = new IdentityDbContext(_options);
        await SeedAsync(db);
        var service = Service(db);
        var expiry = _now.AddSeconds(10);
        var link = await service.CreateAsync("admin", "company", "Catalogs", expiry, default);
        Assert.Equal(expiry, link.ExpiresAt);
        _clock.Setup(c => c.GetUtcNow()).Returns(expiry);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.RedeemAsync(Code(link.Url), "Catalogs", default));
    }

    [Fact]
    public async Task Switch_RejectsWrongTargetWithoutConsumingTheIntendedAccess()
    {
        await using var db = new IdentityDbContext(_options);
        await SeedAsync(db);
        var service = Service(db);
        var link = await service.CreateAsync("admin", "company", "Catalogs", _now.AddHours(1), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RedeemAsync(Code(link.Url), "Payments", default));
        Assert.Equal("company", (await service.RedeemAsync(Code(link.Url), "Catalogs", default)).TenantId);
    }

    [Fact]
    public async Task Switch_ExpiresAfterSixtySeconds_AndCleansExpiredTicketsOnNextIssue()
    {
        await using var db = new IdentityDbContext(_options);
        await SeedAsync(db);
        var service = Service(db);
        var link = await service.CreateAsync("admin", "company", "Catalogs", _now.AddHours(1), default);
        _clock.Setup(c => c.GetUtcNow()).Returns(_now.AddSeconds(60));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RedeemAsync(Code(link.Url), "Catalogs", default));
        var replacement = await service.CreateAsync("admin", "company", "Catalogs", _now.AddHours(1), default);
        Assert.Single(await db.UserTokens.ToListAsync());
        Assert.Equal("company", (await service.RedeemAsync(Code(replacement.Url), "Catalogs", default)).TenantId);
    }

    [Theory]
    [InlineData("module")]
    [InlineData("source-module")]
    [InlineData("subscription")]
    [InlineData("user")]
    [InlineData("tenant")]
    [InlineData("moved-user")]
    [InlineData("password")]
    [InlineData("role")]
    [InlineData("lockout")]
    public async Task Switch_RevalidatesAccessWhenRedeeming(string revoke)
    {
        await using var db = new IdentityDbContext(_options);
        await SeedAsync(db);
        var service = Service(db);
        var link = await service.CreateAsync("admin", "company", "Catalogs", _now.AddHours(1), default);
        var user = await db.Users.SingleAsync();
        switch (revoke)
        {
            case "module": (await db.TenantModules.SingleAsync(m => m.Module == "Catalogs")).IsActive = false; break;
            case "source-module": (await db.TenantModules.SingleAsync(m => m.Module == "Payments")).IsActive = false; break;
            case "subscription": (await db.TenantSubscriptions.SingleAsync()).IsManuallySuspended = true; break;
            case "user": user.IsActive = false; break;
            case "tenant": (await db.Tenants.SingleAsync()).IsActive = false; break;
            case "moved-user": user.TenantId = "other-company"; break;
            case "password": user.SecurityStamp = "new-stamp"; break;
            case "role": user.Role = SystemRoles.BazarUser; break;
            case "lockout": user.LockoutEnabled = true; user.LockoutEnd = _now.AddMinutes(15); break;
        }
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RedeemAsync(Code(link.Url), "Catalogs", default));
    }

    [Fact]
    public async Task Applications_AndIssuance_RequireBothModulesAndAnAdministrator()
    {
        await using var db = new IdentityDbContext(_options);
        await SeedAsync(db);
        var service = Service(db);
        Assert.Equal(2, (await service.GetApplicationsAsync("admin", "company", default)).Count);
        var module = await db.TenantModules.SingleAsync(m => m.Module == "Catalogs");
        module.IsActive = false;
        await db.SaveChangesAsync();
        Assert.Empty(await service.GetApplicationsAsync("admin", "company", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.CreateAsync("admin", "company", "Catalogs", _now.AddHours(1), default));
        module.IsActive = true;
        (await db.Users.SingleAsync()).Role = SystemRoles.Commissionist;
        await db.SaveChangesAsync();
        Assert.Empty(await service.GetApplicationsAsync("admin", "company", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.CreateAsync("admin", "company", "Catalogs", _now.AddHours(1), default));
    }

    [Fact]
    public async Task Switch_RejectsExpiredSourceSessionAndWrongCompany()
    {
        await using var db = new IdentityDbContext(_options);
        await SeedAsync(db);
        var service = Service(db);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.CreateAsync("admin", "company", "Catalogs", _now, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.CreateAsync("admin", "other-company", "Catalogs", _now.AddHours(1), default));
        Assert.Empty(await db.UserTokens.ToListAsync());
    }

    [Fact]
    public async Task Switch_RejectsUntrustedRedirectSchemesAndUnknownApplications()
    {
        await using var db = new IdentityDbContext(_options);
        await SeedAsync(db);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AppSwitch:CatalogsUrl"] = "http://untrusted.example.test"
        }).Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service(db, config).CreateAsync("admin", "company", "Catalogs", _now.AddHours(1), default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Service(db).CreateAsync("admin", "company", "Unknown", _now.AddHours(1), default));
    }

    [Fact]
    public async Task Switch_ConcurrentRedemption_OnlyOneRequestSucceeds()
    {
        var barrier = new RedemptionBarrier();
        var options = new DbContextOptionsBuilder<IdentityDbContext>(_options).AddInterceptors(barrier).Options;
        string code;
        await using (var db = new IdentityDbContext(options))
        {
            await SeedAsync(db);
            code = Code((await Service(db).CreateAsync("admin", "company", "Catalogs", _now.AddHours(1), default)).Url);
        }

        async Task<bool> Redeem()
        {
            await using var db = new IdentityDbContext(options);
            try
            {
                await Service(db).RedeemAsync(code, "Catalogs", default);
                return true;
            }
            catch (UnauthorizedAccessException) { return false; }
        }
        var results = await Task.WhenAll(Redeem(), Redeem()).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(results, success => success);
    }

    private sealed class RedemptionBarrier : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries()
                .Any(e => e.Entity is Microsoft.AspNetCore.Identity.IdentityUserToken<string> && e.State == EntityState.Deleted))
            {
                if (Interlocked.Increment(ref _requests) == 2) _ready.TrySetResult();
                await _ready.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            return result;
        }
    }
}
