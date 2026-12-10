using System.Net;
using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Recall.Tests.TestSupport.Sitemap;
using Recall.Web.Infrastructure.Persistence;
using Recall.Web.Infrastructure.Persistence.Entities;
using Recall.Web.Pages;

namespace Recall.Tests.Pipeline;

/// <summary>
/// sitemap.xml through the real app and the real <c>SitemapService</c>, on
/// cache tables that hold series (one in two languages), movies and episodes:
/// the landing page, Privacy and every cached Series and Movie Details page,
/// once each; no Episode page, no query string, nothing that needs sign-in;
/// no lastmod, since the cache stores no change time; valid against the
/// sitemap schema.
/// </summary>
[TestFixture]
public sealed class SitemapPipelineTests
{
    private static readonly XNamespace Ns = SitemapModel.Ns;
    private static readonly int[] SeriesIds = [81189, 121361, 366524];
    private static readonly int[] MovieIds = [287533, 79];
    private static readonly int[] EpisodeIds = [349232, 4361849, 10504207];

    private RecallWebApplicationFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task StartApplicationAsync()
    {
        _factory = new RecallWebApplicationFactory();
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;

        db.CachedSeriesAggregates.AddRange(SeriesIds.Select((id, i) =>
            new CachedSeriesAggregateEntity { TvdbId = id, Language = "eng", Name = $"Series {id}", Payload = "{}", RetrievedUtc = now.AddHours(-i) }));
        // The same series in a second language is still one address.
        db.CachedSeriesAggregates.Add(
            new CachedSeriesAggregateEntity { TvdbId = SeriesIds[0], Language = "swe", Name = "Serie", Payload = "{}", RetrievedUtc = now });
        db.CachedMovieAggregates.AddRange(MovieIds.Select((id, i) =>
            new CachedMovieAggregateEntity { TvdbId = id, Language = "eng", Name = $"Movie {id}", Payload = "{}", RetrievedUtc = now.AddHours(-i) }));
        db.CachedEpisodesExtended.AddRange(EpisodeIds.Select((id, i) =>
            new CachedEpisodeExtendedEntity { EpisodeTvdbId = id, Name = $"Episode {id}", Payload = "{}", RetrievedUtc = now.AddMinutes(-i) }));
        await db.SaveChangesAsync();
    }

    [OneTimeTearDown]
    public void StopApplication()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<(string Xml, IReadOnlyList<XElement> Urls)> SitemapAsync()
    {
        using var response = await _client.GetAsync("/sitemap.xml");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");

        var xml = await response.Content.ReadAsStringAsync();
        return (xml, XDocument.Parse(xml).Root!.Elements(Ns + "url").ToList());
    }

    [Test]
    public async Task TheSitemap_Should_ListTheLandingPage_Privacy_AndEveryCachedSeriesAndMovie_OnceEach()
    {
        var (_, urls) = await SitemapAsync();

        var locs = urls.Select(u => u.Element(Ns + "loc")!.Value).ToList();
        locs.Should().OnlyHaveUniqueItems();
        locs.Should().BeEquivalentTo(
            new[] { "https://recall.nu/", "https://recall.nu/Privacy" }
                .Concat(SeriesIds.Select(id => $"https://recall.nu/Series/Details/{id}"))
                .Concat(MovieIds.Select(id => $"https://recall.nu/Movies/Details/{id}")));
    }

    [Test]
    public async Task TheSitemap_Should_HaveNoEpisodePage_NoQueryString_AndNothingThatNeedsSignIn()
    {
        var (_, urls) = await SitemapAsync();

        var paths = urls.Select(u => new Uri(u.Element(Ns + "loc")!.Value)).ToList();
        paths.Should().OnlyContain(u => u.Scheme == "https" && u.Host == "recall.nu");
        paths.Should().OnlyContain(u => u.Query == "" && u.Fragment == "", "no season or other variant of a page");
        paths.Select(u => u.AbsolutePath).Should().NotContain(p =>
            p.StartsWith("/Episodes/") || p.StartsWith("/Discover") || p.StartsWith("/Account") || p.StartsWith("/Admin")
            || p.StartsWith("/Dashboard") || p.StartsWith("/Library") || p.StartsWith("/Search") || p.StartsWith("/Status"));
        paths.Select(u => u.AbsolutePath).Should().OnlyContain(p =>
            p == "/" || p == "/Privacy" || p.StartsWith("/Series/Details/") || p.StartsWith("/Movies/Details/"));
    }

    [Test]
    public async Task NoEntry_Should_HaveALastmod_WhileTheCacheStoresOnlyWhenItLastFetched()
    {
        var (_, urls) = await SitemapAsync();

        urls.Should().NotBeEmpty().And.OnlyContain(u => u.Element(Ns + "lastmod") == null);
    }

    [Test]
    public async Task TheSitemap_Should_BeValidAgainstTheSitemapSchema()
    {
        var (xml, _) = await SitemapAsync();

        SitemapSchema.Problems(xml).Should().BeEmpty();
    }

    [Test]
    public async Task Discover_Should_NeedSignIn_WhichIsWhyItIsLeftOut()
    {
        using var response = await _client.GetAsync("/Discover");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Contain("/Account/Login");
    }

    [TestCase("/")]
    [TestCase("/Privacy")]
    public async Task EachStaticPageListed_Should_BeIndexable(string path)
    {
        var html = await _client.GetStringAsync(path);

        html.Should().Contain("<meta name=\"robots\" content=\"index, follow\" />");
    }

    [Test]
    public async Task RobotsTxt_Should_StillPointAtTheSitemap_AndBlockNothing()
    {
        var robots = await _client.GetStringAsync("/robots.txt");

        robots.Should().Contain("Sitemap: https://recall.nu/sitemap.xml").And.NotContain("Disallow: /");
    }
}
