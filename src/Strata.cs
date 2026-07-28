using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Cistern;

namespace Strata;

public sealed record Pagination(int Page = 1, int PageSize = 20)
{
    public const int MaxPageSize = 100;
    public int Offset => (Page - 1) * PageSize;
}

public sealed record SearchPage(long Total, IReadOnlyList<SearchHit> Hits, int Page, int PageSize)
{
    public int TotalPages => PageSize <= 0 ? 0 : (int)((Total + PageSize - 1) / PageSize);
    public bool HasNext => Page < TotalPages;
}

/// <summary>
/// The read side of Cistern. Deliberately domain-blind: it knows collections, a query language, filters and pages — nothing about what the documents mean, and nothing
/// about relevance presentation (facets, highlighting), which belong to consumers such as Compass.
/// </summary>
public interface IStrata
{
    /// <summary>
    /// Searches one tenant's collection. <paramref name="query"/> is the Strata query language (see <see cref="QueryDsl"/>); null/blank matches everything.
    /// Order: <paramref name="sort"/> if given, else relevance (when there is a text query) or newest-indexed.
    /// </summary>
    /// <exception cref="QuerySyntaxException"/><exception cref="InvalidQueryException"/><exception cref="UnknownCollectionException"/>
    Task<SearchPage> SearchAsync(string tenantId, string collection, string? query, IReadOnlyList<SearchFilter>? filters = null, Pagination? pagination = null,
        IReadOnlyList<SortSpec>? sort = null, CancellationToken cancellationToken = default);

    Task<IndexDocument?> GetAsync(string tenantId, string collection, string documentId, CancellationToken cancellationToken = default);

    Task<long> CountAsync(string tenantId, string collection, CancellationToken cancellationToken = default);
}

internal sealed class StrataService(ISearchBackend backend, ICollectionRegistry collections) : IStrata
{
    public async Task<SearchPage> SearchAsync(string tenantId, string collection, string? query, IReadOnlyList<SearchFilter>? filters = null, Pagination? pagination = null,
        IReadOnlyList<SortSpec>? sort = null, CancellationToken ct = default)
    {
        var page = pagination ?? new Pagination();
        if (page.Page < 1) throw new InvalidQueryException("Page must be >= 1.");
        if (page.PageSize is < 1 or > Pagination.MaxPageSize) throw new InvalidQueryException($"PageSize must be 1-{Pagination.MaxPageSize}.");

        var def = collections.Get(collection);
        var request = new SearchRequest(tenantId, collection)
        {
            Query = QueryDsl.Parse(query), Filters = filters ?? [], Sort = sort ?? [], Offset = page.Offset, Limit = page.PageSize,
        };
        var result = await backend.SearchAsync(request, def, ct);
        return new SearchPage(result.Total, result.Hits, page.Page, page.PageSize);
    }

    public Task<IndexDocument?> GetAsync(string tenantId, string collection, string id, CancellationToken ct = default)
    {
        collections.Get(collection);
        return backend.GetAsync(tenantId, collection, id, ct);
    }

    public Task<long> CountAsync(string tenantId, string collection, CancellationToken ct = default)
    {
        collections.Get(collection);
        return backend.CountAsync(tenantId, collection, ct);
    }
}

public static class ServiceCollectionExtensions
{
    /// <summary>Registers <see cref="IStrata"/>. Requires Cistern (<c>AddCistern</c>) for the collections and the backing store.</summary>
    public static IServiceCollection AddStrata(this IServiceCollection services)
    {
        services.TryAddSingleton<IStrata, StrataService>();
        return services;
    }
}
