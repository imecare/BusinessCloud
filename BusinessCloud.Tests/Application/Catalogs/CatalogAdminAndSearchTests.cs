using System.Globalization;
using System.Text.Json;
using BusinessCloud.Application.Catalogs.Commands.Categories;
using BusinessCloud.Application.Catalogs.Commands.Products;
using BusinessCloud.Application.Catalogs.Commands.Public;
using BusinessCloud.Application.Catalogs.Commands.Settings;
using BusinessCloud.Application.Catalogs.Common;
using BusinessCloud.Application.Catalogs.Dtos;
using BusinessCloud.Application.Catalogs.Queries.Admin;
using BusinessCloud.Application.Catalogs.Queries.Public;
using BusinessCloud.Application.Common.Interfaces;
using BusinessCloud.Domain.Catalogs.Entities;
using BusinessCloud.Domain.Common.Entities;
using BusinessCloud.Infrastructure.Data;
using BusinessCloud.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace BusinessCloud.Tests.Application.Catalogs;

public class CatalogAdminAndSearchTests
{
    private const string Tenant = CatalogsContextFactory.TenantId;

    private static async Task<IdentityDbContext> SeedIdentityAsync(params (string id, string name)[] tenants)
    {
        var identity = IdentityContextFactory.Create();
        foreach (var (id, name) in tenants)
        {
            identity.Tenants.Add(new Tenant { Id = id, Name = name, IsActive = true });
            identity.TenantModules.Add(new TenantModule { TenantId = id, Module = SystemModules.Catalogs, IsActive = true });
        }
        await identity.SaveChangesAsync();
        return identity;
    }

    private static ProductInput Product(string name, int? categoryId = null, string status = "Active", int stock = 3,
        decimal? discountPrice = null, decimal price = 50m) => new()
    {
        Name = name,
        Description = $"Descripción de {name}",
        CategoryId = categoryId,
        Price = price,
        DiscountPrice = discountPrice,
        Status = status,
        Variants = [new VariantInput { Size = "M", Stock = stock }],
    };

    [Fact]
    public async Task Categorias_adicionales_se_guardan_sin_duplicar_asignaciones_y_filtran_antes_de_paginar()
    {
        using var db = CatalogsContextFactory.Create();
        var main = new CatCategory { TenantId = Tenant, Name = "Ropa" };
        var extra = new CatCategory { TenantId = Tenant, Name = "Ofertas" };
        db.Categories.AddRange(main, extra);
        await db.SaveChangesAsync();
        var input = Product("Blusa", main.Id);
        input.AdditionalCategoryIds = [extra.Id, extra.Id, main.Id];
        var saved = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new CreateProductCommand(input), default);
        Assert.Equal(new[] { extra.Id }, saved.AdditionalCategoryIds);
        var variantId = saved.Variants.Single().Id;
        db.Products.Add(new CatProduct { TenantId = Tenant, Name = "Sin coincidencia", Price = 100m });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var detail = await new GetProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new GetProductQuery(saved.Id), default);
        var list = await new GetProductsHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new GetProductsQuery(null, extra.Id, null, null, 1, 1, FeaturedFirst: true), default);
        var next = await new GetProductsHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new GetProductsQuery(null, extra.Id, null, null, 2, 1), default);
        var categories = await new GetCategoriesHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new GetCategoriesQuery(), default);

        Assert.Equal(new[] { extra.Id }, detail.AdditionalCategoryIds);
        Assert.Equal(variantId, Assert.Single(detail.Variants).Id);
        Assert.Equal(3, Assert.Single(detail.Variants).Stock);
        Assert.Equal(1, list.Total);
        Assert.Equal(saved.Id, Assert.Single(list.Items).Id);
        Assert.Equal(new[] { extra.Id }, list.Items[0].AdditionalCategoryIds);
        Assert.Empty(next.Items);
        Assert.All(categories, c => Assert.Equal(1, c.ProductCount));
        Assert.Single(await db.ProductCategories.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Editar_conserva_adicionales_omitidas_y_permite_quitarlas_explicitamente(bool remove)
    {
        using var db = CatalogsContextFactory.Create();
        var main = new CatCategory { TenantId = Tenant, Name = "Ropa" };
        var extra = new CatCategory { TenantId = Tenant, Name = "Ofertas" };
        db.Categories.AddRange(main, extra);
        await db.SaveChangesAsync();
        var input = Product("Blusa", main.Id);
        input.AdditionalCategoryIds = [extra.Id];
        var saved = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new CreateProductCommand(input), default);
        db.ChangeTracker.Clear();
        var edit = Product("Blusa editada", main.Id);
        edit.Variants[0].Id = saved.Variants[0].Id;
        edit.AdditionalCategoryIds = remove ? [] : null;

        await new UpdateProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new UpdateProductCommand(saved.Id, edit), default);
        db.ChangeTracker.Clear();
        var detail = await new GetProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new GetProductQuery(saved.Id), default);

        Assert.Equal(remove ? Array.Empty<int>() : new[] { extra.Id }, detail.AdditionalCategoryIds);
        Assert.Equal(saved.Variants, detail.Variants);
        Assert.Equal(saved.Price, detail.Price);
        Assert.Equal(main.Id, detail.CategoryId);
        Assert.Equal(remove ? 0 : 1, await db.ProductCategories.CountAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Categorias_adicionales_rechazan_ajenas_o_inexistentes_sin_modificar_producto(bool missing)
    {
        using var db = CatalogsContextFactory.Create();
        var main = new CatCategory { TenantId = Tenant, Name = "Ropa" };
        var foreign = new CatCategory { TenantId = "otro-tenant", Name = "Privada" };
        db.Categories.AddRange(main, foreign);
        await db.SaveChangesAsync();
        var saved = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new CreateProductCommand(Product("Original", main.Id)), default);
        var input = Product("No guardar", main.Id);
        input.AdditionalCategoryIds = [missing ? int.MaxValue : foreign.Id];

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            new CreateProductHandler(db, CatalogsContextFactory.CurrentUser()).Handle(new CreateProductCommand(input), default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            new UpdateProductHandler(db, CatalogsContextFactory.CurrentUser()).Handle(new UpdateProductCommand(saved.Id, input), default));

        db.ChangeTracker.Clear();
        Assert.Equal("Original", (await db.Products.SingleAsync()).Name);
        Assert.Empty(await db.ProductCategories.ToListAsync());
    }

    [Fact]
    public async Task Principal_requerida_con_adicionales_y_edicion_rapida_conserva_o_promueve_sin_duplicar()
    {
        using var db = CatalogsContextFactory.Create();
        var categories = new[] { "Ropa", "Ofertas", "Novedades" }
            .Select(name => new CatCategory { TenantId = Tenant, Name = name }).ToArray();
        db.Categories.AddRange(categories);
        await db.SaveChangesAsync();
        var input = Product("Blusa");
        input.AdditionalCategoryIds = [categories[1].Id];
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new CreateProductHandler(db, CatalogsContextFactory.CurrentUser()).Handle(new CreateProductCommand(input), default));
        input.CategoryId = categories[0].Id;
        var saved = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new CreateProductCommand(input), default);
        db.ChangeTracker.Clear();

        await Assert.ThrowsAsync<ArgumentException>(() => new SetProductCategoryHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new SetProductCategoryCommand(saved.Id, null), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DeleteCategoryHandler(db, CatalogsContextFactory.CurrentUser(), Mock.Of<IBlobStorageService>())
                .Handle(new DeleteCategoryCommand(categories[1].Id), default));
        db.ChangeTracker.Clear();
        await new SetProductCategoryHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new SetProductCategoryCommand(saved.Id, categories[2].Id), default);
        db.ChangeTracker.Clear();
        var detail = await new GetProductHandler(db, CatalogsContextFactory.CurrentUser()).Handle(new GetProductQuery(saved.Id), default);
        Assert.Equal(categories[2].Id, detail.CategoryId);
        Assert.Equal(new[] { categories[1].Id }, detail.AdditionalCategoryIds);
        Assert.Equal(saved.Variants, detail.Variants);
        db.ChangeTracker.Clear();

        await new SetProductCategoryHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new SetProductCategoryCommand(saved.Id, categories[1].Id), default);
        db.ChangeTracker.Clear();
        detail = await new GetProductHandler(db, CatalogsContextFactory.CurrentUser()).Handle(new GetProductQuery(saved.Id), default);
        Assert.Equal(categories[1].Id, detail.CategoryId);
        Assert.Empty(detail.AdditionalCategoryIds);
        Assert.Equal(saved.Variants, detail.Variants);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publico_encuentra_categorias_adicionales_visibles_sin_duplicar_ni_exponer_ocultas(bool hidePrimary)
    {
        var databaseName = $"multicategory-{Guid.NewGuid():N}";
        using var db = CatalogsContextFactory.Create(databaseName: databaseName);
        using var identity = await SeedIdentityAsync((Tenant, "Tienda"));
        db.StoreSettings.Add(new CatStoreSettings { TenantId = Tenant, Slug = Slug, PublicName = "Tienda" });
        var main = new CatCategory { TenantId = Tenant, Name = "Principal privada", IsVisible = !hidePrimary };
        var root = new CatCategory { TenantId = Tenant, Name = "Promociones", IsVisible = true };
        db.Categories.AddRange(main, root);
        await db.SaveChangesAsync();
        var child = new CatCategory { TenantId = Tenant, Name = "Rebajas", ParentId = root.Id, IsVisible = true };
        db.Categories.Add(child);
        await db.SaveChangesAsync();
        var leaf = new CatCategory { TenantId = Tenant, Name = "Liquidaciones", ParentId = child.Id, IsVisible = true };
        db.Categories.Add(leaf);
        await db.SaveChangesAsync();
        var input = Product("Blusa", main.Id);
        input.AdditionalCategoryIds = [root.Id, child.Id, leaf.Id];
        var saved = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new CreateProductCommand(input), default);
        db.ChangeTracker.Clear();

        // Las rutas anónimas deben resolver los vínculos por slug, sin un tenant autenticado.
        using var anonymous = CatalogsContextFactory.Create(null, databaseName);
        foreach (var categoryId in new[] { root.Id, child.Id, leaf.Id })
        {
            var list = await new GetPublicProductsHandler(anonymous, identity).Handle(
                new GetPublicProductsQuery(Slug, "rebajas", categoryId, null, 1, 1,
                    Sizes: ["M"], MinPrice: 40m, MaxPrice: 60m), default);
            Assert.Equal(1, list.Total);
            Assert.Equal(saved.Id, Assert.Single(list.Items).Id);
            var sizes = await new GetPublicSizesHandler(anonymous, identity).Handle(
                new GetPublicSizesQuery(Slug, CategoryId: categoryId), default);
            Assert.Equal(new[] { "M" }, sizes);
        }
        var all = await new GetPublicProductsHandler(anonymous, identity).Handle(
            new GetPublicProductsQuery(Slug, null, null, null, 1, 24), default);
        Assert.Equal(1, all.Total);
        var detail = await new GetPublicProductHandler(anonymous, identity)
            .Handle(new GetPublicProductQuery(Slug, saved.Id), default);
        Assert.Equal(hidePrimary ? root.Id : main.Id, detail.CategoryId);
        Assert.Equal(hidePrimary ? 3 : 4, detail.Categories.Count);
        Assert.DoesNotContain(detail.Categories, c => hidePrimary && c.Id == main.Id);
        var navigation = await new GetPublicCategoriesHandler(anonymous, identity).Handle(new GetPublicCategoriesQuery(Slug), default);
        Assert.Equal(child.Id, Assert.Single(navigation.Single(c => c.Id == root.Id).Children).Id);
        Assert.Equal(leaf.Id, Assert.Single(navigation.Single(c => c.Id == root.Id).Children.Single().Children).Id);
        Assert.Equal(!hidePrimary, navigation.Any(c => c.Id == main.Id));

        root.IsVisible = false;
        db.Categories.Update(root);
        await db.SaveChangesAsync();
        anonymous.ChangeTracker.Clear();
        var hiddenCategory = await new GetPublicProductsHandler(anonymous, identity).Handle(
            new GetPublicProductsQuery(Slug, null, child.Id, null, 1, 24), default);
        Assert.Equal(0, hiddenCategory.Total);
        var remaining = await new GetPublicProductsHandler(anonymous, identity).Handle(
            new GetPublicProductsQuery(Slug, null, null, null, 1, 24), default);
        Assert.Equal(hidePrimary ? 0 : 1, remaining.Total);
    }

    [Theory]
    [InlineData("0", null)]
    [InlineData("1", null)]
    [InlineData("9.95", null)]
    [InlineData("170.25", "40")]
    [InlineData("9999999", null)]
    public async Task Cambiar_precio_solo_modifica_precio_y_fecha(string amount, string? promotion)
    {
        using var db = CatalogsContextFactory.Create();
        var saved = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser()).Handle(
            new CreateProductCommand(Product("Perfume", status: "Hidden", stock: 7,
                discountPrice: promotion is null ? null : decimal.Parse(promotion, CultureInfo.InvariantCulture))), default);
        var product = await db.Products.Include(p => p.Images).Include(p => p.Variants).SingleAsync();
        product.IsFeatured = true;
        product.Images.Add(new CatProductImage
        {
            TenantId = Tenant, Url = "https://example.test/original.jpg", BlobName = "original.jpg", SortOrder = 0,
        });
        var previousUpdate = product.UpdatedAt = DateTime.UtcNow.AddDays(-1);
        await db.SaveChangesAsync();
        var before = CatalogMappers.ToDto(product);
        db.ChangeTracker.Clear();
        var price = decimal.Parse(amount, CultureInfo.InvariantCulture);

        await new SetProductPriceHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new SetProductPriceCommand(saved.Id, price), default);

        db.ChangeTracker.Clear();
        var after = await db.Products.Include(p => p.Images).Include(p => p.Variants).SingleAsync();
        Assert.True(after.UpdatedAt > previousUpdate);
        Assert.Equal(JsonSerializer.Serialize(before with { Price = price }), JsonSerializer.Serialize(CatalogMappers.ToDto(after)));
    }

    [Theory]
    [InlineData("-0.01")]
    [InlineData("10000000")]
    [InlineData("70.001")]
    [InlineData("40")]
    [InlineData("39.99")]
    public async Task Cambiar_precio_rechaza_importes_invalidos_y_no_elimina_la_promocion(string amount)
    {
        using var db = CatalogsContextFactory.Create();
        var saved = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser()).Handle(
            new CreateProductCommand(Product("Perfume", discountPrice: 40m)), default);
        var before = JsonSerializer.Serialize(saved);
        db.ChangeTracker.Clear();

        await Assert.ThrowsAsync<ArgumentException>(() => new SetProductPriceHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new SetProductPriceCommand(saved.Id, decimal.Parse(amount, CultureInfo.InvariantCulture)), default));

        db.ChangeTracker.Clear();
        var unchanged = await db.Products.Include(p => p.Images).Include(p => p.Variants).SingleAsync();
        Assert.Equal(before, JsonSerializer.Serialize(CatalogMappers.ToDto(unchanged)));
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("deleted")]
    [InlineData("missing")]
    public async Task Cambiar_precio_rechaza_productos_ajenos_eliminados_o_inexistentes(string scenario)
    {
        using var db = CatalogsContextFactory.Create();
        var product = new CatProduct
        {
            TenantId = scenario == "foreign" ? "otro-tenant" : Tenant, Name = "Privado",
            Price = 100m, IsDeleted = scenario == "deleted",
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<KeyNotFoundException>(() => new SetProductPriceHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new SetProductPriceCommand(scenario == "missing" ? int.MaxValue : product.Id, 200m), default));

        db.ChangeTracker.Clear();
        Assert.Equal(100m, (await db.Products.IgnoreQueryFilters().SingleAsync()).Price);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cambiar_categoria_solo_modifica_categoria_y_fecha(bool remove)
    {
        using var db = CatalogsContextFactory.Create();
        var oldCategory = new CatCategory { TenantId = Tenant, Name = "Anterior" };
        var category = new CatCategory { TenantId = Tenant, Name = "Nueva" };
        db.Categories.AddRange(oldCategory, category);
        await db.SaveChangesAsync();
        var saved = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new CreateProductCommand(Product("Perfume", oldCategory.Id, "Hidden", 7, 40m)), default);
        db.ChangeTracker.Clear();
        var before = await db.Products.Include(p => p.Variants).SingleAsync();
        var variantId = before.Variants.Single().Id;
        var previousUpdate = before.UpdatedAt = DateTime.UtcNow.AddDays(-1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await new SetProductCategoryHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new SetProductCategoryCommand(saved.Id, remove ? null : category.Id), default);

        db.ChangeTracker.Clear();
        var updated = await db.Products.Include(p => p.Variants).SingleAsync();
        Assert.Equal(remove ? (int?)null : category.Id, updated.CategoryId);
        Assert.True(updated.UpdatedAt > previousUpdate);
        Assert.Equal("Perfume", updated.Name);
        Assert.Equal("Descripción de Perfume", updated.Description);
        Assert.Equal(50m, updated.Price);
        Assert.Equal(40m, updated.DiscountPrice);
        Assert.Equal(CatProductStatus.Hidden, updated.Status);
        Assert.False(updated.IsFeatured);
        var variant = Assert.Single(updated.Variants);
        Assert.Equal(variantId, variant.Id);
        Assert.Equal(7, variant.Stock);
        Assert.Equal("M", variant.Size);
    }

    [Theory]
    [InlineData("foreign-product")]
    [InlineData("deleted-product")]
    [InlineData("missing-product")]
    [InlineData("foreign-category")]
    [InlineData("missing-category")]
    public async Task Cambiar_categoria_rechaza_recursos_ajenos_eliminados_o_inexistentes(string scenario)
    {
        using var db = CatalogsContextFactory.Create();
        var category = new CatCategory
        {
            TenantId = scenario == "foreign-category" ? "otro-tenant" : Tenant,
            Name = "Categoria",
        };
        var product = new CatProduct
        {
            TenantId = scenario == "foreign-product" ? "otro-tenant" : Tenant,
            Name = "Perfume",
            Price = 100m,
            IsDeleted = scenario == "deleted-product",
        };
        db.Categories.Add(category);
        db.Products.Add(product);
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            new SetProductCategoryHandler(db, CatalogsContextFactory.CurrentUser()).Handle(
                new SetProductCategoryCommand(
                    scenario == "missing-product" ? int.MaxValue : product.Id,
                    scenario == "missing-category" ? int.MaxValue : category.Id), default));

        db.ChangeTracker.Clear();
        Assert.Null((await db.Products.IgnoreQueryFilters().SingleAsync()).CategoryId);
    }

    [Theory]
    [InlineData("9pm", "9 PM")]
    [InlineData("212vip", "212 VIP")]
    [InlineData("chmen", "CH Men")]
    [InlineData("100ml", "100 ml")]
    public async Task Admin_y_catalogo_buscan_con_o_sin_espacios_antes_de_paginar(
        string compact, string spaced)
    {
        using var db = CatalogsContextFactory.Create();
        using var identity = await SeedIdentityAsync((Tenant, "Tienda"));
        db.StoreSettings.Add(new CatStoreSettings { TenantId = Tenant, Slug = Slug, PublicName = "Tienda" });
        var matches = new[]
        {
            new CatProduct { TenantId = Tenant, Name = $"Perfume {compact}", Price = 100m },
            new CatProduct { TenantId = Tenant, Name = $"Perfume {spaced}", Price = 1m, Status = CatProductStatus.Hidden },
            new CatProduct { TenantId = Tenant, Name = "Otra presentación", Description = spaced, Price = 100m },
        };
        db.Products.AddRange(matches);
        db.Products.AddRange(
            new CatProduct { TenantId = Tenant, Name = "Sin coincidencia", Price = 100m },
            new CatProduct { TenantId = Tenant, Name = compact[..^1], Description = compact[^1..], Price = 100m },
            new CatProduct { TenantId = Tenant, Name = compact, Price = 100m, IsDeleted = true },
            new CatProduct { TenantId = "otro-tenant", Name = compact, Price = 100m });
        await db.SaveChangesAsync();
        var handler = new GetProductsHandler(db, CatalogsContextFactory.CurrentUser());
        var expectedIds = matches.Reverse().Select(p => p.Id).ToArray();
        var publicHandler = new GetPublicProductsHandler(db, identity);
        var publicIds = new[] { matches[0].Id, matches[2].Id };

        foreach (var search in new[] { compact, spaced, $"  {spaced.Replace(" ", "   ").ToUpperInvariant()}  " })
        {
            var first = await handler.Handle(new GetProductsQuery(search, null, null, null, 1, 2), default);
            var second = await handler.Handle(new GetProductsQuery(search, null, null, null, 2, 2), default);

            Assert.Equal(3, first.Total);
            Assert.Equal(3, second.Total);
            Assert.Equal(2, first.Items.Count);
            Assert.Single(second.Items);
            Assert.Equal(expectedIds, first.Items.Concat(second.Items).Select(p => p.Id));

            var publicFirst = await publicHandler.Handle(
                new GetPublicProductsQuery(Slug, search, null, null, 1, 1), default);
            var publicSecond = await publicHandler.Handle(
                new GetPublicProductsQuery(Slug, search, null, null, 2, 1), default);
            Assert.Equal(2, publicFirst.Total);
            Assert.Equal(2, publicSecond.Total);
            Assert.Single(publicFirst.Items);
            Assert.Single(publicSecond.Items);
            Assert.Equal(publicIds.Order(), publicFirst.Items.Concat(publicSecond.Items).Select(p => p.Id).Order());
        }
    }

    [Theory]
    [InlineData("tenis puma")]
    [InlineData("PUMA tenis")]
    [InlineData("  tenis   puma puma  ")]
    [InlineData("tenis\tpuma")]
    public async Task Busqueda_exige_todas_las_palabras_sin_orden_y_respeta_visibilidad_y_tallas(string search)
    {
        using var db = CatalogsContextFactory.Create();
        using var identity = await SeedIdentityAsync((Tenant, "Tienda"));
        db.StoreSettings.Add(new CatStoreSettings { TenantId = Tenant, Slug = Slug, PublicName = "Tienda" });
        var hiddenCategory = new CatCategory { TenantId = Tenant, Name = "Privada", IsVisible = false };
        db.Categories.Add(hiddenCategory);
        await db.SaveChangesAsync();
        var matches = new[]
        {
            new CatProduct { TenantId = Tenant, Name = "Tenis Suface Puma", Price = 100m },
            new CatProduct { TenantId = Tenant, Name = "Puma Suface", Description = "Tenis deportivos", Price = 100m },
        };
        matches[0].Variants.Add(new CatProductVariant { TenantId = Tenant, Size = "M", Stock = 1 });
        matches[1].Variants.Add(new CatProductVariant { TenantId = Tenant, Size = "L", Stock = 1 });
        db.Products.AddRange(matches);
        var excludedPublicly = new[]
        {
            new CatProduct { TenantId = Tenant, Name = "Tenis Puma ocultos", Price = 100m, Status = CatProductStatus.Hidden },
            new CatProduct { TenantId = Tenant, Name = "Tenis Puma reservados", Price = 1m },
            new CatProduct { TenantId = Tenant, Name = "Tenis Puma privados", Price = 100m, CategoryId = hiddenCategory.Id },
        };
        foreach (var product in excludedPublicly)
            product.Variants.Add(new CatProductVariant { TenantId = Tenant, Size = "XL", Stock = 1 });
        db.Products.AddRange(excludedPublicly);
        db.Products.AddRange(
            new CatProduct { TenantId = Tenant, Name = "Tenis Adidas", Price = 100m },
            new CatProduct { TenantId = Tenant, Name = "Playera Puma", Price = 100m },
            new CatProduct { TenantId = Tenant, Name = "Tenis Pu", Description = "ma", Price = 100m },
            new CatProduct { TenantId = Tenant, Name = "Tenis Puma borrados", Price = 100m, IsDeleted = true },
            new CatProduct { TenantId = "otro-tenant", Name = "Tenis Puma ajenos", Price = 100m });
        await db.SaveChangesAsync();

        var admin = await new GetProductsHandler(db, CatalogsContextFactory.CurrentUser()).Handle(
            new GetProductsQuery(search, null, null, null, 1, 100), default);
        var publicProducts = await new GetPublicProductsHandler(db, identity).Handle(
            new GetPublicProductsQuery(Slug, search, null, null, 1, 24), default);
        var sizes = await new GetPublicSizesHandler(db, identity).Handle(
            new GetPublicSizesQuery(Slug, search), default);

        Assert.Equal(5, admin.Total);
        Assert.Equal(matches.Concat(excludedPublicly).Select(p => p.Id).Order(), admin.Items.Select(p => p.Id).Order());
        Assert.Equal(2, publicProducts.Total);
        Assert.Equal(matches.Select(p => p.Id).Order(), publicProducts.Items.Select(p => p.Id).Order());
        Assert.Equal(new[] { "L", "M" }, sizes);
    }

    [Fact]
    public async Task Busqueda_no_ignora_palabras_despues_de_la_sexta()
    {
        using var db = CatalogsContextFactory.Create();
        using var identity = await SeedIdentityAsync((Tenant, "Tienda"));
        db.StoreSettings.Add(new CatStoreSettings { TenantId = Tenant, Slug = Slug, PublicName = "Tienda" });
        db.Products.AddRange(
            new CatProduct { TenantId = Tenant, Name = "Tenis Puma deportivos para caballero color rojo", Price = 100m },
            new CatProduct { TenantId = Tenant, Name = "Tenis Puma deportivos para caballero color azul", Price = 100m });
        await db.SaveChangesAsync();
        const string search = "tenis puma deportivos para caballero color rojo";

        var admin = await new GetProductsHandler(db, CatalogsContextFactory.CurrentUser()).Handle(
            new GetProductsQuery(search, null, null, null, 1, 20), default);
        var publicProducts = await new GetPublicProductsHandler(db, identity).Handle(
            new GetPublicProductsQuery(Slug, search, null, null, 1, 24), default);

        Assert.Equal("Tenis Puma deportivos para caballero color rojo", Assert.Single(admin.Items).Name);
        Assert.Equal("Tenis Puma deportivos para caballero color rojo", Assert.Single(publicProducts.Items).Name);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("tenis puma", false)]
    [InlineData("9pm", false)]
    public void Busqueda_administrativa_se_traduce_en_SQL_Server(string? search, bool needsPriceCorrection)
    {
        var options = new DbContextOptionsBuilder<CatalogsDbContext>()
            .UseSqlServer("Server=localhost;Database=CatalogSearchTranslation;Integrated Security=true")
            .Options;
        using var db = new CatalogsDbContext(options, CatalogsContextFactory.CurrentUser());
        var tenantId = Tenant;
        var query = db.Products.Where(p => p.TenantId == tenantId && !p.IsDeleted);
        if (needsPriceCorrection)
            query = query.Where(p => p.Price == 0m || p.Price == CatProduct.ReservedPrice);
        query = CatalogProductSearch.Apply(query, search);

        var sql = query.Include(p => p.Images).Include(p => p.Variants)
            .OrderByDescending(p => p.Id).Take(20).ToQueryString();

        Assert.Contains("[Cat_Products]", sql);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Admin_ordena_destacados_antes_de_paginar_sin_excluir_otros_y_conserva_filtros(bool featuredFirst)
    {
        using var db = CatalogsContextFactory.Create();
        var category = new CatCategory { TenantId = Tenant, Name = "Ropa" };
        db.Categories.Add(category);
        await db.SaveChangesAsync();
        var matches = Enumerable.Range(0, 4).Select(i => new CatProduct
        {
            TenantId = Tenant, Name = $"Blusa {i}", CategoryId = category.Id, Price = 1m,
            Status = CatProductStatus.Hidden, IsFeatured = i < 2,
        }).ToArray();
        db.Products.AddRange(matches);
        db.Products.AddRange(
            new CatProduct { TenantId = Tenant, Name = "Blusa eliminada", CategoryId = category.Id, Price = 1m,
                Status = CatProductStatus.Hidden, IsFeatured = true, IsDeleted = true },
            new CatProduct { TenantId = "otro-tenant", Name = "Blusa ajena", Price = 1m,
                Status = CatProductStatus.Hidden, IsFeatured = true },
            new CatProduct { TenantId = Tenant, Name = "Blusa sin categoria", Price = 1m,
                Status = CatProductStatus.Hidden, IsFeatured = true },
            new CatProduct { TenantId = Tenant, Name = "Blusa disponible", CategoryId = category.Id, Price = 1m,
                IsFeatured = true },
            new CatProduct { TenantId = Tenant, Name = "Pantalon", CategoryId = category.Id, Price = 1m,
                Status = CatProductStatus.Hidden, IsFeatured = true },
            new CatProduct { TenantId = Tenant, Name = "Blusa con precio", CategoryId = category.Id, Price = 100m,
                Status = CatProductStatus.Hidden, IsFeatured = true });
        await db.SaveChangesAsync();
        var handler = new GetProductsHandler(db, CatalogsContextFactory.CurrentUser());

        var first = await handler.Handle(
            new GetProductsQuery("blusa", category.Id, "Hidden", null, 1, 2, true, featuredFirst), default);
        var second = await handler.Handle(
            new GetProductsQuery("blusa", category.Id, "Hidden", null, 2, 2, true, featuredFirst), default);

        Assert.Equal(4, first.Total);
        Assert.Equal(4, second.Total);
        var expected = featuredFirst
            ? new[] { matches[1].Id, matches[0].Id, matches[3].Id, matches[2].Id }
            : matches.Reverse().Select(p => p.Id).ToArray();
        Assert.Equal(expected, first.Items.Concat(second.Items).Select(p => p.Id));
    }

    // ---------- Slug ----------

    [Fact]
    public async Task Admin_precios_por_corregir_filtra_antes_de_paginar_e_incluye_ocultos_sin_confundir_promociones()
    {
        using var db = CatalogsContextFactory.Create();
        var user = CatalogsContextFactory.CurrentUser();
        var pending = Enumerable.Range(0, 25).Select(i => new CatProduct
        {
            TenantId = Tenant, Name = $"Pendiente {i:D2}", Price = i % 2,
            Status = i % 2 == 0 ? CatProductStatus.Hidden : CatProductStatus.Active,
        }).ToList();
        db.Products.AddRange(pending);
        db.Products.AddRange(
            new CatProduct { TenantId = Tenant, Name = "Centavos", Price = 0.99m },
            new CatProduct { TenantId = Tenant, Name = "Limite", Price = 1.01m },
            new CatProduct { TenantId = Tenant, Name = "Promocion uno", Price = 100m, DiscountPrice = 1m },
            new CatProduct { TenantId = Tenant, Name = "Promocion gratis", Price = 100m, DiscountPrice = 0m },
            new CatProduct { TenantId = Tenant, Name = "Eliminado", Price = 1m, IsDeleted = true },
            new CatProduct { TenantId = "otro-tenant", Name = "Ajeno", Price = 0m });
        await db.SaveChangesAsync();
        var handler = new GetProductsHandler(db, user);
        var first = await handler.Handle(new GetProductsQuery(null, null, null, null, 1, 20, true), default);
        var second = await handler.Handle(new GetProductsQuery(null, null, null, null, 2, 20, true), default);
        Assert.Equal(25, first.Total);
        Assert.Equal(25, second.Total);
        Assert.Equal(20, first.Items.Count);
        Assert.Equal(5, second.Items.Count);
        Assert.Equal(pending.AsEnumerable().Reverse().Select(p => p.Id),
            first.Items.Concat(second.Items).Select(p => p.Id));
        Assert.Contains(first.Items.Concat(second.Items), p => p.Status == "Hidden" && p.Price == 0m);
        var all = await handler.Handle(new GetProductsQuery(null, null, null, null, 1, 100), default);
        Assert.Equal(29, all.Total);
        Assert.Contains(all.Items, p => p.DiscountPrice == 1m && p.Price == 100m);

        pending[0].Price = 170m;
        await db.SaveChangesAsync();
        var corrected = await handler.Handle(new GetProductsQuery(null, null, null, null, 1, 100, true), default);
        Assert.Equal(24, corrected.Total);
        Assert.DoesNotContain(corrected.Items, p => p.Id == pending[0].Id);
        Assert.Equal(CatProductStatus.Hidden, pending[0].Status);
    }

    [Fact]
    public async Task Admin_precios_por_corregir_combina_busqueda_categoria_estado_y_destacado()
    {
        using var db = CatalogsContextFactory.Create();
        var user = CatalogsContextFactory.CurrentUser();
        var category = new CatCategory { TenantId = Tenant, Name = "Tenis", IsVisible = false };
        db.Categories.Add(category);
        await db.SaveChangesAsync();
        var target = new CatProduct
        {
            TenantId = Tenant, Name = "Tenis reservado", Price = 1m,
            CategoryId = category.Id, Status = CatProductStatus.Hidden, IsFeatured = true,
        };
        db.Products.AddRange(target,
            new CatProduct { TenantId = Tenant, Name = target.Name, Price = 1m, IsFeatured = true, Status = CatProductStatus.Hidden },
            new CatProduct { TenantId = Tenant, Name = target.Name, Price = 0m, CategoryId = category.Id },
            new CatProduct { TenantId = Tenant, Name = "Otro", Price = 0m, CategoryId = category.Id, IsFeatured = true, Status = CatProductStatus.Hidden });
        await db.SaveChangesAsync();
        var result = await new GetProductsHandler(db, user).Handle(
            new GetProductsQuery("reservado", category.Id, "Hidden", true, 1, 20, true), default);
        Assert.Equal(target.Id, Assert.Single(result.Items).Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    [InlineData(39.99)]
    public async Task Precios_se_guardan_y_se_exponen_en_admin_listado_destacados_y_detalle_publico(double? value)
    {
        var discount = value is { } number ? (decimal?)Convert.ToDecimal(number) : null;
        using var db = CatalogsContextFactory.Create();
        using var identity = await SeedIdentityAsync((Tenant, "Mi Tienda"));
        var settings = await CatalogSettingsProvider.GetOrCreateAsync(db, identity, Tenant, default);
        var input = Product("Blusa", discountPrice: discount);
        input.IsFeatured = true;

        var created = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new CreateProductCommand(input), default);
        Assert.Equal(discount, created.DiscountPrice);
        db.ChangeTracker.Clear();
        var persisted = await db.Products.SingleAsync();
        Assert.Equal(50m, persisted.Price);
        Assert.Equal(discount, persisted.DiscountPrice);

        var admin = CatalogMappers.ToListDto(persisted, null);
        Assert.Equal(discount, admin.DiscountPrice);
        var list = await new GetPublicProductsHandler(db, identity)
            .Handle(new GetPublicProductsQuery(settings.Slug, null, null, null, 1, 24), default);
        Assert.Equal(discount, Assert.Single(list.Items).DiscountPrice);
        var featured = await new GetPublicFeaturedHandler(db, identity)
            .Handle(new GetPublicFeaturedQuery(settings.Slug), default);
        Assert.Equal(discount, Assert.Single(featured).DiscountPrice);
        var detail = await new GetPublicProductHandler(db, identity)
            .Handle(new GetPublicProductQuery(settings.Slug, created.Id), default);
        Assert.Equal(50m, detail.Price);
        Assert.Equal(discount, detail.DiscountPrice);
    }

    [Fact]
    public async Task Editar_permite_cambiar_y_eliminar_el_precio_promocional()
    {
        using var db = CatalogsContextFactory.Create();
        var user = CatalogsContextFactory.CurrentUser();
        var created = await new CreateProductHandler(db, user)
            .Handle(new CreateProductCommand(Product("Blusa", discountPrice: 40m)), default);
        var handler = new UpdateProductHandler(db, user);
        var changed = await handler.Handle(new UpdateProductCommand(created.Id,
            Product("Blusa", discountPrice: 35m)), default);
        Assert.Equal(35m, changed.DiscountPrice);

        var removed = await handler.Handle(new UpdateProductCommand(created.Id, Product("Blusa")), default);
        Assert.Null(removed.DiscountPrice);
        db.ChangeTracker.Clear();
        var persisted = await db.Products.SingleAsync();
        Assert.Equal(50m, persisted.Price);
        Assert.Null(persisted.DiscountPrice);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(50)]
    [InlineData(60)]
    [InlineData(49.999)]
    public async Task Promocion_invalida_se_rechaza_al_crear_y_editar(double value)
    {
        using var db = CatalogsContextFactory.Create();
        var user = CatalogsContextFactory.CurrentUser();
        var create = new CreateProductHandler(db, user);
        var invalid = Product("Blusa", discountPrice: Convert.ToDecimal(value));
        await Assert.ThrowsAsync<ArgumentException>(() => create.Handle(new CreateProductCommand(invalid), default));
        Assert.Empty(await db.Products.ToListAsync());

        var created = await create.Handle(new CreateProductCommand(Product("Blusa", discountPrice: 40m)), default);
        await Assert.ThrowsAsync<ArgumentException>(() => new UpdateProductHandler(db, user)
            .Handle(new UpdateProductCommand(created.Id, invalid), default));
        db.ChangeTracker.Clear();
        Assert.Equal(40m, (await db.Products.SingleAsync()).DiscountPrice);
    }

    [Theory]
    [InlineData("Mi Tienda Bonita", "mi-tienda-bonita")]
    [InlineData("  Ropa & Más  ", "ropa-mas")]
    [InlineData("Ñandú Café", "nandu-cafe")]
    [InlineData("!!", "tienda")]
    public void Slug_se_genera_sin_acentos_ni_simbolos(string name, string expected) =>
        Assert.Equal(expected, CatalogSlug.FromName(name));

    [Fact]
    public async Task Slug_se_genera_unico_entre_empresas_con_el_mismo_nombre()
    {
        var dbName = $"catalogs-{Guid.NewGuid():N}";
        using var identity = await SeedIdentityAsync(("t1", "Mi Tienda"), ("t2", "Mi Tienda"));
        using var db1 = CatalogsContextFactory.Create("t1", dbName);
        using var db2 = CatalogsContextFactory.Create("t2", dbName);

        var s1 = await CatalogSettingsProvider.GetOrCreateAsync(db1, identity, "t1", default);
        var s2 = await CatalogSettingsProvider.GetOrCreateAsync(db2, identity, "t2", default);

        Assert.Equal("mi-tienda", s1.Slug);
        Assert.Equal("mi-tienda-2", s2.Slug);
    }

    [Fact]
    public async Task Cambiar_slug_a_uno_en_uso_por_otra_empresa_devuelve_conflicto()
    {
        var dbName = $"catalogs-{Guid.NewGuid():N}";
        using var identity = await SeedIdentityAsync(("t1", "Tienda Uno"), ("t2", "Tienda Dos"));
        using var db1 = CatalogsContextFactory.Create("t1", dbName);
        using var db2 = CatalogsContextFactory.Create("t2", dbName);
        await CatalogSettingsProvider.GetOrCreateAsync(db1, identity, "t1", default);
        var s2 = await CatalogSettingsProvider.GetOrCreateAsync(db2, identity, "t2", default);

        var handler = new UpdateStoreSettingsHandler(db2, identity, CatalogsContextFactory.CurrentUser("t2"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.Handle(
            new UpdateStoreSettingsCommand(new StoreSettingsInput { Slug = "tienda-uno", PublicName = s2.PublicName }), default));

        var ok = await handler.Handle(
            new UpdateStoreSettingsCommand(new StoreSettingsInput { Slug = "dos-boutique", PublicName = "Dos" }), default);
        Assert.Equal("/c/dos-boutique", ok.PublicUrlPath);
    }

    [Fact]
    public async Task Slug_invalido_se_rechaza()
    {
        using var identity = await SeedIdentityAsync((Tenant, "Mi Tienda"));
        using var db = CatalogsContextFactory.Create();
        var handler = new UpdateStoreSettingsHandler(db, identity, CatalogsContextFactory.CurrentUser());

        await Assert.ThrowsAsync<ArgumentException>(() => handler.Handle(
            new UpdateStoreSettingsCommand(new StoreSettingsInput { Slug = "Mi Tienda!", PublicName = "X" }), default));
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("PlayfairDisplay")]
    [InlineData("DancingScript")]
    [InlineData("Montserrat")]
    [InlineData("CormorantGaramond")]
    [InlineData("LibreBaskerville")]
    [InlineData("Cinzel")]
    [InlineData("AbrilFatface")]
    [InlineData("BebasNeue")]
    [InlineData("Oswald")]
    [InlineData("Pacifico")]
    [InlineData("Sacramento")]
    public async Task Tipografia_se_guarda_y_se_expone_en_el_catalogo_publico(string font)
    {
        using var identity = await SeedIdentityAsync((Tenant, "Mi Tienda"));
        using var db = CatalogsContextFactory.Create();
        var settings = await CatalogSettingsProvider.GetOrCreateAsync(db, identity, Tenant, default);
        settings.TitleFont = CatTitleFont.DancingScript;
        await db.SaveChangesAsync(default);
        var handler = new UpdateStoreSettingsHandler(db, identity, CatalogsContextFactory.CurrentUser());

        var updated = await handler.Handle(new UpdateStoreSettingsCommand(new StoreSettingsInput
        {
            Slug = settings.Slug, PublicName = settings.PublicName, TitleFont = font
        }), default);
        Assert.Equal(font, updated.TitleFont);

        db.ChangeTracker.Clear();
        var store = await new GetPublicStoreHandler(db, identity)
            .Handle(new GetPublicStoreQuery(updated.Slug), default);
        Assert.Equal(font, store.TitleFont);
    }

    [Fact]
    public async Task Cliente_anterior_que_omite_tipografia_conserva_la_seleccion()
    {
        using var identity = await SeedIdentityAsync((Tenant, "Mi Tienda"));
        using var db = CatalogsContextFactory.Create();
        var handler = new UpdateStoreSettingsHandler(db, identity, CatalogsContextFactory.CurrentUser());
        await handler.Handle(new UpdateStoreSettingsCommand(new StoreSettingsInput
        {
            Slug = "mi-tienda", PublicName = "Mi Tienda", TitleFont = "Montserrat"
        }), default);

        var updated = await handler.Handle(new UpdateStoreSettingsCommand(new StoreSettingsInput
        {
            Slug = "mi-tienda", PublicName = "Nuevo nombre"
        }), default);

        db.ChangeTracker.Clear();
        Assert.Equal("Montserrat", updated.TitleFont);
        Assert.Equal(CatTitleFont.Montserrat, (await db.StoreSettings.SingleAsync()).TitleFont);
    }

    [Fact]
    public async Task Color_del_nombre_se_guarda_y_se_expone_sin_cambiar_el_color_principal()
    {
        using var identity = await SeedIdentityAsync((Tenant, "Mi Tienda"));
        using var db = CatalogsContextFactory.Create();
        var settings = await CatalogSettingsProvider.GetOrCreateAsync(db, identity, Tenant, default);
        var originalColor = settings.PrimaryColor;
        var handler = new UpdateStoreSettingsHandler(db, identity, CatalogsContextFactory.CurrentUser());
        var updated = await handler.Handle(new UpdateStoreSettingsCommand(new StoreSettingsInput
        {
            Slug = settings.Slug, PublicName = settings.PublicName, TitleColor = "#a52a7c"
        }), default);
        Assert.Equal("#a52a7c", updated.TitleColor);
        Assert.Equal(originalColor, updated.PrimaryColor);

        db.ChangeTracker.Clear();
        var store = await new GetPublicStoreHandler(db, identity)
            .Handle(new GetPublicStoreQuery(updated.Slug), default);
        Assert.Equal("#a52a7c", store.TitleColor);
        Assert.Equal(originalColor, store.PrimaryColor);

        var legacyUpdate = await handler.Handle(new UpdateStoreSettingsCommand(new StoreSettingsInput
        {
            Slug = updated.Slug, PublicName = "Nuevo nombre"
        }), default);
        Assert.Equal("#a52a7c", legacyUpdate.TitleColor);
    }

    [Theory]
    [InlineData("")]
    [InlineData("#fff")]
    [InlineData("red; color: blue")]
    public async Task Color_del_nombre_invalido_se_rechaza_sin_modificar_la_configuracion(string color)
    {
        using var identity = await SeedIdentityAsync((Tenant, "Mi Tienda"));
        using var db = CatalogsContextFactory.Create();
        var settings = await CatalogSettingsProvider.GetOrCreateAsync(db, identity, Tenant, default);
        var handler = new UpdateStoreSettingsHandler(db, identity, CatalogsContextFactory.CurrentUser());
        await Assert.ThrowsAsync<ArgumentException>(() => handler.Handle(
            new UpdateStoreSettingsCommand(new StoreSettingsInput
            {
                Slug = settings.Slug, PublicName = "No guardar", TitleColor = color
            }), default));

        db.ChangeTracker.Clear();
        var persisted = await db.StoreSettings.SingleAsync();
        Assert.Equal("#0f172a", persisted.TitleColor);
        Assert.Equal("Mi Tienda", persisted.PublicName);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("playfairdisplay")]
    [InlineData("Arial; color: red")]
    public async Task Tipografia_invalida_se_rechaza_sin_modificar_la_configuracion(string font)
    {
        using var identity = await SeedIdentityAsync((Tenant, "Mi Tienda"));
        using var db = CatalogsContextFactory.Create();
        var settings = await CatalogSettingsProvider.GetOrCreateAsync(db, identity, Tenant, default);
        var handler = new UpdateStoreSettingsHandler(db, identity, CatalogsContextFactory.CurrentUser());

        await Assert.ThrowsAsync<ArgumentException>(() => handler.Handle(
            new UpdateStoreSettingsCommand(new StoreSettingsInput
            {
                Slug = settings.Slug, PublicName = "No guardar", TitleFont = font
            }), default));

        db.ChangeTracker.Clear();
        var persisted = await db.StoreSettings.SingleAsync();
        Assert.Equal(CatTitleFont.Default, persisted.TitleFont);
        Assert.Equal("Mi Tienda", persisted.PublicName);
    }

    [Fact]
    public async Task Tipografia_de_una_empresa_no_cambia_la_de_otra()
    {
        var dbName = $"catalogs-{Guid.NewGuid():N}";
        using var identity = await SeedIdentityAsync(("t1", "Uno"), ("t2", "Dos"));
        using var db1 = CatalogsContextFactory.Create("t1", dbName);
        using var db2 = CatalogsContextFactory.Create("t2", dbName);
        await CatalogSettingsProvider.GetOrCreateAsync(db2, identity, "t2", default);
        await new UpdateStoreSettingsHandler(db1, identity, CatalogsContextFactory.CurrentUser("t1"))
            .Handle(new UpdateStoreSettingsCommand(new StoreSettingsInput
            {
                Slug = "uno", PublicName = "Uno", TitleFont = "PlayfairDisplay"
            }), default);

        var publicHandler = new GetPublicStoreHandler(db1, identity);
        Assert.Equal("PlayfairDisplay", (await publicHandler.Handle(new GetPublicStoreQuery("uno"), default)).TitleFont);
        Assert.Equal("Default", (await publicHandler.Handle(new GetPublicStoreQuery("dos"), default)).TitleFont);
    }

    // ---------- Aislamiento por tenant ----------

    [Fact]
    public async Task Admin_solo_ve_los_productos_de_su_empresa()
    {
        var dbName = $"catalogs-{Guid.NewGuid():N}";
        using var db1 = CatalogsContextFactory.Create("t1", dbName);
        using var db2 = CatalogsContextFactory.Create("t2", dbName);
        await new CreateProductHandler(db1, CatalogsContextFactory.CurrentUser("t1")).Handle(new CreateProductCommand(Product("De uno")), default);
        await new CreateProductHandler(db2, CatalogsContextFactory.CurrentUser("t2")).Handle(new CreateProductCommand(Product("De dos")), default);

        var list = await new GetProductsHandler(db1, CatalogsContextFactory.CurrentUser("t1"))
            .Handle(new GetProductsQuery(null, null, null, null, 1, 20), default);

        var only = Assert.Single(list.Items);
        Assert.Equal("De uno", only.Name);

        var otherId = (await db2.Products.SingleAsync()).Id;
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            new GetProductHandler(db1, CatalogsContextFactory.CurrentUser("t1")).Handle(new GetProductQuery(otherId), default));
    }

    // ---------- Productos ----------

    [Fact]
    public async Task Producto_sin_variantes_recibe_una_variante_por_defecto()
    {
        using var db = CatalogsContextFactory.Create();
        var input = Product("Sin variantes");
        input.Variants = [];

        var dto = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser()).Handle(new CreateProductCommand(input), default);

        var variant = Assert.Single(dto.Variants);
        Assert.Equal(0, variant.Stock);
        Assert.True(dto.IsSoldOut);
    }

    [Fact]
    public async Task Maximo_cinco_imagenes_por_producto()
    {
        using var db = CatalogsContextFactory.Create();
        var user = CatalogsContextFactory.CurrentUser();
        var product = await new CreateProductHandler(db, user).Handle(new CreateProductCommand(Product("Con fotos")), default);
        var blob = new Mock<IBlobStorageService>();
        blob.Setup(b => b.UploadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string c, string n, Stream _, string _, CancellationToken _) => $"https://blob/{c}/{n}");
        var handler = new UploadProductImageHandler(db, user, blob.Object);
        byte[] Png() => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

        for (var i = 0; i < 5; i++)
            await handler.Handle(new UploadProductImageCommand(product.Id, new MemoryStream(Png())), default);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            handler.Handle(new UploadProductImageCommand(product.Id, new MemoryStream(Png())), default));
        Assert.Equal(5, await db.ProductImages.CountAsync());
    }

    [Fact]
    public async Task Archivo_que_no_es_imagen_se_rechaza_aunque_diga_ser_jpg()
    {
        using var db = CatalogsContextFactory.Create();
        var user = CatalogsContextFactory.CurrentUser();
        var product = await new CreateProductHandler(db, user).Handle(new CreateProductCommand(Product("X")), default);
        var handler = new UploadProductImageHandler(db, user, Mock.Of<IBlobStorageService>());

        await Assert.ThrowsAsync<ArgumentException>(() => handler.Handle(
            new UploadProductImageCommand(product.Id, new MemoryStream("<script>alert(1)</script>"u8.ToArray())), default));
    }

    [Fact]
    public async Task Variante_usada_en_pedidos_se_desactiva_en_lugar_de_borrarse()
    {
        using var db = CatalogsContextFactory.Create();
        var user = CatalogsContextFactory.CurrentUser();
        var created = await new CreateProductHandler(db, user).Handle(new CreateProductCommand(new ProductInput
        {
            Name = "Vestido", Price = 10, Status = "Active",
            Variants = [new VariantInput { Size = "S", Stock = 1 }, new VariantInput { Size = "L", Stock = 1 }],
        }), default);
        var usedVariantId = created.Variants[0].Id;
        var keepVariant = created.Variants[1];
        db.OrderItems.Add(new CatOrderItem { TenantId = Tenant, OrderId = 1, VariantId = usedVariantId, ProductId = created.Id, ProductName = "Vestido" });
        await db.SaveChangesAsync(default);

        var updated = await new UpdateProductHandler(db, user).Handle(new UpdateProductCommand(created.Id, new ProductInput
        {
            Name = "Vestido", Price = 10, Status = "Active",
            Variants = [new VariantInput { Id = keepVariant.Id, Size = "L", Stock = 1 }],
        }), default);

        Assert.Single(updated.Variants);
        Assert.False((await db.ProductVariants.SingleAsync(v => v.Id == usedVariantId)).IsActive);
    }

    [Fact]
    public async Task Eliminar_categoria_con_productos_o_subcategorias_devuelve_conflicto()
    {
        using var db = CatalogsContextFactory.Create();
        var user = CatalogsContextFactory.CurrentUser();
        var parent = await new CreateCategoryHandler(db, user).Handle(new CreateCategoryCommand(new CategoryInput { Name = "Ropa" }), default);
        await new CreateCategoryHandler(db, user).Handle(new CreateCategoryCommand(new CategoryInput { Name = "Blusas", ParentId = parent.Id }), default);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DeleteCategoryHandler(db, user, Mock.Of<IBlobStorageService>()).Handle(new DeleteCategoryCommand(parent.Id), default));
    }

    [Fact]
    public async Task Permite_varias_subcategorias_y_tres_niveles_pero_rechaza_un_cuarto()
    {
        using var db = CatalogsContextFactory.Create();
        var user = CatalogsContextFactory.CurrentUser();
        var handler = new CreateCategoryHandler(db, user);
        var root = await handler.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Ropa" }), default);
        var child = await handler.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Blusas", ParentId = root.Id }), default);
        var grandchild = await handler.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Manga larga", ParentId = child.Id }), default);
        var sibling = await handler.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Manga corta", ParentId = child.Id }), default);

        Assert.Equal(child.Id, grandchild.ParentId);
        Assert.Equal(child.Id, sibling.ParentId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            handler.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Cuarto nivel", ParentId = grandchild.Id }), default));
        Assert.Equal(4, await db.Categories.CountAsync());
    }

    [Fact]
    public async Task Mover_rama_valida_altura_total_y_rechaza_ciclos_sin_alterar_asignaciones()
    {
        using var db = CatalogsContextFactory.Create();
        var user = CatalogsContextFactory.CurrentUser();
        var create = new CreateCategoryHandler(db, user);
        var root = await create.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Ropa" }), default);
        var child = await create.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Dama", ParentId = root.Id }), default);
        var leaf = await create.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Blusas", ParentId = child.Id }), default);
        var other = await create.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Colecciones" }), default);
        var update = new UpdateCategoryHandler(db, user);

        await Assert.ThrowsAsync<ArgumentException>(() => update.Handle(new UpdateCategoryCommand(root.Id,
            new CategoryInput { Name = root.Name, ParentId = other.Id }), default));
        await Assert.ThrowsAsync<ArgumentException>(() => update.Handle(new UpdateCategoryCommand(root.Id,
            new CategoryInput { Name = root.Name, ParentId = leaf.Id }), default));
        await Assert.ThrowsAsync<ArgumentException>(() => update.Handle(new UpdateCategoryCommand(child.Id,
            new CategoryInput { Name = child.Name, ParentId = child.Id }), default));
        db.ChangeTracker.Clear();
        Assert.Null((await db.Categories.SingleAsync(c => c.Id == root.Id)).ParentId);
        Assert.Equal(root.Id, (await db.Categories.SingleAsync(c => c.Id == child.Id)).ParentId);

        var moved = await update.Handle(new UpdateCategoryCommand(child.Id,
            new CategoryInput { Name = child.Name, ParentId = other.Id }), default);
        Assert.Equal(other.Id, moved.ParentId);
        Assert.Equal(child.Id, (await db.Categories.SingleAsync(c => c.Id == leaf.Id)).ParentId);
        moved = await update.Handle(new UpdateCategoryCommand(child.Id,
            new CategoryInput { Name = child.Name, ParentId = null }), default);
        Assert.Null(moved.ParentId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Tercer_nivel_solo_es_publico_con_todos_sus_ancestros_visibles(int hiddenLevel)
    {
        var databaseName = $"category-depth-{Guid.NewGuid():N}";
        using var db = CatalogsContextFactory.Create(databaseName: databaseName);
        using var identity = await SeedIdentityAsync((Tenant, "Tienda"));
        db.StoreSettings.Add(new CatStoreSettings { TenantId = Tenant, Slug = Slug, PublicName = "Tienda" });
        var create = new CreateCategoryHandler(db, CatalogsContextFactory.CurrentUser());
        var root = await create.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Ropa" }), default);
        var child = await create.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Dama", ParentId = root.Id }), default);
        var leaf = await create.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Blusas", ParentId = child.Id }), default);
        var saved = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new CreateProductCommand(Product("Modelo", leaf.Id)), default);
        using var anonymous = CatalogsContextFactory.Create(null, databaseName);
        var navigation = await new GetPublicCategoriesHandler(anonymous, identity).Handle(new GetPublicCategoriesQuery(Slug), default);
        Assert.Equal(leaf.Id, Assert.Single(Assert.Single(Assert.Single(navigation).Children).Children).Id);
        foreach (var id in new[] { root.Id, child.Id, leaf.Id })
        {
            var products = await new GetPublicProductsHandler(anonymous, identity)
                .Handle(new GetPublicProductsQuery(Slug, null, id, null, 1, 24), default);
            Assert.Equal(saved.Id, Assert.Single(products.Items).Id);
        }

        var hideId = new[] { root.Id, child.Id, leaf.Id }[hiddenLevel];
        (await db.Categories.SingleAsync(c => c.Id == hideId)).IsVisible = false;
        await db.SaveChangesAsync();
        anonymous.ChangeTracker.Clear();

        Assert.Empty(await new GetPublicCategoriesHandler(anonymous, identity).Handle(new GetPublicCategoriesQuery(Slug), default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => new GetPublicProductHandler(anonymous, identity)
            .Handle(new GetPublicProductQuery(Slug, saved.Id), default));
        var sizes = await new GetPublicSizesHandler(anonymous, identity)
            .Handle(new GetPublicSizesQuery(Slug, CategoryId: root.Id), default);
        Assert.Empty(sizes);
    }

    // ---------- Búsqueda y visibilidad pública ----------

    private const string Slug = "tienda";

    private static async Task<(CatalogsDbContext db, IdentityDbContext identity)> SeedCatalogAsync()
    {
        var identity = await SeedIdentityAsync((Tenant, "Tienda"));
        var db = CatalogsContextFactory.Create();
        db.StoreSettings.Add(new CatStoreSettings { TenantId = Tenant, Slug = Slug, PublicName = "Tienda" });
        await db.SaveChangesAsync(default);

        var user = CatalogsContextFactory.CurrentUser();
        var create = new CreateCategoryHandler(db, user);
        var ropa = await create.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Ropa" }), default);
        var blusas = await create.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Blusas", ParentId = ropa.Id }), default);
        var oculta = await create.Handle(new CreateCategoryCommand(new CategoryInput { Name = "Secreta", IsVisible = false }), default);

        var products = new CreateProductHandler(db, user);
        await products.Handle(new CreateProductCommand(Product("Blusa floral", blusas.Id)), default);
        await products.Handle(new CreateProductCommand(Product("Pantalón mezclilla", ropa.Id)), default);
        await products.Handle(new CreateProductCommand(Product("Bolsa oculta", null, "Hidden")), default);
        await products.Handle(new CreateProductCommand(Product("Producto secreto", oculta.Id)), default);
        await products.Handle(new CreateProductCommand(Product("Collar agotado", null, "SoldOut")), default);
        return (db, identity);
    }

    [Fact]
    public async Task Busqueda_publica_por_nombre_descripcion_y_categoria_excluye_ocultos()
    {
        var (db, identity) = await SeedCatalogAsync();
        using var _ = db; using var __ = identity;
        var handler = new GetPublicProductsHandler(db, identity);

        var all = await handler.Handle(new GetPublicProductsQuery(Slug, null, null, null, 1, 24), default);
        Assert.Equal(new[] { "Collar agotado", "Pantalón mezclilla", "Blusa floral" },
            all.Items.Select(i => i.Name).ToArray());

        var byName = await handler.Handle(new GetPublicProductsQuery(Slug, "FLORAL", null, null, 1, 24), default);
        Assert.Equal("Blusa floral", Assert.Single(byName.Items).Name);

        var byDescription = await handler.Handle(new GetPublicProductsQuery(Slug, "descripción mezclilla", null, null, 1, 24), default);
        Assert.Equal("Pantalón mezclilla", Assert.Single(byDescription.Items).Name);

        var byCategoryName = await handler.Handle(new GetPublicProductsQuery(Slug, "blusas", null, null, 1, 24), default);
        Assert.Equal("Blusa floral", Assert.Single(byCategoryName.Items).Name);

        var byParentCategoryName = await handler.Handle(new GetPublicProductsQuery(Slug, "ropa", null, null, 1, 24), default);
        Assert.Equal(2, byParentCategoryName.Total);
        Assert.Contains(byParentCategoryName.Items, item => item.Name == "Blusa floral");
        Assert.Contains(byParentCategoryName.Items, item => item.Name == "Pantalón mezclilla");

        var hidden = await handler.Handle(new GetPublicProductsQuery(Slug, "secreto", null, null, 1, 24), default);
        Assert.Empty(hidden.Items);
    }

    [Fact]
    public async Task Filtrar_por_categoria_padre_incluye_subcategorias()
    {
        var (db, identity) = await SeedCatalogAsync();
        using var _ = db; using var __ = identity;
        var ropaId = (await db.Categories.SingleAsync(c => c.Name == "Ropa")).Id;

        var result = await new GetPublicProductsHandler(db, identity)
            .Handle(new GetPublicProductsQuery(Slug, null, ropaId, null, 1, 24), default);

        Assert.Equal(2, result.Total);
    }

    [Fact]
    public async Task Novedades_y_catalogo_general_ordenan_por_alta_o_edicion_antes_de_paginar()
    {
        using var db = CatalogsContextFactory.Create();
        using var identity = await SeedIdentityAsync((Tenant, "Tienda"));
        db.StoreSettings.Add(new CatStoreSettings { TenantId = Tenant, Slug = Slug, PublicName = "Tienda" });
        var hiddenCategory = new CatCategory { TenantId = Tenant, Name = "Privada", IsVisible = false };
        db.Categories.Add(hiddenCategory);
        var products = Enumerable.Range(0, 35).Select(i => new CatProduct
        {
            TenantId = Tenant, Name = $"Decant {i:D2}", Price = 190m,
        }).ToList();
        db.Products.AddRange(products);
        var hidden = new CatProduct { TenantId = Tenant, Name = "Oculto", Price = 190m, Status = CatProductStatus.Hidden };
        var reserved = new CatProduct { TenantId = Tenant, Name = "Reservado", Price = 1m };
        var deleted = new CatProduct { TenantId = Tenant, Name = "Eliminado", Price = 190m, IsDeleted = true };
        var foreign = new CatProduct { TenantId = "otra-empresa", Name = "Ajeno", Price = 190m };
        db.Products.AddRange(hidden, reserved, deleted, foreign);
        await db.SaveChangesAsync();
        var privateProduct = new CatProduct
        {
            TenantId = Tenant, Name = "Categoría oculta", Price = 190m, CategoryId = hiddenCategory.Id,
        };
        db.Products.Add(privateProduct);
        await db.SaveChangesAsync();

        var date = DateTime.UtcNow.AddDays(-10);
        for (var i = 0; i < products.Count; i++)
            products[i].CreatedAt = date.AddMinutes(i);
        products[0].CreatedAt = products[1].CreatedAt = date.AddDays(1);
        foreach (var excluded in new[] { hidden, reserved, deleted, foreign, privateProduct })
            excluded.CreatedAt = date.AddDays(2);
        // La vía síncrona conserva estas fechas controladas sin aplicar la auditoría de SaveChangesAsync.
        db.SaveChanges();
        products[2].Description = "Editado recientemente";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var handler = new GetPublicProductsHandler(db, identity);

        var newest = await handler.Handle(new GetPublicProductsQuery(Slug, null, null, null, 1, 30, NewestFirst: true), default);

        var expected = new[] { products[2].Id, products[1].Id, products[0].Id }
            .Concat(products.Skip(3).Reverse().Select(p => p.Id)).ToArray();
        Assert.Equal(35, newest.Total);
        Assert.Equal(30, newest.Items.Count);
        Assert.Equal(expected.Take(30), newest.Items.Select(p => p.Id));
        var secondPage = await handler.Handle(new GetPublicProductsQuery(Slug, null, null, null, 2, 30, NewestFirst: true), default);
        Assert.Equal(35, secondPage.Total);
        Assert.Equal(expected.Skip(30), secondPage.Items.Select(p => p.Id));
        Assert.DoesNotContain(secondPage.Items, item => newest.Items.Any(p => p.Id == item.Id));

        var general = await handler.Handle(new GetPublicProductsQuery(Slug, null, null, null, 1, 60), default);
        Assert.Equal(expected, general.Items.Select(p => p.Id));
        var alphabetical = await handler.Handle(new GetPublicProductsQuery(Slug, null, null, null, 1, 30, NewestFirst: false), default);
        Assert.Equal(products.Take(30).Select(p => p.Id), alphabetical.Items.Select(p => p.Id));
    }

    [Theory]
    [InlineData("variante")]
    [InlineData("stock")]
    [InlineData("subir-foto")]
    [InlineData("borrar-foto")]
    [InlineData("ordenar-fotos")]
    public async Task Editar_variantes_existencias_o_fotos_actualiza_la_fecha_del_producto_y_su_posicion(string action)
    {
        using var db = CatalogsContextFactory.Create();
        using var identity = await SeedIdentityAsync((Tenant, "Tienda"));
        var user = CatalogsContextFactory.CurrentUser();
        db.StoreSettings.Add(new CatStoreSettings { TenantId = Tenant, Slug = Slug, PublicName = "Tienda" });
        var create = new CreateProductHandler(db, user);
        var old = await create.Handle(new CreateProductCommand(Product("Tenis antiguo")), default);
        var recent = await create.Handle(new CreateProductCommand(Product("Tenis nuevo")), default);
        var images = new[]
        {
            new CatProductImage { TenantId = Tenant, ProductId = old.Id, Url = "https://blob/1", BlobName = "1", SortOrder = 0 },
            new CatProductImage { TenantId = Tenant, ProductId = old.Id, Url = "https://blob/2", BlobName = "2", SortOrder = 1 },
        };
        db.ProductImages.AddRange(images);
        var oldEntity = await db.Products.SingleAsync(p => p.Id == old.Id);
        var recentEntity = await db.Products.SingleAsync(p => p.Id == recent.Id);
        var createdAt = DateTime.UtcNow.AddDays(-20);
        oldEntity.CreatedAt = createdAt;
        oldEntity.UpdatedAt = null;
        recentEntity.CreatedAt = createdAt.AddDays(10);
        recentEntity.UpdatedAt = null;
        db.SaveChanges();
        db.ChangeTracker.Clear();
        var query = new GetPublicProductsHandler(db, identity);
        Assert.Equal(recent.Id, (await query.Handle(new GetPublicProductsQuery(Slug, null, null, null, 1, 30), default)).Items[0].Id);
        var blob = new Mock<IBlobStorageService>();
        blob.Setup(b => b.UploadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://blob/new-photo");

        switch (action)
        {
            case "variante":
                var input = Product("Tenis antiguo");
                input.Variants[0].Id = old.Variants[0].Id;
                input.Variants[0].Size = "L";
                await new UpdateProductHandler(db, user).Handle(new UpdateProductCommand(old.Id, input), default);
                break;
            case "stock":
                await new SetVariantStockHandler(db, user).Handle(new SetVariantStockCommand(old.Id, old.Variants[0].Id, 7), default);
                break;
            case "subir-foto":
                using (var png = new MemoryStream([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0]))
                    await new UploadProductImageHandler(db, user, blob.Object).Handle(new UploadProductImageCommand(old.Id, png), default);
                break;
            case "borrar-foto":
                await new DeleteProductImageHandler(db, user, blob.Object).Handle(new DeleteProductImageCommand(old.Id, images[0].Id), default);
                break;
            case "ordenar-fotos":
                await new ReorderProductImagesHandler(db, user).Handle(new ReorderProductImagesCommand(old.Id, [images[1].Id, images[0].Id]), default);
                break;
        }

        db.ChangeTracker.Clear();
        var updated = await db.Products.SingleAsync(p => p.Id == old.Id);
        Assert.Equal(createdAt, updated.CreatedAt);
        Assert.NotNull(updated.UpdatedAt);
        Assert.True(updated.UpdatedAt > recentEntity.CreatedAt);
        Assert.Equal(old.Id, (await query.Handle(new GetPublicProductsQuery(Slug, null, null, null, 1, 30), default)).Items[0].Id);
    }

    [Fact]
    public async Task Filtros_publicos_y_tallas_respetan_stock_de_la_misma_variante_precio_efectivo_y_visibilidad_antes_de_paginar()
    {
        using var db = CatalogsContextFactory.Create();
        using var identity = await SeedIdentityAsync((Tenant, "Tienda"));
        db.StoreSettings.Add(new CatStoreSettings { TenantId = Tenant, Slug = Slug, PublicName = "Tienda" });
        var parent = new CatCategory { TenantId = Tenant, Name = "Tenis", IsVisible = true };
        var other = new CatCategory { TenantId = Tenant, Name = "Ropa", IsVisible = true };
        var hiddenCategory = new CatCategory { TenantId = Tenant, Name = "Privada", IsVisible = false };
        db.Categories.AddRange(parent, other, hiddenCategory);
        await db.SaveChangesAsync();
        var child = new CatCategory { TenantId = Tenant, Name = "Urbanos", ParentId = parent.Id, IsVisible = true };
        db.Categories.Add(child);
        await db.SaveChangesAsync();
        CatProduct Item(string name, decimal price, params (string? size, int stock, bool active)[] variants) => new()
        {
            TenantId = Tenant, Name = name, CategoryId = child.Id, Price = price,
            Variants = variants.Select(v => new CatProductVariant { TenantId = Tenant, Size = v.size, Stock = v.stock, IsActive = v.active }).ToList(),
        };
        var matching = Enumerable.Range(0, 27).Select(i =>
            Item($"Modelo urbano {i:D2}", i == 0 ? 100m : i == 26 ? 200m : 150m, ("24 cm", 1, true), ("25 cm", 2, true))).ToList();
        matching[0].CategoryId = parent.Id;
        matching[1].Price = 600m;
        matching[1].DiscountPrice = 150m;
        var noStock = Item("Modelo urbano sin talla 24", 150m, ("24 cm", 0, true), ("25 cm", 2, true));
        var inactive = Item("Modelo urbano variante inactiva", 150m, ("24 cm", 10, false), ("25 cm", 1, true), ("Inactiva", 5, false));
        var manualSoldOut = Item("Modelo urbano agotado manual", 150m, ("24 cm", 5, true), ("Manual", 1, true));
        manualSoldOut.Status = CatProductStatus.SoldOut;
        var hidden = Item("Modelo urbano oculto", 150m, ("Oculta", 1, true), ("24 cm", 1, true));
        hidden.Status = CatProductStatus.Hidden;
        var reserved = Item("Modelo urbano reservado", 1m, ("Reservada", 1, true), ("24 cm", 1, true));
        var deleted = Item("Modelo urbano eliminado", 150m, ("Eliminada", 1, true), ("24 cm", 1, true));
        deleted.IsDeleted = true;
        var foreign = Item("Modelo urbano ajeno", 150m, ("Ajena", 1, true), ("24 cm", 1, true));
        foreign.TenantId = "otra-empresa";
        foreach (var variant in foreign.Variants) variant.TenantId = foreign.TenantId;
        var privateProduct = Item("Modelo urbano privado", 150m, ("Privada", 1, true), ("24 cm", 1, true));
        privateProduct.CategoryId = hiddenCategory.Id;
        var expensive = Item("Modelo urbano caro", 201m, ("Cara", 1, true), ("24 cm", 1, true));
        var cheap = Item("Modelo urbano barato", 99m, ("Barata", 1, true), ("24 cm", 1, true));
        var clothing = Item("Modelo urbano de ropa", 150m, ("L", 1, true), ("24 cm", 1, true));
        clothing.CategoryId = other.Id;
        var noSize = Item("Modelo urbano sin talla", 150m, (null, 1, true), (" ", 1, true));
        var free = Item("Gratis", 100m, ("Gratis", 1, true));
        free.DiscountPrice = 0m;
        db.Products.AddRange(matching);
        db.Products.AddRange(noStock, inactive, manualSoldOut, hidden, reserved, deleted, foreign, privateProduct, expensive, cheap, clothing, noSize, free);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var handler = new GetPublicProductsHandler(db, identity);
        var first = await handler.Handle(new GetPublicProductsQuery(Slug, "MODELO urbano", parent.Id, null, 1, 20,
            Sizes: [" 24 cm "], MinPrice: 100m, MaxPrice: 200m), default);
        var second = await handler.Handle(new GetPublicProductsQuery(Slug, "MODELO urbano", parent.Id, null, 2, 20,
            Sizes: ["24 cm"], MinPrice: 100m, MaxPrice: 200m), default);
        Assert.Equal(27, first.Total);
        Assert.Equal(27, second.Total);
        Assert.Equal(20, first.Items.Count);
        Assert.Equal(7, second.Items.Count);
        Assert.Equal(matching.Select(p => p.Id).Order(), first.Items.Concat(second.Items).Select(p => p.Id).Order());
        Assert.Contains(first.Items.Concat(second.Items), p => p.Price == 600m && p.DiscountPrice == 150m);

        var multiFirst = await handler.Handle(new GetPublicProductsQuery(Slug, "modelo urbano", parent.Id, null, 1, 20,
            Sizes: ["24 cm", " 25 cm ", "24 cm", ""], MinPrice: 100m, MaxPrice: 200m), default);
        var multiSecond = await handler.Handle(new GetPublicProductsQuery(Slug, "modelo urbano", parent.Id, null, 2, 20,
            Sizes: ["24 cm", "25 cm"], MinPrice: 100m, MaxPrice: 200m), default);
        Assert.Equal(29, multiFirst.Total);
        Assert.Equal(29, multiSecond.Total);
        Assert.Equal(20, multiFirst.Items.Count);
        Assert.Equal(9, multiSecond.Items.Count);
        Assert.Equal(matching.Select(p => p.Id).Append(noStock.Id).Append(inactive.Id).Order(),
            multiFirst.Items.Concat(multiSecond.Items).Select(p => p.Id).Order());
        var unavailable = await handler.Handle(new GetPublicProductsQuery(Slug, null, parent.Id, null, 1, 24,
            Sizes: ["Inactiva", "Manual", "Oculta", "Ajena", "Privada", "Eliminada", "Reservada"]), default);
        Assert.Empty(unavailable.Items);
        var cleared = await handler.Handle(new GetPublicProductsQuery(Slug, "modelo urbano", parent.Id, null, 1, 60,
            Sizes: [], MinPrice: 100m, MaxPrice: 200m), default);
        Assert.Equal(31, cleared.Total);
        Assert.Contains(cleared.Items, p => p.Id == manualSoldOut.Id);

        var sizes = new GetPublicSizesHandler(db, identity);
        Assert.Equal(new[] { "24 cm", "25 cm" },
            await sizes.Handle(new GetPublicSizesQuery(Slug, "modelo urbano", parent.Id, 100m, 200m), default));
        Assert.Empty(await sizes.Handle(new GetPublicSizesQuery(Slug, "sin coincidencias", parent.Id, 100m, 200m), default));
        Assert.Equal(new[] { "24 cm", "L" }, await sizes.Handle(new GetPublicSizesQuery(Slug, null, other.Id), default));
        var allSizes = await sizes.Handle(new GetPublicSizesQuery(Slug), default);
        Assert.Equal(new[] { "24 cm", "25 cm", "Barata", "Cara", "Gratis", "L" }, allSizes);
        Assert.Equal(new[] { "Gratis" }, await sizes.Handle(new GetPublicSizesQuery(Slug, MinPrice: 0m, MaxPrice: 0m), default));
        var zero = await handler.Handle(new GetPublicProductsQuery(Slug, null, null, null, 1, 24, MinPrice: 0m, MaxPrice: 0m), default);
        Assert.Equal(free.Id, Assert.Single(zero.Items).Id);
    }

    [Theory]
    [InlineData(-1d, null)]
    [InlineData(null, -1d)]
    [InlineData(200d, 100d)]
    public async Task Rangos_de_precio_invalidos_se_rechazan_en_productos_y_tallas(double? min, double? max)
    {
        var (db, identity) = await SeedCatalogAsync();
        using var _ = db; using var __ = identity;
        decimal? minPrice = min.HasValue ? Convert.ToDecimal(min.Value) : null;
        decimal? maxPrice = max.HasValue ? Convert.ToDecimal(max.Value) : null;
        await Assert.ThrowsAsync<ArgumentException>(() => new GetPublicProductsHandler(db, identity).Handle(
            new GetPublicProductsQuery(Slug, null, null, null, 1, 24, MinPrice: minPrice, MaxPrice: maxPrice), default));
        await Assert.ThrowsAsync<ArgumentException>(() => new GetPublicSizesHandler(db, identity).Handle(
            new GetPublicSizesQuery(Slug, MinPrice: minPrice, MaxPrice: maxPrice), default));
    }

    [Fact]
    public async Task Categorias_publicas_solo_muestran_visibles_con_productos()
    {
        var (db, identity) = await SeedCatalogAsync();
        using var _ = db; using var __ = identity;

        var tree = await new GetPublicCategoriesHandler(db, identity).Handle(new GetPublicCategoriesQuery(Slug), default);

        var ropa = Assert.Single(tree);
        Assert.Equal("Ropa", ropa.Name);
        Assert.Equal("Blusas", Assert.Single(ropa.Children).Name);
    }

    [Fact]
    public async Task Producto_agotado_se_muestra_con_bandera_de_agotado_y_no_permite_stock()
    {
        var (db, identity) = await SeedCatalogAsync();
        using var _ = db; using var __ = identity;
        var id = (await db.Products.SingleAsync(p => p.Name == "Collar agotado")).Id;

        var dto = await new GetPublicProductHandler(db, identity).Handle(new GetPublicProductQuery(Slug, id), default);

        Assert.True(dto.IsSoldOut);
        Assert.All(dto.Variants, v => Assert.False(v.InStock));
    }

    [Fact]
    public async Task Detalle_publico_de_producto_oculto_devuelve_no_encontrado()
    {
        var (db, identity) = await SeedCatalogAsync();
        using var _ = db; using var __ = identity;
        var id = (await db.Products.SingleAsync(p => p.Name == "Bolsa oculta")).Id;

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            new GetPublicProductHandler(db, identity).Handle(new GetPublicProductQuery(Slug, id), default));
    }

    [Fact]
    public async Task Carrusel_vacio_si_no_hay_banners_activos_y_panel_promo_requiere_dos_categorias()
    {
        var (db, identity) = await SeedCatalogAsync();
        using var _ = db; using var __ = identity;
        var settings = await db.StoreSettings.SingleAsync();
        var ropa = await db.Categories.SingleAsync(c => c.Name == "Ropa");
        settings.PromoPanelEnabled = true;
        settings.PromoCategory1Id = ropa.Id;
        db.Banners.Add(new CatBanner { TenantId = Tenant, ImageUrl = "https://x/y.png", BlobName = "b", IsActive = false });
        await db.SaveChangesAsync(default);

        var store = await new GetPublicStoreHandler(db, identity).Handle(new GetPublicStoreQuery(Slug), default);

        Assert.Empty(store.Banners);
        Assert.False(store.PromoPanel.Enabled);
    }

    // ---------- Interés en agotados ----------

    [Theory]
    [InlineData("Active")]
    [InlineData("SoldOut")]
    public async Task Precio_de_reserva_se_oculta_solo_en_publico_y_reaparece_al_corregirlo(string status)
    {
        var (db, identity) = await SeedCatalogAsync();
        using var _ = db; using var __ = identity;
        var user = CatalogsContextFactory.CurrentUser();
        var categoryHandler = new CreateCategoryHandler(db, user);
        var parent = await categoryHandler.Handle(
            new CreateCategoryCommand(new CategoryInput { Name = "PERFUMES" }), default);
        var child = await categoryHandler.Handle(
            new CreateCategoryCommand(new CategoryInput { Name = "DECANTS", ParentId = parent.Id }), default);
        var input = Product("A Decant reservado", child.Id, status, stock: 30, price: 1m);
        input.IsFeatured = true;
        var reserved = await new CreateProductHandler(db, user).Handle(new CreateProductCommand(input), default);
        var visible = await db.Products.SingleAsync(p => p.Name == "Blusa floral");
        visible.IsFeatured = true;
        await db.SaveChangesAsync();

        var products = new GetPublicProductsHandler(db, identity);
        var page = await products.Handle(new GetPublicProductsQuery(Slug, null, null, null, 1, 1), default);
        Assert.Equal(3, page.Total);
        Assert.Equal("Blusa floral", Assert.Single(page.Items).Name);
        var search = await products.Handle(new GetPublicProductsQuery(Slug, "reservado", null, null, 1, 24), default);
        Assert.Equal(0, search.Total);
        Assert.Empty(search.Items);
        foreach (var categoryId in new[] { parent.Id, child.Id })
        {
            var filtered = await products.Handle(new GetPublicProductsQuery(Slug, null, categoryId, null, 1, 24), default);
            Assert.Equal(0, filtered.Total);
            Assert.Empty(filtered.Items);
        }
        var featured = await new GetPublicFeaturedHandler(db, identity).Handle(new GetPublicFeaturedQuery(Slug), default);
        Assert.Equal(visible.Id, Assert.Single(featured).Id);
        var categories = await new GetPublicCategoriesHandler(db, identity).Handle(new GetPublicCategoriesQuery(Slug), default);
        Assert.DoesNotContain(categories, c => c.Id == parent.Id);
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            new GetPublicProductHandler(db, identity).Handle(new GetPublicProductQuery(Slug, reserved.Id), default));

        var adminList = await new GetProductsHandler(db, user)
            .Handle(new GetProductsQuery(null, null, null, null, 1, 100), default);
        Assert.Contains(adminList.Items, p => p.Id == reserved.Id && p.Price == 1m && p.Status == status);
        var adminDetail = await new GetProductHandler(db, user).Handle(new GetProductQuery(reserved.Id), default);
        Assert.Equal(30, Assert.Single(adminDetail.Variants).Stock);

        input.Price = 230m;
        input.Variants[0].Id = reserved.Variants[0].Id;
        await new UpdateProductHandler(db, user).Handle(new UpdateProductCommand(reserved.Id, input), default);
        var restored = await new GetPublicProductHandler(db, identity)
            .Handle(new GetPublicProductQuery(Slug, reserved.Id), default);
        Assert.Equal(230m, restored.Price);
        Assert.Equal(30, Assert.Single(restored.Variants).Stock);
    }

    [Theory]
    [InlineData(0d, null)]
    [InlineData(0.99d, null)]
    [InlineData(1.01d, null)]
    [InlineData(50d, 1d)]
    public async Task Reserva_solo_aplica_a_precio_normal_exactamente_un_peso(double price, double? discount)
    {
        using var db = CatalogsContextFactory.Create();
        using var identity = await SeedIdentityAsync((Tenant, "Mi Tienda"));
        var settings = await CatalogSettingsProvider.GetOrCreateAsync(db, identity, Tenant, default);
        var input = Product("Decant", price: Convert.ToDecimal(price),
            discountPrice: discount is { } value ? Convert.ToDecimal(value) : null);
        var created = await new CreateProductHandler(db, CatalogsContextFactory.CurrentUser())
            .Handle(new CreateProductCommand(input), default);

        var result = await new GetPublicProductsHandler(db, identity)
            .Handle(new GetPublicProductsQuery(settings.Slug, null, null, null, 1, 24), default);

        Assert.Equal(created.Id, Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Precio_de_reserva_no_permite_registrar_interes()
    {
        var (db, identity) = await SeedCatalogAsync();
        using var _ = db; using var __ = identity;
        var product = await db.Products.SingleAsync(p => p.Name == "Collar agotado");
        product.Price = 1m;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<KeyNotFoundException>(() => new CreatePublicInterestHandler(db, identity).Handle(
            new CreatePublicInterestCommand(Slug,
                new PublicInterestInput { ProductId = product.Id, CustomerPhone = "5511223344" }), default));

        Assert.Empty(await db.InterestRequests.ToListAsync());
    }

    [Fact]
    public async Task Interes_solo_se_registra_en_agotados_y_no_se_duplica()
    {
        var (db, identity) = await SeedCatalogAsync();
        using var _ = db; using var __ = identity;
        var soldOut = await db.Products.SingleAsync(p => p.Name == "Collar agotado");
        var inStock = await db.Products.SingleAsync(p => p.Name == "Blusa floral");
        var handler = new BusinessCloud.Application.Catalogs.Commands.Public.CreatePublicInterestHandler(db, identity);

        var input = new PublicInterestInput { ProductId = soldOut.Id, CustomerPhone = "5511223344", CustomerName = "Luz" };
        await handler.Handle(new BusinessCloud.Application.Catalogs.Commands.Public.CreatePublicInterestCommand(Slug, input), default);
        await handler.Handle(new BusinessCloud.Application.Catalogs.Commands.Public.CreatePublicInterestCommand(Slug, input), default);
        Assert.Single(await db.InterestRequests.ToListAsync());

        await Assert.ThrowsAsync<ArgumentException>(() => handler.Handle(
            new BusinessCloud.Application.Catalogs.Commands.Public.CreatePublicInterestCommand(Slug,
                new PublicInterestInput { ProductId = inStock.Id, CustomerPhone = "5511223344" }), default));
    }
}
