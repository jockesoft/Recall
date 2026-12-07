using System.Globalization;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Recall.Tests.TestSupport;
using Recall.Web.Services.Metrics;

namespace Recall.Tests.Services.Metrics;

/// <summary>
/// The token a visitor's page carries so the browser can confirm the view:
/// signed, the page type only, 30 minutes, one view per token.
/// </summary>
[TestFixture]
public sealed class PageViewTokensTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 20, 0, 0, TimeSpan.Zero);

    private EphemeralDataProtectionProvider _keys = null!;
    private FixedTimeProvider _clock = null!;
    private PageViewTokens _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _keys = new EphemeralDataProtectionProvider();
        _clock = new FixedTimeProvider(Now);
        _sut = new PageViewTokens(_keys, _clock, NullLogger<PageViewTokens>.Instance);
    }

    /// <summary>A value signed exactly as the app signs one, with any content: what a forger cannot make.</summary>
    private string Signed(string plain) => _keys.CreateProtector(PageViewTokens.Purpose).Protect(plain);

    private static string Ticks(DateTimeOffset at) => at.UtcTicks.ToString(CultureInfo.InvariantCulture);

    [TestCaseSource(typeof(SiteMetricKeys), nameof(SiteMetricKeys.Pages))]
    public void AnIssuedToken_Should_ConfirmItsPageType(SitePage page)
    {
        _sut.TryConfirm(_sut.Issue(page), out var confirmed).Should().BeTrue();
        confirmed.Should().Be(page);
    }

    [Test]
    public void AToken_Should_HoldThePageType_AndNothingAboutTheVisitor()
    {
        var plain = _keys.CreateProtector(PageViewTokens.Purpose).Unprotect(_sut.Issue(SitePage.Series));

        var parts = plain.Split('|');
        parts.Should().HaveCount(4, "the version, the page type, the issue time and a random nonce");
        parts[0].Should().Be("v1");
        parts[1].Should().Be("Series");
        parts[2].Should().Be(Ticks(Now));
        parts[3].Should().MatchRegex("^[0-9A-F]{32}$", "16 random bytes, not derived from anything");
    }

    [Test]
    public void AToken_Should_NotBeReadable_WithoutTheKeys()
    {
        _sut.Issue(SitePage.Series).Should().NotContain("Series").And.NotContain(Ticks(Now));
    }

    [Test]
    public void AToken_Should_ConfirmOneViewOnly()
    {
        var token = _sut.Issue(SitePage.Movie);

        _sut.TryConfirm(token, out _).Should().BeTrue();
        _sut.TryConfirm(token, out _).Should().BeFalse("a replayed token counts nothing");
        _sut.TryConfirm(_sut.Issue(SitePage.Movie), out _).Should().BeTrue("another view's token still counts");
    }

    [Test]
    public void AToken_Should_BeValidForThirtyMinutes_AndNoLonger()
    {
        var justInTime = _sut.Issue(SitePage.Episode);
        var late = _sut.Issue(SitePage.Episode);

        _clock.Now = Now + PageViewTokens.Lifetime;
        _sut.TryConfirm(justInTime, out _).Should().BeTrue();

        _clock.Now = Now + PageViewTokens.Lifetime + TimeSpan.FromSeconds(1);
        _sut.TryConfirm(late, out _).Should().BeFalse();

        PageViewTokens.Lifetime.Should().Be(TimeSpan.FromMinutes(30));
    }

    [Test]
    public void AToken_IssuedInTheFuture_Should_BeRefused()
    {
        _sut.TryConfirm(Signed($"v1|Series|{Ticks(Now.AddMinutes(10))}|00112233445566778899AABBCCDDEEFF"), out _)
            .Should().BeFalse();
    }

    [Test]
    public void AChangedToken_Should_BeRefused()
    {
        var token = _sut.Issue(SitePage.Series);
        var middle = token.Length / 2;
        var changed = token[..middle] + (token[middle] == 'A' ? 'B' : 'A') + token[(middle + 1)..];

        _sut.TryConfirm(changed, out _).Should().BeFalse();
        _sut.TryConfirm(token + "x", out _).Should().BeFalse();
    }

    [Test]
    public void ATokenFromAnotherKeyRing_OrForAnotherPurpose_Should_BeRefused()
    {
        var plain = $"v1|Series|{Ticks(Now)}|00112233445566778899AABBCCDDEEFF";

        _sut.TryConfirm(new EphemeralDataProtectionProvider().CreateProtector(PageViewTokens.Purpose).Protect(plain), out _).Should().BeFalse();
        _sut.TryConfirm(_keys.CreateProtector("Recall.PendingAction.v1").Protect(plain), out _).Should().BeFalse();
        _sut.TryConfirm(Signed(plain), out _).Should().BeTrue("the same value, signed for this purpose, is a token");
    }

    [TestCase("Dashboard")]          // not a page type
    [TestCase("series")]             // by name exactly
    [TestCase("1")]                  // a defined value, but not by name
    [TestCase("99")]
    [TestCase("")]
    public void AnUnknownPageType_Should_BeRefused_EvenWhenSigned(string pageType)
    {
        _sut.TryConfirm(Signed($"v1|{pageType}|{Ticks(Now)}|00112233445566778899AABBCCDDEEFF"), out _).Should().BeFalse();
    }

    [TestCase("v2|Series|{0}|00112233445566778899AABBCCDDEEFF")]
    [TestCase("v1|Series|{0}")]
    [TestCase("v1|Series|{0}|")]
    [TestCase("v1|Series|soon|00112233445566778899AABBCCDDEEFF")]
    [TestCase("v1|Series|-5|00112233445566778899AABBCCDDEEFF")]
    [TestCase("v1|Series|{0}|00112233445566778899AABBCCDDEEFF|extra")]
    public void AMalformedValue_Should_BeRefused_EvenWhenSigned(string format)
    {
        _sut.TryConfirm(Signed(string.Format(CultureInfo.InvariantCulture, format, Ticks(Now))), out _).Should().BeFalse();
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("not-a-token")]
    public void NoToken_Should_BeRefused(string? token)
    {
        _sut.TryConfirm(token, out _).Should().BeFalse();
    }

    [Test]
    public void AnOverlongValue_Should_BeRefused_WithoutBeingUnprotected()
    {
        _sut.TryConfirm(new string('A', PageViewTokens.MaxLength + 1), out _).Should().BeFalse();
        _sut.Issue(SitePage.Other).Length.Should().BeLessThan(PageViewTokens.MaxLength, "every real token fits");
    }

    [Test]
    public void UsedNonces_Should_BeForgotten_OnceTheirTokensHaveExpired_AndStillNotConfirmAgain()
    {
        var token = _sut.Issue(SitePage.Search);
        _sut.TryConfirm(token, out _).Should().BeTrue();

        _clock.Now = Now + PageViewTokens.Lifetime + TimeSpan.FromMinutes(5);
        _sut.TryConfirm(_sut.Issue(SitePage.Search), out _).Should().BeTrue("the prune runs");
        _sut.TryConfirm(token, out _).Should().BeFalse("the token has expired by the time its nonce is forgotten");
    }

    // ---- which renders get a token -------------------------------------------------------

    private static DefaultHttpContext Render(string viewEnginePath = "/Series/Details", string method = "GET",
        int status = 200, bool signedIn = false, string? userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Response.StatusCode = status;
        if (userAgent is not null)
            context.Request.Headers.UserAgent = userAgent;
        if (signedIn)
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "someone")], "Test"));

        var page = new PageActionDescriptor { ViewEnginePath = viewEnginePath };
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(page), "page"));
        return context;
    }

    [Test]
    public void AVisitorsView_Should_GetATokenForItsPageType()
    {
        var token = _sut.ForRender(Render("/Movies/Details"));

        _sut.TryConfirm(token, out var page).Should().BeTrue();
        page.Should().Be(SitePage.Movie);
    }

    [Test]
    public void ASignedInView_Should_GetNoToken()
    {
        _sut.ForRender(Render(signedIn: true)).Should().BeNull();
    }

    [TestCase("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")]
    [TestCase("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/131.0.0.0 Safari/537.36")]
    [TestCase(null)]
    public void ACrawlersView_Should_GetNoToken(string? userAgent)
    {
        _sut.ForRender(Render(userAgent: userAgent)).Should().BeNull();
    }

    [TestCase("POST", 200)]
    [TestCase("GET", 404)]
    [TestCase("GET", 503)]
    public void ARenderThatIsNotACountedView_Should_GetNoToken(string method, int status)
    {
        _sut.ForRender(Render(method: method, status: status)).Should().BeNull();
    }

    [Test]
    public void ARequestWithoutAPage_Should_GetNoToken()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Headers.UserAgent = "Mozilla/5.0 Firefox/133.0";

        _sut.ForRender(context).Should().BeNull();
    }
}
