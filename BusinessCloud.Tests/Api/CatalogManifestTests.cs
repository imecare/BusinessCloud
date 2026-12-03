using System.Text.Json;
using BusinessCloud.Api.Controllers.Catalogs;
using BusinessCloud.Application.Catalogs.Dtos;
using BusinessCloud.Application.Catalogs.Queries.Public;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace BusinessCloud.Tests.Api;

public class CatalogManifestTests
{
    [Theory]
    [InlineData("tienda-uno", "https://catalogos.example.test", "https://catalogos.example.test/c/tienda-uno/")]
    [InlineData("tienda-dos", "http://localhost:5175/", "http://localhost:5175/c/tienda-dos/")]
    public async Task Manifiesto_usa_identidad_empresa_y_origen_frontend_sin_auth(
        string slug, string origin, string home)
    {
        var sender = new Mock<ISender>(MockBehavior.Strict);
        using var cts = new CancellationTokenSource();
        var store = new PublicStoreDto("Nombre de la tienda", slug, null, "#125498", null, null, "MXN", "",
            [], new PublicPromoPanelDto(false, []));
        sender.Setup(s => s.Send(It.Is<GetPublicStoreQuery>(q => q.Slug == slug), cts.Token)).ReturnsAsync(store);

        var result = Assert.IsType<JsonResult>(
            await new CatPublicController(sender.Object).GetManifest(slug, origin, cts.Token));
        Assert.Equal("application/manifest+json", result.ContentType);
        var json = JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(home, json.GetProperty("id").GetString());
        Assert.Equal(home, json.GetProperty("start_url").GetString());
        Assert.Equal(home, json.GetProperty("scope").GetString());
        Assert.Equal($"Catálogo {store.PublicName}", json.GetProperty("name").GetString());
        Assert.Equal($"Catálogo {store.PublicName}", json.GetProperty("short_name").GetString());
        Assert.Equal(store.PrimaryColor, json.GetProperty("theme_color").GetString());
        Assert.Equal("standalone", json.GetProperty("display").GetString());
        foreach (var icon in json.GetProperty("icons").EnumerateArray())
            Assert.StartsWith(new Uri(origin).GetLeftPart(UriPartial.Authority), icon.GetProperty("src").GetString());
        sender.VerifyAll();
    }

    [Theory]
    [InlineData("http://ejemplo.com")]
    [InlineData("https://ejemplo.com/c/otra-tienda")]
    [InlineData("https://usuario:clave@ejemplo.com")]
    [InlineData("https://ejemplo.com?x=1")]
    [InlineData("https://ejemplo.com#fragmento")]
    [InlineData("file:///C:/")]
    [InlineData("no-es-un-origen")]
    public async Task Origen_invalido_devuelve_error_sin_consultar_catalogos(string origin)
    {
        var sender = new Mock<ISender>(MockBehavior.Strict);
        var result = Assert.IsType<ObjectResult>(
            await new CatPublicController(sender.Object).GetManifest("tienda", origin, default));
        Assert.Equal(400, result.StatusCode);
        Assert.IsType<ProblemDetails>(result.Value);
        sender.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Catalogo_no_disponible_conserva_el_error_del_resolvedor_publico()
    {
        var sender = new Mock<ISender>(MockBehavior.Strict);
        sender.Setup(s => s.Send(It.IsAny<GetPublicStoreQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException("Catálogo no disponible."));

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            new CatPublicController(sender.Object).GetManifest("inexistente", "https://catalogos.example.test", default));
    }
}
