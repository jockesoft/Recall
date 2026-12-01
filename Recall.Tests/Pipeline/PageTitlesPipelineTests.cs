using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Moq;
using Recall.Web.Domain.TheTvDb;

namespace Recall.Tests.Pipeline;

/// <summary>
/// What a search engine or a shared link shows of a page: its title in all
/// three places, and its structured data, where WebSite describes Recall and
/// the title's own object describes the title.
/// </summary>
[TestFixture]
public sealed class PageTitlesPipelineTests
{
    private const int SeriesId = 91, MovieId = 92, Titled = 9101, Untitled = 9102, ToBeAnnounced = 9103;
    private const string SeriesName = "Law & Order's Test";
    private const string SiteDescription =
        "Recall.nu is a free TV show tracker: follow the shows you watch, get notified when new episodes air, and build a list of favorites.";

    private RecallWebApplicationFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public void StartApplication()
    {
        _factory = new RecallWebApplicationFactory();

        _factory.TheTvDb.Setup(x => x.GetSeriesAggregateByIdAsync(SeriesId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeriesAggregate
            {
                TvdbId = SeriesId,
                Name = SeriesName,
                Slug = "law-orders-test",
                Overview = "The series overview.",
                Status = new SeriesStatus { Name = "Ended", KeepUpdated = false },
                Seasons = [new SeasonSummary { Id = 1, Number = 6, Name = "Season 6" }],
                Episodes =
                [
                    new EpisodeSummary { Id = Titled, SeasonNumber = 6, EpisodeNumber = 8, Name = "Say \"When\"", Aired = new DateOnly(2020, 1, 1) },
                    new EpisodeSummary { Id = Untitled, SeasonNumber = 6, EpisodeNumber = 9, Aired = new DateOnly(2020, 1, 8) },
                    new EpisodeSummary { Id = ToBeAnnounced, SeasonNumber = 6, EpisodeNumber = 10, Name = "TBA", Aired = new DateOnly(2020, 1, 15) }
                ]
            });
        Episode(Titled, 8, "Say \"When\"", "The episode overview.");
        Episode(Untitled, 9, null, null);
        Episode(ToBeAnnounced, 10, "TBA", null);

        _factory.TheTvDb.Setup(x => x.GetMovieAggregateByIdAsync(MovieId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MovieAggregate
            {
                TvdbId = MovieId,
                Name = "Heat",
                Slug = "heat",
                Overview = "The movie overview.",
                ReleaseDate = new DateOnly(1995, 12, 15),
                Status = new MovieStatus { Name = "Released" }
            });

        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    }

    private void Episode(int id, int number, string? name, string? overview) =>
        _factory.TheTvDb.Setup(x => x.GetEpisodeDetailsAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Episode { Id = id, SeriesId = SeriesId, SeasonNumber = 6, Number = number, Name = name, Overview = overview, Aired = "2020-01-01" });

    [OneTimeTearDown]
    public void StopApplication()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestCase("/Episodes/Details/9101", "Law & Order's Test S06E08: Say \"When\" - Recall.nu", TestName = "An episode with a title")]
    [TestCase("/Episodes/Details/9102", "Law & Order's Test S06E09 - Recall.nu", TestName = "An episode without a title")]
    [TestCase("/Episodes/Details/9103", "Law & Order's Test S06E10 - Recall.nu", TestName = "An episode titled TBA")]
    [TestCase("/Series/Details/91", "Law & Order's Test - Recall.nu", TestName = "A series")]
    [TestCase("/Movies/Details/92", "Heat (1995) - Recall.nu", TestName = "A movie")]
    public async Task TheTitle_Should_BeTheSame_InTheTab_OnOpenGraph_AndOnTwitter(string path, string expected)
    {
        var html = await PageAsync(path);

        One(html, "<title>(.*?)</title>").Should().Be(expected);
        One(html, "<meta property=\"og:title\" content=\"([^\"]*)\"").Should().Be(expected);
        One(html, "<meta name=\"twitter:title\" content=\"([^\"]*)\"").Should().Be(expected);
    }

    // ---- the heading: one text, drawn as two lines ---------------------------------

    [TestCase(Titled, "Law & Order's Test: Say \"When\"", TestName = "The heading of an episode with a title")]
    [TestCase(Untitled, "Law & Order's Test S06E09", TestName = "The heading of an episode without a title")]
    [TestCase(ToBeAnnounced, "Law & Order's Test: TBA", TestName = "The heading of an episode titled TBA: only the page's titles leave it out")]
    public async Task AnEpisodesHeading_Should_ReadAsTheSeriesAndTheEpisode(int episodeId, string expected)
    {
        HeadingText(await PageAsync($"/Episodes/Details/{episodeId}")).Should().Be(expected, "exactly, with no other space: it is what a search engine and a screen reader read");
    }

    [TestCase(Titled)]
    [TestCase(Untitled)]
    public async Task TheSeriesInTheHeading_Should_BeALinkThatWorks(int episodeId)
    {
        var html = await PageAsync($"/Episodes/Details/{episodeId}");

        var link = Regex.Match(html, "<h1[^>]*>.*?<a [^>]*href=\"([^\"]+)\"[^>]*>(.*?)</a>.*?</h1>", RegexOptions.Singleline);
        link.Success.Should().BeTrue("the heading holds the link");
        WebUtility.HtmlDecode(link.Groups[2].Value).Should().Be(SeriesName, "and the link is the series' name alone");
        link.Groups[1].Value.Should().Be($"/Series/Details/{SeriesId}");
        (await PageAsync(link.Groups[1].Value)).Should().Contain("The series overview.");
    }

    [TestCase("/Series/Details/91", "Law & Order's Test")]
    [TestCase("/Movies/Details/92", "Heat")]
    public async Task TheOtherDetailsPages_Should_KeepTheirPlainHeading(string path, string expected) =>
        One(await PageAsync(path), "<h1 class=\"tvdb-hero__title\">([^<]*)</h1>").Should().Be(expected);

    [TestCase("/Episodes/Details/9101", "TVEpisode", "The episode overview.")]
    [TestCase("/Series/Details/91", "TVSeries", "The series overview.")]
    [TestCase("/Movies/Details/92", "Movie", "The movie overview.")]
    public async Task ADetailsPage_Should_DescribeRecallAsTheWebSite_AndTheTitleAsItself(string path, string type, string overview)
    {
        var html = await PageAsync(path);

        Description(html, "WebSite").Should().Be(SiteDescription);
        Description(html, type).Should().Be(overview);
        One(html, "<meta name=\"description\" content=\"([^\"]*)\"").Should().Be(overview);
    }

    [TestCase("/")]
    [TestCase("/Privacy")]
    [TestCase("/Account/Login")]
    public async Task AnyOtherPage_Should_DescribeRecallAsTheWebSite_AndItselfInTheMetaDescription(string path)
    {
        var html = await PageAsync(path);

        Description(html, "WebSite").Should().Be(SiteDescription);
        One(html, "<meta name=\"description\" content=\"([^\"]*)\"").Should().NotBeEmpty().And.NotBe(SiteDescription, "the page has a description of its own");
    }

    private async Task<string> PageAsync(string path)
    {
        var response = await _client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>The one match on the page, as a reader sees it.</summary>
    private static string One(string html, string pattern)
    {
        var matches = Regex.Matches(html, pattern, RegexOptions.Singleline);
        matches.Count.Should().Be(1, pattern);
        return WebUtility.HtmlDecode(matches[0].Groups[1].Value);
    }

    /// <summary>The text of the page's one h1, its tags taken away and nothing else.</summary>
    private static string HeadingText(string html)
    {
        var matches = Regex.Matches(html, "<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline);
        matches.Count.Should().Be(1, "a page has one h1");
        return WebUtility.HtmlDecode(Regex.Replace(matches[0].Groups[1].Value, "<[^>]+>", ""));
    }

    /// <summary>The description of the page's one JSON-LD object of the type.</summary>
    private static string? Description(string html, string type)
    {
        // Razor writes the + of application/ld+json as an entity.
        var objects = Regex.Matches(html, "<script type=\"application/ld(?:\\+|&#x2B;)json\">(.*?)</script>", RegexOptions.Singleline)
            .Select(m => JsonDocument.Parse(m.Groups[1].Value).RootElement)
            .Where(o => o.GetProperty("@type").GetString() == type)
            .ToList();

        objects.Should().ContainSingle(because: type);
        return objects[0].GetProperty("description").GetString();
    }
}
