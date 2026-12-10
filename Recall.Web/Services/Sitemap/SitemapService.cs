using Microsoft.EntityFrameworkCore;
using Recall.Web.Infrastructure.Persistence;

namespace Recall.Web.Services.Sitemap;

public sealed class SitemapService(IDbContextFactory<AppDbContext> dbContextFactory) : ISitemapService
{
    // Each query opens its own DbContext via the factory, so queries can run
    // in parallel (same rule as the TVDB/OMDb snapshot stores).

    public async Task<SitemapContent> GetCachedContentAsync(int maxEntries, CancellationToken cancellationToken = default)
    {
        var room = Math.Max(0, maxEntries);

        // Both asked for the full allowance up front so they can run together;
        // movies are trimmed afterwards to what series left over.
        var seriesTask = GetCachedSeriesAsync(room, cancellationToken);
        var moviesTask = GetCachedMoviesAsync(room, cancellationToken);
        await Task.WhenAll(seriesTask, moviesTask);

        var series = seriesTask.Result;
        room -= series.Count;

        var movies = moviesTask.Result.Count <= room
            ? moviesTask.Result
            : moviesTask.Result.Take(room).ToList();

        return new SitemapContent(series, movies);
    }

    // retrieved_utc orders the rows (the most recently refreshed first, for a
    // trim) but is not given as the entry's change time: it is the time of the
    // last fetch, not of the last change (SitemapEntry).

    public async Task<IReadOnlyList<SitemapEntry>> GetCachedSeriesAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
            return [];

        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var ids = await dbContext.CachedSeriesAggregates
            .AsNoTracking()
            .GroupBy(x => x.TvdbId)
            .Select(g => new { TvdbId = g.Key, RetrievedUtc = g.Max(x => x.RetrievedUtc) })
            .OrderByDescending(x => x.RetrievedUtc)
            .ThenBy(x => x.TvdbId)
            .Take(limit)
            .Select(x => x.TvdbId)
            .ToListAsync(cancellationToken);

        return ids.Select(id => new SitemapEntry(id)).ToList();
    }

    public async Task<IReadOnlyList<SitemapEntry>> GetCachedMoviesAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
            return [];

        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var ids = await dbContext.CachedMovieAggregates
            .AsNoTracking()
            .GroupBy(x => x.TvdbId)
            .Select(g => new { TvdbId = g.Key, RetrievedUtc = g.Max(x => x.RetrievedUtc) })
            .OrderByDescending(x => x.RetrievedUtc)
            .ThenBy(x => x.TvdbId)
            .Take(limit)
            .Select(x => x.TvdbId)
            .ToListAsync(cancellationToken);

        return ids.Select(id => new SitemapEntry(id)).ToList();
    }
}
