using BusinessCloud.Application.Catalogs.Common;
using BusinessCloud.Application.Catalogs.Dtos;
using BusinessCloud.Application.Common.Interfaces;
using BusinessCloud.Domain.Catalogs.Entities;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BusinessCloud.Application.Catalogs.Queries.Public;

public record GetPublicStoreQuery(string Slug) : IRequest<PublicStoreDto>;
public record GetPublicCategoriesQuery(string Slug) : IRequest<IReadOnlyList<PublicCategoryDto>>;
public record GetPublicProductsQuery(string Slug, string? Search, int? CategoryId, bool? Featured, int Page, int PageSize,
    bool NewestFirst = true, IReadOnlyList<string>? Sizes = null, decimal? MinPrice = null, decimal? MaxPrice = null)
    : IRequest<PagedResult<PublicProductListDto>>;
public record GetPublicSizesQuery(string Slug, string? Search = null, int? CategoryId = null,
    decimal? MinPrice = null, decimal? MaxPrice = null) : IRequest<IReadOnlyList<string>>;
public record GetPublicFeaturedQuery(string Slug) : IRequest<IReadOnlyList<PublicProductListDto>>;
public record GetPublicProductQuery(string Slug, int ProductId) : IRequest<PublicProductDto>;

internal static class PublicCatalogData
{
    /// <summary>Categorías visibles cuyos ancestros también son visibles, hasta el tercer nivel.</summary>
    public static async Task<List<CatCategory>> VisibleCategoriesAsync(
        ICatalogsDbContext db, string tenantId, CancellationToken ct)
    {
        var all = await db.Categories.IgnoreQueryFilters()
            .Where(c => c.TenantId == tenantId && c.IsVisible)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Id)
            .ToListAsync(ct);
        var visible = all.Where(c => c.ParentId == null).Select(c => c.Id).ToHashSet();
        for (var level = 2; level <= 3; level++)
        {
            var children = all.Where(c => c.ParentId is { } parent && visible.Contains(parent))
                .Select(c => c.Id).ToList();
            visible.UnionWith(children);
        }
        return all.Where(c => visible.Contains(c.Id)).ToList();
    }

    public static async Task<HashSet<int>> VisibleCategoryIdsAsync(
        ICatalogsDbContext db, string tenantId, CancellationToken ct) =>
        (await VisibleCategoriesAsync(db, tenantId, ct)).Select(c => c.Id).ToHashSet();

    public static IQueryable<CatProduct> VisibleProducts(
        ICatalogsDbContext db, string tenantId, IReadOnlyCollection<int> visibleCategoryIds) =>
        db.Products.IgnoreQueryFilters().Where(p =>
            p.TenantId == tenantId && !p.IsDeleted && p.Status != CatProductStatus.Hidden
            && p.Price != CatProduct.ReservedPrice
            && (p.CategoryId == null || visibleCategoryIds.Contains(p.CategoryId.Value)
                || p.AdditionalCategories.Any(c => c.TenantId == tenantId && visibleCategoryIds.Contains(c.CategoryId))));

    public static IQueryable<CatProduct> FilterProducts(
        IQueryable<CatProduct> query, IReadOnlyCollection<CatCategory> categories,
        string? search, int? categoryId, decimal? minPrice, decimal? maxPrice)
    {
        if (minPrice is < 0m || maxPrice is < 0m)
            throw new ArgumentException("Los precios deben ser mayores o iguales a cero.");
        if (minPrice is { } min && maxPrice is { } max && min > max)
            throw new ArgumentException("El precio mínimo no puede ser mayor que el máximo.");

        if (categoryId is { } selected)
        {
            var ids = categories.Where(c => c.Id == selected).Select(c => c.Id).ToHashSet();
            for (var level = 2; level <= 3; level++)
            {
                var children = categories.Where(c => c.ParentId is { } parent && ids.Contains(parent))
                    .Select(c => c.Id).ToList();
                ids.UnionWith(children);
            }
            query = query.Where(p => (p.CategoryId != null && ids.Contains(p.CategoryId.Value))
                || p.AdditionalCategories.Any(c => c.TenantId == p.TenantId && ids.Contains(c.CategoryId)));
        }
        if (minPrice is { } minimum)
            query = query.Where(p => (p.DiscountPrice ?? p.Price) >= minimum);
        if (maxPrice is { } maximum)
            query = query.Where(p => (p.DiscountPrice ?? p.Price) <= maximum);

        return CatalogProductSearch.Apply(query, search, categories);
    }
}

public class GetPublicStoreHandler(ICatalogsDbContext db, IIdentityDbContext identity)
    : IRequestHandler<GetPublicStoreQuery, PublicStoreDto>
{
    public async Task<PublicStoreDto> Handle(GetPublicStoreQuery request, CancellationToken ct)
    {
        var settings = await PublicCatalogResolver.ResolveAsync(db, identity, request.Slug, ct);
        var categories = await PublicCatalogData.VisibleCategoriesAsync(db, settings.TenantId, ct);
        var visibleIds = categories.Select(c => c.Id).ToHashSet();

        var banners = await db.Banners.IgnoreQueryFilters()
            .Where(b => b.TenantId == settings.TenantId && b.IsActive)
            .OrderBy(b => b.SortOrder).ThenBy(b => b.Id)
            .ToListAsync(ct);

        var promo = new[] { settings.PromoCategory1Id, settings.PromoCategory2Id }
            .Where(id => id.HasValue && visibleIds.Contains(id.Value))
            .Select(id => categories.First(c => c.Id == id!.Value))
            .Select(c => new PublicPromoCategoryDto(c.Id, c.Name, c.ImageUrl))
            .ToList();

        return new PublicStoreDto(
            settings.PublicName, settings.Slug, settings.LogoUrl, settings.PrimaryColor, settings.Phone,
            settings.Whatsapp, settings.Currency,
            string.IsNullOrWhiteSpace(settings.OrderDisclaimer)
                ? CatalogText.DefaultDisclaimer(settings.PublicName)
                : settings.OrderDisclaimer,
            banners.Select(b => new PublicBannerDto(
                b.Id, b.ImageUrl, b.Title,
                b.LinkCategoryId is { } link && visibleIds.Contains(link) ? link : null)).ToList(),
            new PublicPromoPanelDto(settings.PromoPanelEnabled && promo.Count == 2, promo),
            settings.TitleFont.ToString(), settings.TitleColor);
    }
}

public class GetPublicCategoriesHandler(ICatalogsDbContext db, IIdentityDbContext identity)
    : IRequestHandler<GetPublicCategoriesQuery, IReadOnlyList<PublicCategoryDto>>
{
    public async Task<IReadOnlyList<PublicCategoryDto>> Handle(GetPublicCategoriesQuery request, CancellationToken ct)
    {
        var settings = await PublicCatalogResolver.ResolveAsync(db, identity, request.Slug, ct);
        var categories = await PublicCatalogData.VisibleCategoriesAsync(db, settings.TenantId, ct);
        var visibleIds = categories.Select(c => c.Id).ToList();

        var products = PublicCatalogData.VisibleProducts(db, settings.TenantId, visibleIds);
        var populatedIds = (await db.Categories.IgnoreQueryFilters()
            .Where(c => c.TenantId == settings.TenantId && visibleIds.Contains(c.Id)
                && products.Any(p => p.CategoryId == c.Id || p.AdditionalCategories.Any(
                    link => link.TenantId == settings.TenantId && link.CategoryId == c.Id)))
            .Select(c => c.Id).ToListAsync(ct)).ToHashSet();

        IReadOnlyList<PublicChildCategoryDto> ChildrenOf(int parentId) =>
            categories.Where(c => c.ParentId == parentId)
                .Select(c => new PublicChildCategoryDto(c.Id, c.Name, c.ImageUrl) { Children = ChildrenOf(c.Id) })
                .Where(c => populatedIds.Contains(c.Id) || c.Children.Count > 0).ToList();

        var result = new List<PublicCategoryDto>();
        foreach (var root in categories.Where(c => c.ParentId == null))
        {
            var children = ChildrenOf(root.Id);

            if (populatedIds.Contains(root.Id) || children.Count > 0)
                result.Add(new PublicCategoryDto(root.Id, root.Name, root.ImageUrl, children));
        }
        return result;
    }
}

public class GetPublicProductsHandler(ICatalogsDbContext db, IIdentityDbContext identity)
    : IRequestHandler<GetPublicProductsQuery, PagedResult<PublicProductListDto>>
{
    public async Task<PagedResult<PublicProductListDto>> Handle(GetPublicProductsQuery request, CancellationToken ct)
    {
        var settings = await PublicCatalogResolver.ResolveAsync(db, identity, request.Slug, ct);
        var tenantId = settings.TenantId;
        var page = Math.Max(1, request.Page);
        var pageSize = Math.Clamp(request.PageSize <= 0 ? 24 : request.PageSize, 1, 60);

        var categories = await PublicCatalogData.VisibleCategoriesAsync(db, tenantId, ct);
        var visibleIds = categories.Select(c => c.Id).ToList();
        var query = PublicCatalogData.FilterProducts(
            PublicCatalogData.VisibleProducts(db, tenantId, visibleIds), categories,
            request.Search, request.CategoryId, request.MinPrice, request.MaxPrice);

        if (request.Featured == true)
            query = query.Where(p => p.IsFeatured);

        var sizes = (request.Sizes ?? []).Where(size => !string.IsNullOrWhiteSpace(size))
            .Select(size => size.Trim()).Distinct().ToArray();
        if (sizes.Length > 0)
        {
            query = query.Where(p => p.Status != CatProductStatus.SoldOut
                && p.Variants.Any(v => v.TenantId == tenantId && v.IsActive && v.Stock > 0
                    && v.Size != null && sizes.Contains(v.Size.Trim())));
        }

        var total = await query.CountAsync(ct);
        var ordered = request.NewestFirst
            ? query.OrderByDescending(p => p.UpdatedAt ?? p.CreatedAt)
                .ThenByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id)
            : query.OrderBy(p => p.Name).ThenBy(p => p.Id);
        var products = await ordered.Include(p => p.Images).Include(p => p.Variants)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(ct);

        var names = categories.ToDictionary(c => c.Id, c => c.Name);
        var items = products
            .Select(p => CatalogMappers.ToPublicListDto(p, p.CategoryId is { } id ? names.GetValueOrDefault(id) : null))
            .ToList();
        return new PagedResult<PublicProductListDto>(items, total, page, pageSize);
    }
}

public class GetPublicSizesHandler(ICatalogsDbContext db, IIdentityDbContext identity)
    : IRequestHandler<GetPublicSizesQuery, IReadOnlyList<string>>
{
    public async Task<IReadOnlyList<string>> Handle(GetPublicSizesQuery request, CancellationToken ct)
    {
        var settings = await PublicCatalogResolver.ResolveAsync(db, identity, request.Slug, ct);
        var categories = await PublicCatalogData.VisibleCategoriesAsync(db, settings.TenantId, ct);
        var query = PublicCatalogData.FilterProducts(
            PublicCatalogData.VisibleProducts(db, settings.TenantId, categories.Select(c => c.Id).ToList()),
            categories, request.Search, request.CategoryId, request.MinPrice, request.MaxPrice);
        return await query.Where(p => p.Status != CatProductStatus.SoldOut)
            .SelectMany(p => p.Variants.Where(v => v.TenantId == settings.TenantId && v.IsActive && v.Stock > 0
                && v.Size != null && v.Size.Trim() != string.Empty))
            .Select(v => v.Size!.Trim()).Distinct().OrderBy(size => size).ToListAsync(ct);
    }
}

public class GetPublicFeaturedHandler(ICatalogsDbContext db, IIdentityDbContext identity)
    : IRequestHandler<GetPublicFeaturedQuery, IReadOnlyList<PublicProductListDto>>
{
    public async Task<IReadOnlyList<PublicProductListDto>> Handle(GetPublicFeaturedQuery request, CancellationToken ct)
    {
        var settings = await PublicCatalogResolver.ResolveAsync(db, identity, request.Slug, ct);
        var categories = await PublicCatalogData.VisibleCategoriesAsync(db, settings.TenantId, ct);
        var products = await PublicCatalogData
            .VisibleProducts(db, settings.TenantId, categories.Select(c => c.Id).ToList())
            .Where(p => p.IsFeatured)
            .Include(p => p.Images).Include(p => p.Variants)
            .OrderBy(p => p.Name).ThenBy(p => p.Id)
            .Take(12).ToListAsync(ct);

        var names = categories.ToDictionary(c => c.Id, c => c.Name);
        return products
            .Select(p => CatalogMappers.ToPublicListDto(p, p.CategoryId is { } id ? names.GetValueOrDefault(id) : null))
            .ToList();
    }
}

public class GetPublicProductHandler(ICatalogsDbContext db, IIdentityDbContext identity)
    : IRequestHandler<GetPublicProductQuery, PublicProductDto>
{
    public async Task<PublicProductDto> Handle(GetPublicProductQuery request, CancellationToken ct)
    {
        var settings = await PublicCatalogResolver.ResolveAsync(db, identity, request.Slug, ct);
        var categories = await PublicCatalogData.VisibleCategoriesAsync(db, settings.TenantId, ct);

        var product = await PublicCatalogData
            .VisibleProducts(db, settings.TenantId, categories.Select(c => c.Id).ToList())
            .Include(p => p.Images).Include(p => p.Variants).Include(p => p.AdditionalCategories)
            .FirstOrDefaultAsync(p => p.Id == request.ProductId, ct)
            ?? throw new KeyNotFoundException("El producto no está disponible.");

        var assignedIds = product.AdditionalCategories.Where(c => c.TenantId == settings.TenantId)
            .Select(c => c.CategoryId).ToHashSet();
        var assignedCategories = categories.Where(c => c.Id == product.CategoryId || assignedIds.Contains(c.Id))
            .OrderByDescending(c => c.Id == product.CategoryId).ThenBy(c => c.SortOrder).ThenBy(c => c.Id)
            .Select(c => new ProductCategoryDto(c.Id, c.Name)).ToList();
        var primary = assignedCategories.FirstOrDefault();
        var forcedSoldOut = product.Status == CatProductStatus.SoldOut;

        return new PublicProductDto(
            product.Id, product.Name, product.Description, product.Price, primary?.Id, primary?.Name,
            product.IsSoldOut,
            product.Images.OrderBy(i => i.SortOrder).ThenBy(i => i.Id).Select(i => new PublicImageDto(i.Id, i.Url)).ToList(),
            product.Variants.Where(v => v.IsActive).OrderBy(v => v.Id)
                .Select(v => new PublicVariantDto(v.Id, v.Size, v.Color, v.Stock, v.Stock > 0 && !forcedSoldOut)).ToList(),
            product.DiscountPrice)
        {
            Categories = assignedCategories,
        };
    }
}
