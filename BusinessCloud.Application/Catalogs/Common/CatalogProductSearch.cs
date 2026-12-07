using System.Text.RegularExpressions;
using BusinessCloud.Domain.Catalogs.Entities;

namespace BusinessCloud.Application.Catalogs.Common;

public static class CatalogProductSearch
{
    // Los limites entre letras y numeros hacen equivalentes "9pm" y "9 pm".
    private static readonly Regex Separators = new(
        @"\s+|(?<=\p{L})(?=\p{N})|(?<=\p{N})(?=\p{L})",
        RegexOptions.Compiled);

    public static IQueryable<CatProduct> Apply(
        IQueryable<CatProduct> query, string? search, IReadOnlyCollection<CatCategory>? categories = null)
    {
        if (string.IsNullOrWhiteSpace(search)) return query;

        var terms = Separators.Split(search.Trim().ToLowerInvariant())
            .Where(term => term.Length > 0).Distinct();
        foreach (var term in terms)
        {
            var categoryIds = categories?
                .Where(c => c.Name.ToLowerInvariant().Replace(" ", string.Empty).Contains(term))
                .Select(c => c.Id).ToArray() ?? [];
            query = query.Where(p => p.Name.ToLower().Replace(" ", string.Empty).Contains(term)
                || (p.Description != null && p.Description.ToLower().Replace(" ", string.Empty).Contains(term))
                || (p.CategoryId != null && categoryIds.Contains(p.CategoryId.Value))
                || p.AdditionalCategories.Any(c => c.TenantId == p.TenantId && categoryIds.Contains(c.CategoryId)));
        }

        return query;
    }
}
