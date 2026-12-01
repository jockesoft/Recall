using System.Net;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Recall.Tests.Pipeline;

/// <summary>
/// The sign-in page keeps itself out of search results: it says noindex, the
/// links to it say nofollow, the sitemap does not list it, and robots.txt
/// lets a search engine in to read that.
/// </summary>
[TestFixture]
public sealed class SignInPageSeoPipelineTests
{
    private RecallWebApplicationFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public void StartApplication()
    {
        _factory = new RecallWebApplicationFactory();
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    }

    [OneTimeTearDown]
    public void StopApplication()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestCase("/Account/Login")]
    [TestCase("/Account/Login?returnUrl=%2FSeries%2FDetails%2F42")]
    public async Task TheSignInPage_Should_SayNoindex_AndKeepItsCanonical(string path)
    {
        var html = await _client.GetStringAsync(path);

        Regex.Matches(html, "<meta name=\"robots\"").Count.Should().Be(1);
        html.Should().Contain("<meta name=\"robots\" content=\"noindex\" />");
        html.Should().Contain("<link rel=\"canonical\" href=\"https://recall.nu/Account/Login\" />");
    }

    [TestCase("/")]
    [TestCase("/Privacy")]
    [TestCase("/Account/Login")]
    [TestCase("/Account/Verify")]
    [TestCase("/Digest/Unsubscribe")]
    [TestCase("/Series/Details/42")]
    public async Task EveryLinkToTheSignInPage_Should_BeNofollow(string path)
    {
        var html = await (await _client.GetAsync(path)).Content.ReadAsStringAsync();

        var links = Regex.Matches(html, "<a\\b[^>]*href=\"/Account/Login[^\"]*\"[^>]*>").Select(m => m.Value).ToList();

        links.Should().NotBeEmpty().And.OnlyContain(link => link.Contains(" rel=\"nofollow\""));
    }

    [Test]
    public async Task AnOtherLink_Should_NotBeNofollow()
    {
        var html = await _client.GetStringAsync("/");

        Regex.Matches(html, "<a\\b[^>]*rel=\"[^\"]*nofollow[^>]*>").Select(m => m.Value)
            .Should().OnlyContain(link => link.Contains("/Account/Login"));
    }

    [Test]
    public async Task TheSitemap_Should_LeaveItOut_AndRobotsTxt_Should_LetCrawlersIn()
    {
        (await _client.GetStringAsync("/sitemap.xml")).Should().NotContain("/Account/Login").And.Contain("https://recall.nu/Privacy");

        var robots = await _client.GetAsync("/robots.txt");
        robots.StatusCode.Should().Be(HttpStatusCode.OK);
        (await robots.Content.ReadAsStringAsync()).Should().NotContain("Disallow: /");
    }
}
