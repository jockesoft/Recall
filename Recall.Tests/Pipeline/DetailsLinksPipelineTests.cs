using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Recall.Web.Domain.TheTvDb;
using Recall.Web.Infrastructure.Persistence.TvdbCache;
using Recall.Web.Services;
using Recall.Web.Services.External.Omdb;

namespace Recall.Tests.Pipeline;

/// <summary>
/// What a search engine can follow from the three Details pages: nothing
/// relative to the page itself. Rendered as a visitor through the real
/// TheTVDB service over cached rows as TheTVDB's data really is, where a
/// movie's credits link to people by a bare slug ("261868-lorenzo-lamas"):
/// until 2026-12 those were the links themselves, and crawlers asked for
/// /Movies/Details/261868-lorenzo-lamas. Rows cached then still hold them.
/// </summary>
[TestFixture]
public sealed class DetailsLinksPipelineTests
{
    private const int SeriesId = 81, MovieId = 82, EpisodeId = 8102;
    private const string Slug = "261868-lorenzo-lamas";

    private RecallWebApplicationFactory _baseFactory = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task StartApplicationAsync()
    {
        // Both external clients strict: rendering these pages must ask neither for anything.
        _baseFactory = new RecallWebApplicationFactory(strictTheTvDb: true);
        _factory = _baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddScoped<ITheTvDbService, TheTvDbService>();
            services.AddScoped(_ => new Mock<IOmdbApiClient>(MockBehavior.Strict).Object);
        }));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ITvdbSnapshotStore>();

        await store.SaveSeriesAggregateAsync(new SeriesAggregate
        {
            TvdbId = SeriesId,
            Name = "Links Test Series",
            Slug = "links-test-series",
            Overview = "A series.",
            ImageUrl = "/banners/posters/81-1.jpg",
            BackgroundUrl = "/banners/fanart/81-1_t.jpg",
            FirstAired = new DateOnly(2020, 1, 1),
            Status = new SeriesStatus { Name = "Ended", KeepUpdated = false },
            Genres = ["Drama"],
            RemoteIds = [],
            Seasons = [new SeasonSummary { Id = 1, Number = 1, Name = "Season 1" }],
            Episodes =
            [
                new EpisodeSummary { Id = 8101, SeasonNumber = 1, EpisodeNumber = 1, Name = "One", Aired = new DateOnly(2020, 1, 1), Image = "/banners/episodes/8101.jpg" },
                new EpisodeSummary { Id = EpisodeId, SeasonNumber = 1, EpisodeNumber = 2, Name = "Two", Aired = new DateOnly(2020, 1, 8), Image = "banners/episodes/8102.jpg" },
                new EpisodeSummary { Id = 8103, SeasonNumber = 1, EpisodeNumber = 3, Name = "Three", Aired = new DateOnly(2020, 1, 15) }
            ],
            Characters = People()
        }, "eng");
        await store.SaveMovieAggregateAsync(new MovieAggregate
        {
            TvdbId = MovieId,
            Name = "Links Test Movie",
            Slug = "links-test-movie",
            Overview = "A movie.",
            ImageUrl = "/banners/movies/82/posters/1.jpg",
            BackgroundUrl = "/banners/movies/82/backgrounds/1_t.jpg",
            ReleaseDate = new DateOnly(2020, 5, 1),
            Status = new MovieStatus { Name = "Released" },
            Genres = ["Action"],
            Characters = People()
        }, "eng");
        await store.SaveEpisodeExtendedAsync(new Episode
        {
            Id = EpisodeId,
            SeriesId = SeriesId,
            SeasonNumber = 1,
            Number = 2,
            Name = "Two",
            Overview = "An episode.",
            Aired = "2020-01-08",
            Image = "/banners/episodes/8102.jpg",
            Characters = People()
        });
    }

    [OneTimeTearDown]
    public void StopApplication()
    {
        _client.Dispose();
        _factory.Dispose();
        _baseFactory.Dispose();
    }

    private static Character[] People() =>
    [
        new() { Id = 1, PeopleId = 261868, PersonName = "Lorenzo Lamas", Name = "Reno", PeopleType = "Guest Star", Url = Slug, PersonImageUrl = "/banners/person/261868.jpg" },
        new() { Id = 2, PeopleId = 2, PersonName = "Ada Actor", Name = "The Lead", PeopleType = "Guest Star", Url = "https://thetvdb.com/people/2-ada-actor" },
        new() { Id = 3, PeopleId = 3, PersonName = "Dee Rector", PeopleType = "Director", Url = "3-dee-rector" },
        new() { Id = 4, PeopleId = 4, PersonName = "Wrong Link", Name = "Odd", PeopleType = "Guest Star", Url = "javascript:alert(1)" }
    ];

    private static IEnumerable<TestCaseData> Pages()
    {
        yield return new TestCaseData($"/Movies/Details/{MovieId}", "Links Test Movie").SetName("{m} Movie Details");
        yield return new TestCaseData($"/Series/Details/{SeriesId}", "Links Test Series").SetName("{m} Series Details");
        yield return new TestCaseData($"/Episodes/Details/{EpisodeId}", "Two").SetName("{m} Episode Details");
    }

    [TestCaseSource(nameof(Pages))]
    public async Task NoLinkOrStructuredDataUrl_Should_BeRelativeToThePage(string path, string title)
    {
        var html = await PageAsync(path, title);

        var urls = AttributeUrls(html).Concat(JsonLdUrls(html)).ToList();

        urls.Select(u => u.Where).Should().Contain(["href", "src", "action", "og:url", "JSON-LD image"], "the check looked at them");
        urls.Where(u => IsRelative(u.Url)).Should().BeEmpty("a crawler resolves it against the page's own address and asks for a page that does not exist");
    }

    [TestCaseSource(nameof(Pages))]
    public async Task APersonsSlug_Should_AppearOnlyAsTheAbsoluteTheTvDbLink(string path, string title)
    {
        var html = await PageAsync(path, title);

        html.Should().Contain($"href=\"https://thetvdb.com/people/{Slug}\"").And.Contain("href=\"https://thetvdb.com/people/2-ada-actor\"");

        // Anywhere else (a data attribute, a meta tag) it would be found and followed too.
        html.Replace($"https://thetvdb.com/people/{Slug}", "").Should().NotContain(Slug);
        html.Should().Contain("Wrong Link").And.NotContain("javascript:alert", "what is not a link to a person is no link at all");
    }

    private async Task<string> PageAsync(string path, string title)
    {
        var response = await _client.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        html.Should().Contain(title).And.Contain("Lorenzo Lamas", "the page lists the person");
        return html;
    }

    /// <summary>Neither absolute (a scheme), nor rooted, nor a place on the page itself.</summary>
    private static bool IsRelative(string url) =>
        !url.StartsWith('/') && !url.StartsWith('#') && !Regex.IsMatch(url, "^[a-z][a-z0-9+.-]*:", RegexOptions.IgnoreCase);

    private static IEnumerable<(string Where, string Url)> AttributeUrls(string html)
    {
        foreach (System.Text.RegularExpressions.Match match in Regex.Matches(html, @"\s(href|src|action|poster)\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase))
            yield return (match.Groups[1].Value.ToLowerInvariant(), WebUtility.HtmlDecode(match.Groups[2].Value + match.Groups[3].Value));

        foreach (System.Text.RegularExpressions.Match match in Regex.Matches(html, @"<meta (?:property|name)=""(og:url|og:image|twitter:image)"" content=""([^""]*)"""))
            yield return (match.Groups[1].Value, WebUtility.HtmlDecode(match.Groups[2].Value));
    }

    private static IEnumerable<(string Where, string Url)> JsonLdUrls(string html)
    {
        var found = new List<(string, string)>();
        foreach (System.Text.RegularExpressions.Match match in Regex.Matches(html, @"<script type=""application/ld(?:\+|&#x2B;)json"">(.*?)</script>", RegexOptions.Singleline))
        {
            using var document = JsonDocument.Parse(match.Groups[1].Value);
            Walk(document.RootElement, null);
        }

        return found;

        void Walk(JsonElement element, string? name)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                        Walk(property.Value, property.Name);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                        Walk(item, name);
                    break;
                case JsonValueKind.String when name is "url" or "@id" or "image" or "logo" or "sameAs" or "contentUrl" or "thumbnailUrl" or "item" or "mainEntityOfPage":
                    found.Add(($"JSON-LD {name}", element.GetString()!));
                    break;
            }
        }
    }
}
