using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Recall.Web.Infrastructure.Authentication;
using Recall.Web.Infrastructure.Persistence;
using Recall.Web.Infrastructure.Persistence.Entities;
using Recall.Web.Services.Metrics;

namespace Recall.Tests.Pipeline;

/// <summary>
/// The site metrics through the real pipeline: which requests count as views
/// and under what, that only fixed keys reach the table whatever the request
/// carried, and /Admin/Metrics (admins only, and its figures).
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class SiteMetricsPipelineTests
{
    private const string UserHeader = "X-Test-User";
    private const string RoleHeader = "X-Test-Role";
    private const string DistinctiveAgent = "Mozilla/5.0 (Distinctive-Browser-7f3a; rv:1.0) Gecko/20100101 Firefox/133.0";

    private static readonly Guid AdminId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private RecallWebApplicationFactory _baseFactory = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [OneTimeSetUp]
    public async Task StartApplicationAsync()
    {
        _baseFactory = new RecallWebApplicationFactory();
        _factory = _baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, HeaderAuthenticationHandler>(HeaderAuthenticationHandler.SchemeName, _ => { });
                services.PostConfigure<AuthenticationOptions>(o => o.DefaultAuthenticateScheme = HeaderAuthenticationHandler.SchemeName);
            }));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AppUsers.Add(new AppUserEntity { Id = AdminId, Username = "metrics-admin", Email = "admin@test.local", Role = UserRole.Admin });
        await db.SaveChangesAsync();
    }

    [OneTimeTearDown]
    public void StopApplication()
    {
        _factory.Dispose();
        _baseFactory.Dispose();
    }

    [SetUp]
    public async Task ClearAsync()
    {
        // Start every test from nothing: drain what earlier requests counted, and empty the table.
        _factory.Services.GetRequiredService<SiteMetricsBuffer>().Drain();
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().SiteMetrics.ExecuteDeleteAsync();
    }

    private HttpClient Client(string? role = null, string userAgent = DistinctiveAgent)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        if (role is not null)
        {
            client.DefaultRequestHeaders.Add(UserHeader, AdminId.ToString());
            client.DefaultRequestHeaders.Add(RoleHeader, role);
        }

        return client;
    }

    private Dictionary<string, long> Counted() =>
        _factory.Services.GetRequiredService<SiteMetricsBuffer>().Pending()
            .GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.Sum(c => c.Count));

    [Test]
    public async Task PageViews_Should_BeCountedByPageType_AndWhetherTheVisitorIsSignedIn()
    {
        using var visitor = Client();
        using var user = Client(role: nameof(UserRole.User));

        (await visitor.GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await visitor.GetAsync($"/Series/Details/{RecallWebApplicationFactory.KnownSeriesId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await visitor.GetAsync("/Account/Login?returnUrl=%2FSearch")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await visitor.GetAsync("/Privacy")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await user.GetAsync($"/Series/Details/{RecallWebApplicationFactory.KnownSeriesId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        Counted().Should().BeEquivalentTo(new Dictionary<string, long>
        {
            ["view.landing.anon"] = 1,
            ["view.series.anon"] = 1,
            ["view.login.anon"] = 1,
            [SiteMetricKeys.SignInPageDirect] = 1,
            ["view.other.anon"] = 1,
            ["view.series.user"] = 1
        });
    }

    [Test]
    public async Task WhatIsNotAPageView_Should_NotBeCounted()
    {
        using var visitor = Client();

        await visitor.GetAsync("/css/tokens.css");
        await visitor.GetAsync("/health/live");
        await visitor.GetAsync("/sitemap.xml");
        await visitor.GetAsync("/no-such-page");
        await visitor.GetAsync("/Dashboard");      // a redirect to sign in

        Counted().Should().BeEmpty();
    }

    [Test]
    public async Task ACrawlersViews_Should_BeCountedOnTheirOwn_AndNotAsVisitors()
    {
        using var googlebot = Client(userAgent: "Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)");

        await googlebot.GetAsync("/");
        await googlebot.GetAsync($"/Series/Details/{RecallWebApplicationFactory.KnownSeriesId}");

        Counted().Should().Equal(new Dictionary<string, long> { [SiteMetricKeys.CrawlerView] = 2 });
    }

    [TestCase("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36 (compatible; meta-webindexer/1.1 (+https://developers.facebook.com/docs/sharing/webmasters/crawler))")]
    [TestCase("TokenFoundryBot/1.0 (TFBot@service.alibaba.com)")]
    [TestCase(null)]
    public async Task AnUnlistedCrawler_OrARequestWithoutAUserAgent_Should_BeNoVisitor_OnTheSignInPageEither(string? userAgent)
    {
        using var crawler = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        if (userAgent is not null)
            crawler.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent).Should().BeTrue();

        await crawler.GetAsync($"/Series/Details/{RecallWebApplicationFactory.KnownSeriesId}");
        await crawler.GetAsync("/Account/Login");

        Counted().Should().Equal(new Dictionary<string, long> { [SiteMetricKeys.CrawlerView] = 2 });
    }

    [Test]
    public async Task NothingAboutTheVisitor_Should_ReachTheTable()
    {
        using var visitor = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/Series/Details/{RecallWebApplicationFactory.KnownSeriesId}?utm_source=mail-7f3a");
        request.Headers.Add("X-Forwarded-For", "203.0.113.77");
        await visitor.SendAsync(request);
        await visitor.GetAsync("/Account/Login?returnUrl=%2FSeries%2FDetails%2F42");

        await _factory.Services.GetRequiredService<SiteMetricsFlusher>().FlushAsync(CancellationToken.None);

        using var scope = _factory.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<AppDbContext>().SiteMetrics.AsNoTracking().ToListAsync();

        rows.Should().NotBeEmpty();
        foreach (var row in rows)
        {
            SiteMetricKeys.All.Should().Contain(row.Key);
            row.Key.Should().NotContainAny("203.0.113", "Distinctive", "7f3a", "utm", "/", "42");
        }
    }

    [Test]
    public async Task ThePrivacyPage_Should_SayWhatIsCounted()
    {
        using var visitor = Client();

        var html = await visitor.GetStringAsync("/Privacy");

        html.Should().Contain("Recall counts daily page visits and sign-ins as anonymous totals, with no cookies and nothing about who visited.");
        WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, @"\s+", " "))
            .Should().Contain("sends one anonymous \"page shown\" signal back to Recall once it has loaded and is on screen")
            .And.Contain("uses no cookie, and nothing about who you are or what you looked at is stored with it");
        html.Should().Contain("The anonymous daily totals of visits and sign-ins: deleted 400 days after the day they count.");
        html.Should().Contain("<code>Recall.Pending</code>").And.Contain("after 15 minutes", "the action cookie is listed with the others");
    }

    // ---- views confirmed by the browser ------------------------------------------------

    private static readonly System.Text.RegularExpressions.Regex ViewScript = new(
        "<script src=\"/js/tvdb-view[^\"]*\\.js\" data-view-token=\"(?<token>[^\"]+)\" data-view-url=\"(?<url>[^\"]+)\"></script>");

    /// <summary>The token and address of the page's view script, or null when the page has none.</summary>
    private static (string Token, string Url)? ViewTokenIn(string html)
    {
        var match = ViewScript.Match(html);
        return match.Success ? (match.Groups["token"].Value, match.Groups["url"].Value) : null;
    }

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient client, string token, string url = "/Metrics/Shown") =>
        client.PostAsync(url, new FormUrlEncodedContent([new KeyValuePair<string, string>("token", token)]));

    [Test]
    public async Task AVisitorsView_Should_BeConfirmed_WhenTheBrowserSendsItsTokenBack()
    {
        using var visitor = Client();
        var html = await visitor.GetStringAsync($"/Series/Details/{RecallWebApplicationFactory.KnownSeriesId}");
        var (token, url) = ViewTokenIn(html) ?? throw new AssertionException("A visitor's Details page should carry a view token.");
        url.Should().Be("/Metrics/Shown");

        var response = await ConfirmAsync(visitor, token, url);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
        response.Headers.Contains("Set-Cookie").Should().BeFalse("confirming a view sets no cookie");
        Counted().Should().BeEquivalentTo(new Dictionary<string, long>
        {
            ["view.series.anon"] = 1,
            ["confirmed.series.anon"] = 1
        }, "the served view is still counted, and the confirmed one beside it");
    }

    [Test]
    public async Task EveryCountedVisitorPage_Should_CarryATokenForItsOwnPageType()
    {
        using var visitor = Client();

        foreach (var (path, key) in new[]
                 {
                     ("/", "confirmed.landing.anon"),
                     ("/Account/Login", "confirmed.login.anon"),
                     ("/Privacy", "confirmed.other.anon")
                 })
        {
            var (token, _) = ViewTokenIn(await visitor.GetStringAsync(path)) ?? throw new AssertionException($"{path} should carry a view token.");
            await ConfirmAsync(visitor, token);
            Counted().Should().ContainKey(key);
        }
    }

    [Test]
    public async Task ATokenSentTwice_Should_ConfirmOneView()
    {
        using var visitor = Client();
        var (token, _) = ViewTokenIn(await visitor.GetStringAsync("/"))!.Value;

        (await ConfirmAsync(visitor, token)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ConfirmAsync(visitor, token)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        Counted()["confirmed.landing.anon"].Should().Be(1);
    }

    [TestCase("")]
    [TestCase("not-a-token")]
    [TestCase("CfDJ8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task AnInvalidToken_Should_ChangeNothing_AndStillAnswer204(string token)
    {
        using var visitor = Client();

        var response = await ConfirmAsync(visitor, token);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
        Counted().Should().BeEmpty();
    }

    [Test]
    public async Task APostWithoutAToken_OrAGet_Should_ChangeNothing()
    {
        using var visitor = Client();

        (await visitor.PostAsync("/Metrics/Shown", content: null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await visitor.GetAsync("/Metrics/Shown")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        Counted().Should().BeEmpty();
    }

    [Test]
    public async Task ACrawler_Should_GetNoToken_AndConfirmNothing_EvenWithAVisitorsToken()
    {
        using var visitor = Client();
        using var googlebot = Client(userAgent: "Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)");
        var (token, _) = ViewTokenIn(await visitor.GetStringAsync("/"))!.Value;
        _factory.Services.GetRequiredService<SiteMetricsBuffer>().Drain();

        ViewTokenIn(await googlebot.GetStringAsync($"/Series/Details/{RecallWebApplicationFactory.KnownSeriesId}")).Should().BeNull();
        (await ConfirmAsync(googlebot, token)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        Counted().Should().Equal(new Dictionary<string, long> { [SiteMetricKeys.CrawlerView] = 1 });
        (await ConfirmAsync(visitor, token)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Counted().Should().ContainKey("confirmed.landing.anon", "the crawler's attempt did not use the token up");
    }

    [Test]
    public async Task ASignedInView_OrAnErrorPage_Should_CarryNoToken()
    {
        using var user = Client(role: nameof(UserRole.User));
        using var visitor = Client();

        ViewTokenIn(await user.GetStringAsync($"/Series/Details/{RecallWebApplicationFactory.KnownSeriesId}")).Should().BeNull();
        ViewTokenIn(await (await visitor.GetAsync("/no-such-page")).Content.ReadAsStringAsync()).Should().BeNull();
    }

    [Test]
    public async Task ConfirmingAView_Should_StoreNothingAboutTheVisitor()
    {
        using var visitor = Client();
        var (token, _) = ViewTokenIn(await visitor.GetStringAsync($"/Series/Details/{RecallWebApplicationFactory.KnownSeriesId}"))!.Value;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/Metrics/Shown?utm_source=mail-7f3a")
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("token", token), new("extra", "203.0.113.77")])
        };
        request.Headers.Add("X-Forwarded-For", "203.0.113.77");
        request.Headers.Add("Cookie", "tracker=7f3a");
        request.Headers.Referrer = new Uri("https://example.org/from-7f3a");

        (await visitor.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await _factory.Services.GetRequiredService<SiteMetricsFlusher>().FlushAsync(CancellationToken.None);

        using var scope = _factory.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<AppDbContext>().SiteMetrics.AsNoTracking().ToListAsync();

        rows.Select(r => (r.Key, r.Count)).Should().BeEquivalentTo(new[] { ("view.series.anon", 1L), ("confirmed.series.anon", 1L) });
        foreach (var row in rows)
            row.Key.Should().NotContainAny("203.0.113", "Distinctive", "7f3a", "utm", "example", "/");
    }

    // ---- /Admin/Metrics ----------------------------------------------------------------

    [Test]
    public async Task TheMetricsPage_Should_SendAVisitorToSignIn()
    {
        using var visitor = Client();

        var response = await visitor.GetAsync("/Admin/Metrics");

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Contain("/Account/Login");
    }

    [Test]
    public async Task TheMetricsPage_Should_BeClosedToAUserWhoIsNotAnAdmin()
    {
        using var user = Client(role: nameof(UserRole.User));

        var response = await user.GetAsync("/Admin/Metrics");

        response.StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("Sign-up funnel");
    }

    [Test]
    public async Task TheMetricsPage_Should_Say_ConfirmedCountingStartsOnTheDeployDate_BeforeAnyIsCounted()
    {
        using var admin = Client(role: nameof(UserRole.Admin));

        var html = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(await admin.GetStringAsync("/Admin/Metrics"), @"\s+", " "));

        html.Should().Contain("Confirmed counting starts on the day it is deployed; no confirmed view has been counted yet.");
    }

    [Test]
    public async Task TheMetricsPage_Should_TakeTheStartOfConfirming_FromViewsNotFlushedYet()
    {
        using var visitor = Client();
        var (token, _) = ViewTokenIn(await visitor.GetStringAsync("/"))!.Value;
        await ConfirmAsync(visitor, token);

        using var admin = Client(role: nameof(UserRole.Admin));
        var html = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(await admin.GetStringAsync("/Admin/Metrics"), @"\s+", " "));

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        html.Should().Contain($"Confirmed counting started on {Recall.Web.Infrastructure.Display.DisplayDate.Format(today, today)}");
    }

    [Test]
    public async Task TheMetricsPage_Should_ShowTheTotals_AndTheFunnel_ToAnAdmin()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.SiteMetrics.AddRange(
                new SiteMetricDailyEntity { Date = today, Key = "confirmed.series.anon", Count = 1200 },
                new SiteMetricDailyEntity { Date = today.AddDays(-10), Key = "confirmed.series.anon", Count = 800 },
                new SiteMetricDailyEntity { Date = today.AddDays(-12), Key = "confirmed.movie.anon", Count = 1 },
                new SiteMetricDailyEntity { Date = today, Key = "view.series.anon", Count = 4567 },
                new SiteMetricDailyEntity { Date = today.AddDays(-20), Key = "view.series.anon", Count = 3210 },
                new SiteMetricDailyEntity { Date = today, Key = "signin.page.direct", Count = 30 },
                new SiteMetricDailyEntity { Date = today, Key = "signin.link-sent.direct", Count = 12 },
                new SiteMetricDailyEntity { Date = today, Key = "signin.signed-in.direct", Count = 6 },
                new SiteMetricDailyEntity { Date = today, Key = "signin.new-account.direct", Count = 3 },
                new SiteMetricDailyEntity { Date = today, Key = "action.clicked.add-series", Count = 8 },
                new SiteMetricDailyEntity { Date = today, Key = "action.completed.add-series", Count = 2 });
            await db.SaveChangesAsync();
        }

        using var admin = Client(role: nameof(UserRole.Admin));
        var response = await admin.GetAsync("/Admin/Metrics");
        var html = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        html.Should().Contain("Sign-up funnel");
        html.Should().Contain("1,200").And.Contain("2,000", "the 30-day total of visitors' confirmed series views");
        var collapsed = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, @"\s+", " "));
        collapsed.Should().Contain("<th scope=\"row\">Visitors' views of Series, Movie and Episode pages, confirmed by the browser</th> <td class=\"text-end tvdb-mono\">1,200</td>",
            "the action path starts from confirmed Details views, not the 4,567 served");
        collapsed.Should().Contain("<td class=\"text-end tvdb-mono\">1,200</td> <td class=\"text-end tvdb-mono\">4,567</td>",
            "today's row: confirmed visitor views, then the served ones");
        collapsed.Should().Contain("<th scope=\"col\" class=\"text-end\">Visitor views, served</th>")
            .And.Contain("<th scope=\"col\" class=\"text-end\">Details views, served</th>");
        collapsed.Should().Contain($"Confirmed counting started on {Recall.Web.Infrastructure.Display.DisplayDate.Format(today.AddDays(-12), today)}, the day it was deployed; days before it show a dash.");
        collapsed.Should().Contain("<td class=\"text-end tvdb-mono\">–</td> <td class=\"text-end tvdb-mono\">3,210</td>",
            "a day before confirming began shows a dash beside its served views");
        html.Should().Contain("Action path").And.Contain("Direct path");
        html.Should().Contain(">40%<", "12 emails of 30 direct sign-in page views");
        html.Should().Contain(">50%<", "6 sign-ins of 12 emails, and 3 new accounts of 6 sign-ins");
        System.Text.RegularExpressions.Regex.Matches(html, @">(\d+)%<").Select(m => int.Parse(m.Groups[1].Value))
            .Should().NotBeEmpty().And.OnlyContain(percent => percent <= 100, "no step shows more than all of the one before");
        System.Text.RegularExpressions.Regex.Replace(html, @"\s+", " ")
            .Should().Contain("<th scope=\"row\">Add a series to the library</th> <td class=\"text-end tvdb-mono\">8</td> <td class=\"text-end tvdb-mono\">2</td>",
                "one row per action, pressed then done");
        html.Should().Contain("Last 30 days");
        WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, @"\s+", " "))
            .Should().Contain($"Counts before {Recall.Web.Infrastructure.Display.DisplayDate.Format(CrawlerUserAgents.WidenedOn, today)}, when crawler detection was widened, include some crawlers as visitors.");
    }

    private sealed class HeaderAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestHeader";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Guid.TryParse(Request.Headers[UserHeader], out var userId)
                || !Enum.TryParse<UserRole>(Request.Headers[RoleHeader], out var role))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = RecallPrincipal.Create(userId, "metrics-admin", "admin@test.local", role);
            var identity = new ClaimsIdentity(principal.Claims, SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}
