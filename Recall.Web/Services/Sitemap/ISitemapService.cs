namespace Recall.Web.Services.Sitemap;

/// <summary>
/// Reads the TheTVDB ids of the cached series and movies straight from the
/// local cache tables, for building the public sitemap. Deliberately
/// independent of <c>ITvdbSnapshotStore</c>: this only needs ids, not the
/// cached payloads, and has nothing to do with the read-through caching it owns.
/// Episodes are not listed (see <c>SitemapModel</c>).
/// </summary>
public interface ISitemapService
{
    /// <summary>
    /// The cached series and movies the sitemap lists, trimmed to
    /// <paramref name="maxEntries"/> in total: series first, then movies with
    /// the room that is left. Within each kind the most recently refreshed come
    /// first, so a trim keeps the titles the app is keeping up to date.
    /// </summary>
    Task<SitemapContent> GetCachedContentAsync(int maxEntries, CancellationToken cancellationToken = default);

    /// <summary>Up to <paramref name="limit"/> distinct cached series, most recently refreshed first.</summary>
    Task<IReadOnlyList<SitemapEntry>> GetCachedSeriesAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Up to <paramref name="limit"/> distinct cached movies, most recently refreshed first.</summary>
    Task<IReadOnlyList<SitemapEntry>> GetCachedMoviesAsync(int limit, CancellationToken cancellationToken = default);
}

/// <summary>The cached pages chosen for one sitemap, already within its size limit.</summary>
public sealed record SitemapContent(
    IReadOnlyList<SitemapEntry> Series,
    IReadOnlyList<SitemapEntry> Movies)
{
    public int Count => Series.Count + Movies.Count;
}

/// <summary>
/// One cached title for a sitemap <c>&lt;url&gt;</c> entry.
/// <paramref name="LastChangedUtc"/> is when the title's cached data last
/// changed, and becomes the entry's <c>&lt;lastmod&gt;</c>; null when that is
/// not known, and then the entry has none. Today it is never known: the cache
/// tables keep only <c>retrieved_utc</c>, the time of the last fetch, which the
/// refresh job rewrites every 12 hours (30 days for a settled title) whether or
/// not anything changed, and the cached aggregates do not keep TheTVDB's own
/// <c>lastUpdated</c>. A lastmod that moves without a change teaches search
/// engines to ignore it, so none is given rather than that one.
/// </summary>
public sealed record SitemapEntry(int TvdbId, DateTime? LastChangedUtc = null);
