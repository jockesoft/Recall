using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using AwesomeAssertions;
using Recall.Web.Infrastructure.Persistence;
using Recall.Web.Infrastructure.Persistence.Entities;
using Recall.Web.Services.Sitemap;

namespace Recall.Tests.Services.Sitemap;

[TestFixture]
public sealed class SitemapServiceTests
{
    private SqliteConnection _connection = null!;
    private DbContextOptions<AppDbContext> _dbOptions = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();

        _dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        await using var db = new AppDbContext(_dbOptions);
        await db.Database.EnsureCreatedAsync();
    }

    [TearDown]
    public async Task TearDownAsync() => await _connection.DisposeAsync();

    private SitemapService NewService() => new(new Factory(_dbOptions));

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    [Test]
    public async Task GetCachedSeriesAsync_Should_ReturnEmpty_WhenNothingCached()
    {
        (await NewService().GetCachedSeriesAsync(limit: 100)).Should().BeEmpty();
    }

    [Test]
    public async Task GetCachedSeriesAsync_Should_DedupeByTvdbId_OrderingByTheLatestRetrievedUtc()
    {
        var now = DateTime.UtcNow;

        await using (var db = new AppDbContext(_dbOptions))
        {
            db.CachedSeriesAggregates.AddRange(
                new CachedSeriesAggregateEntity { TvdbId = 1, Language = "eng", Name = "A", Payload = "{}", RetrievedUtc = now.AddDays(-5) },
                new CachedSeriesAggregateEntity { TvdbId = 1, Language = "spa", Name = "A", Payload = "{}", RetrievedUtc = now },
                new CachedSeriesAggregateEntity { TvdbId = 2, Language = "eng", Name = "B", Payload = "{}", RetrievedUtc = now.AddDays(-1) });
            await db.SaveChangesAsync();
        }

        var result = await NewService().GetCachedSeriesAsync(limit: 100);

        // Series 1's newest row (Spanish, now) beats series 2's (a day ago).
        result.Select(e => e.TvdbId).Should().Equal(1, 2);
    }

    [Test]
    public async Task GetCachedMoviesAsync_Should_ReturnOneEntryPerMovie()
    {
        var now = DateTime.UtcNow;

        await using (var db = new AppDbContext(_dbOptions))
        {
            db.CachedMovieAggregates.Add(
                new CachedMovieAggregateEntity { TvdbId = 287533, Language = "eng", Name = "Oppenheimer", Payload = "{}", RetrievedUtc = now });
            await db.SaveChangesAsync();
        }

        var result = await NewService().GetCachedMoviesAsync(limit: 100);

        result.Should().ContainSingle().Which.TvdbId.Should().Be(287533);
    }

    [Test]
    public async Task Entries_Should_CarryNoChangeTime_BecauseTheRetrievalTimeIsNotOne()
    {
        // retrieved_utc is rewritten by every refresh whether or not anything
        // changed, so it is never offered as the sitemap's lastmod.
        await SeedAsync(series: 2, movies: 2, episodes: 0);

        var content = await NewService().GetCachedContentAsync(maxEntries: 100);

        content.Series.Should().OnlyContain(e => e.LastChangedUtc == null);
        content.Movies.Should().OnlyContain(e => e.LastChangedUtc == null);
    }

    private async Task SeedAsync(int series, int movies, int episodes)
    {
        // Lower ids are the most recently refreshed, in every table.
        var now = DateTime.UtcNow;

        await using var db = new AppDbContext(_dbOptions);
        db.CachedSeriesAggregates.AddRange(Enumerable.Range(1, series).Select(i =>
            new CachedSeriesAggregateEntity { TvdbId = i, Language = "eng", Name = $"S{i}", Payload = "{}", RetrievedUtc = now.AddHours(-i) }));
        db.CachedMovieAggregates.AddRange(Enumerable.Range(1, movies).Select(i =>
            new CachedMovieAggregateEntity { TvdbId = i, Language = "eng", Name = $"M{i}", Payload = "{}", RetrievedUtc = now.AddHours(-i) }));
        db.CachedEpisodesExtended.AddRange(Enumerable.Range(1, episodes).Select(i =>
            new CachedEpisodeExtendedEntity { EpisodeTvdbId = 1000 + i, Name = $"E{i}", Payload = "{}", RetrievedUtc = now.AddHours(-i) }));
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task GetCachedContentAsync_Should_ReturnEverySeriesAndMovie_AndNoEpisodes_WhenItFits()
    {
        await SeedAsync(series: 3, movies: 2, episodes: 4);

        var content = await NewService().GetCachedContentAsync(maxEntries: 100);

        content.Series.Select(e => e.TvdbId).Should().Equal(1, 2, 3);
        content.Movies.Select(e => e.TvdbId).Should().Equal(1, 2);
        content.Count.Should().Be(5, "cached episodes are not sitemap entries");
    }

    [Test]
    public async Task GetCachedContentAsync_Should_PutSeriesBeforeMovies_WhenNotAllFit()
    {
        await SeedAsync(series: 3, movies: 4, episodes: 10);

        var content = await NewService().GetCachedContentAsync(maxEntries: 5);

        content.Series.Should().HaveCount(3);
        content.Movies.Select(e => e.TvdbId).Should().Equal(1, 2);

        var tighter = await NewService().GetCachedContentAsync(maxEntries: 2);

        tighter.Series.Select(e => e.TvdbId).Should().Equal(1, 2);
        tighter.Movies.Should().BeEmpty();
        tighter.Count.Should().Be(2);
    }

    [Test]
    public async Task GetCachedContentAsync_Should_NeverExceedTheLimit_AndCopeWithZeroOrLess()
    {
        await SeedAsync(series: 3, movies: 2, episodes: 10);

        (await NewService().GetCachedContentAsync(maxEntries: 0)).Count.Should().Be(0);
        (await NewService().GetCachedContentAsync(maxEntries: -5)).Count.Should().Be(0);

        for (var max = 1; max <= 7; max++)
            (await NewService().GetCachedContentAsync(max)).Count.Should().Be(Math.Min(max, 5));
    }

    [Test]
    public async Task EachKind_Should_BeOrderedMostRecentlyRefreshedFirst_AndHonorItsLimit()
    {
        await SeedAsync(series: 5, movies: 5, episodes: 0);
        var service = NewService();

        (await service.GetCachedSeriesAsync(limit: 3)).Select(e => e.TvdbId).Should().Equal(1, 2, 3);
        (await service.GetCachedMoviesAsync(limit: 3)).Select(e => e.TvdbId).Should().Equal(1, 2, 3);
    }
}
