using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Recall.Web.Domain.TheTvDb;
using Recall.Web.Services.External.Omdb;
using Recall.Web.Services.Metrics;

namespace Recall.Tests.Pipeline;

/// <summary>
/// The person links printed under our Details pages before 2026-12-01
/// ("/Movies/Details/300345-gary-sinise") through the real app: a 301 to the
/// person on TheTVDB, with nothing asked of TheTVDB or OMDb and no page view
/// counted; every near miss still a 404, and a numeric id still the page.
/// Which targets match is tested on the encoded request line in
/// <c>OldPersonLinkRedirectMiddlewareTests</c>.
/// </summary>
[TestFixture]
public sealed class OldPersonLinkRedirectPipelineTests
{
    private const int MovieId = 81;
    private const string Browser =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string Googlebot =
        "Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)";

    private readonly Mock<IOmdbApiClient> _omdb = new(MockBehavior.Strict);
    private RecallWebApplicationFactory _baseFactory = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public void StartApplication()
    {
        _baseFactory = new RecallWebApplicationFactory();
        _baseFactory.TheTvDb
            .Setup(x => x.GetMovieAggregateByIdAsync(MovieId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MovieAggregate
            {
                TvdbId = MovieId,
                Name = "Redirect Test Movie",
                Slug = "redirect-test-movie",
                Status = new MovieStatus { Name = "Released" },
                ReleaseDate = new DateOnly(2020, 5, 1)
            });

        _factory = _baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped(_ => _omdb.Object)));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(Browser);
    }

    [OneTimeTearDown]
    public void StopApplication()
    {
        _client.Dispose();
        _factory.Dispose();
        _baseFactory.Dispose();
    }

    [SetUp]
    public void ForgetEarlierRequests()
    {
        _baseFactory.TheTvDb.Invocations.Clear();
        _baseFactory.TheTvDbApi.Invocations.Clear();
        _omdb.Invocations.Clear();
        _factory.Services.GetRequiredService<SiteMetricsBuffer>().Drain();
    }

    private IReadOnlyList<SiteMetricCount> Counted() =>
        _factory.Services.GetRequiredService<SiteMetricsBuffer>().Pending();

    private void ShouldHaveAskedNothingUpstream()
    {
        _baseFactory.TheTvDb.Invocations.Should().BeEmpty();
        _baseFactory.TheTvDbApi.Invocations.Should().BeEmpty();
        _omdb.Invocations.Should().BeEmpty();
    }

    [TestCase("/Movies/Details/300345-gary-sinise", "https://thetvdb.com/people/300345-gary-sinise")]
    [TestCase("/Movies/Details/261868-lorenzo-lamas", "https://thetvdb.com/people/261868-lorenzo-lamas")]
    [TestCase("/Series/Details/300345-gary-sinise", "https://thetvdb.com/people/300345-gary-sinise")]
    [TestCase("/Episodes/Details/261868-lorenzo-lamas", "https://thetvdb.com/people/261868-lorenzo-lamas")]
    public async Task AnOldPersonLink_Should_Be301ToTheTvDb_WithoutAskingUpstreamOrCountingAView(string path, string expected)
    {
        foreach (var userAgent in new[] { Browser, Googlebot })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.ParseAdd(userAgent);

            using var response = await _client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.MovedPermanently);
            response.Headers.Location.Should().Be(new Uri(expected));
            (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
            response.Headers.Contains("Set-Cookie").Should().BeFalse("a redirect leaves nothing in the browser");
        }

        ShouldHaveAskedNothingUpstream();
        Counted().Should().BeEmpty("a redirect is not a page view, for a visitor or a crawler");
    }

    [TestCase("/Movies/Details/300345-Gary-Sinise", TestName = "Pipeline: uppercase in the slug")]
    [TestCase("/Movies/Details/300345-gary.sinise", TestName = "Pipeline: a dot")]
    [TestCase("/Movies/Details/300345-gary/sinise", TestName = "Pipeline: a slash inside")]
    [TestCase("/Movies/Details/300345-gary-sinise/", TestName = "Pipeline: a trailing slash")]
    // HttpClient's Uri decodes an escaped unreserved character ("%2D" is sent
    // as "-"), and every character the slug allows is one, so an encoded
    // hyphen, letter or digit can only be tested on the raw request target:
    // OldPersonLinkRedirectMiddlewareTests. Kestrel passes it on as sent.
    [TestCase("/Movies/Details/300345-gary%20sinise", TestName = "Pipeline: an encoded space")]
    [TestCase("/Movies/Details/300345-gary%2Fsinise", TestName = "Pipeline: an encoded slash")]
    [TestCase("/Movies/Details/300345-g%C3%A4ry", TestName = "Pipeline: an encoded non-ASCII letter")]
    [TestCase("/Movies/Details/300345-gary-sinise?x=1", TestName = "Pipeline: a query string")]
    [TestCase("/Series/Details/300345-gary-sinise?utm_source=google", TestName = "Pipeline: a query string on Series")]
    [TestCase("/Movies/Details/gary-sinise", TestName = "Pipeline: a slug without an id")]
    [TestCase("/Movies/Details/300345-", TestName = "Pipeline: no slug after the hyphen")]
    [TestCase("/Episodes/Details/300345_gary_sinise", TestName = "Pipeline: underscores")]
    public async Task ANearMiss_Should_StillBe404_WithNoRedirect(string path)
    {
        using var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.Location.Should().BeNull();
        ShouldHaveAskedNothingUpstream();
    }

    [Test]
    public async Task APost_Should_NotBeRedirected()
    {
        using var response = await _client.PostAsync("/Movies/Details/300345-gary-sinise", new FormUrlEncodedContent([]));

        response.StatusCode.Should().NotBe(HttpStatusCode.MovedPermanently);
        response.Headers.Location.Should().BeNull();
    }

    [Test]
    public async Task APlainNumericId_Should_StillReachTheMoviePage()
    {
        using var response = await _client.GetAsync($"/Movies/Details/{MovieId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Redirect Test Movie");
        _baseFactory.TheTvDb.Verify(x => x.GetMovieAggregateByIdAsync(MovieId, It.IsAny<CancellationToken>()), Times.AtLeastOnce());
        Counted().Should().Contain(c => c.Key == SiteMetricKeys.ServedView(SitePage.Movie, false), "the page itself is still a counted view");
    }

    [Test]
    public async Task APlainNumericId_Should_StillReachTheSeriesPage()
    {
        using var response = await _client.GetAsync($"/Series/Details/{RecallWebApplicationFactory.KnownSeriesId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain(RecallWebApplicationFactory.KnownSeriesName);
    }
}
