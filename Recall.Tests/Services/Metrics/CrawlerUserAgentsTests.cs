using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Recall.Web.Services.Metrics;

namespace Recall.Tests.Services.Metrics;

[TestFixture]
public sealed class CrawlerUserAgentsTests
{
    [TestCase("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")]
    [TestCase("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; bingbot/2.0; +http://www.bing.com/bingbot.htm) Chrome/116.0.1938.76 Safari/537.36")]
    [TestCase("DuckDuckBot/1.1; (+http://duckduckgo.com/duckduckbot.html)")]
    [TestCase("Mozilla/5.0 (compatible; YandexBot/3.0; +http://yandex.com/bots)")]
    [TestCase("facebookexternalhit/1.1 (+http://www.facebook.com/externalhit_uatext.php)")]
    [TestCase("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; GPTBot/1.2; +https://openai.com/gptbot)")]
    public void AKnownCrawler_Should_BeRecognised(string userAgent) =>
        CrawlerUserAgents.IsCrawler(userAgent).Should().BeTrue();

    // Exactly as in the production log of 2026-11-30.
    [TestCase("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36 (compatible; meta-webindexer/1.1 (+https://developers.facebook.com/docs/sharing/webmasters/crawler))")]
    [TestCase("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36 (compatible; meta-externalagent/1.1 (+https://developers.facebook.com/docs/sharing/webmasters/crawler))")]
    [TestCase("Mozilla/5.0 (compatible; ExaSearchBot/1.0; +https://crawler.exa.ai/)")]
    [TestCase("Mozilla/5.0 (compatible; AhrefsBot/7.0; +http://ahrefs.com/robot/)")]
    [TestCase("Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; ClaudeBot/1.0; +claudebot@anthropic.com)")]
    [TestCase("Mozilla/5.0 (Linux; Android 7.0;) AppleWebKit/537.36 (HTML, like Gecko) Mobile Safari/537.36 (compatible; PetalBot;+https://webmaster.petalsearch.com/site/petalbot)")]
    [TestCase("TokenFoundryBot/1.0 (TFBot@service.alibaba.com)")]
    [TestCase("Uptime-Kuma/2.5.7")]
    public void ACrawlerFromTheServerLog_Should_BeRecognised(string userAgent) =>
        CrawlerUserAgents.IsCrawler(userAgent).Should().BeTrue();

    // Each word on its own, in a user agent nobody has listed, in any case.
    [TestCase("SomethingBOT/1.0")]
    [TestCase("Acme-Crawl/2")]
    [TestCase("acmeSpider/0.1")]
    [TestCase("Yahoo! SLURP")]
    [TestCase("acme-WebIndexer/1.0")]
    [TestCase("acme-ExternalAgent/1.0")]
    [TestCase("acme-externalHit/1.0")]
    [TestCase("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/145.0.0.0 Safari/537.36")]
    [TestCase("AcmeLinkPreview/3.1")]
    [TestCase("uptime-kuma/1.0")]
    public void AnUnlistedCrawler_Should_BeRecognisedByWhatItCallsItself(string userAgent) =>
        CrawlerUserAgents.IsCrawler(userAgent).Should().BeTrue();

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void ARequestWithoutAUserAgent_Should_BeACrawler(string? userAgent) =>
        CrawlerUserAgents.IsCrawler(userAgent).Should().BeTrue();

    [TestCase("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36", TestName = "Chrome on Windows")]
    [TestCase("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36", TestName = "Chrome on macOS")]
    [TestCase("Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Mobile Safari/537.36", TestName = "Chrome on Android")]
    [TestCase("Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/145.0.0.0 Mobile/15E148 Safari/604.1", TestName = "Chrome on iPhone")]
    [TestCase("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:146.0) Gecko/20100101 Firefox/146.0", TestName = "Firefox on Windows")]
    [TestCase("Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0", TestName = "Firefox on Linux")]
    [TestCase("Mozilla/5.0 (Android 15; Mobile; rv:146.0) Gecko/146.0 Firefox/146.0", TestName = "Firefox on Android")]
    [TestCase("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36 Edg/145.0.0.0", TestName = "Edge")]
    [TestCase("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Safari/605.1.15", TestName = "Safari on macOS")]
    [TestCase("Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1", TestName = "Safari on iPhone")]
    [TestCase("Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) SamsungBrowser/28.0 Chrome/130.0.0.0 Mobile Safari/537.36", TestName = "Samsung Internet")]
    public void APersonsBrowser_Should_StayAVisitor(string userAgent) =>
        CrawlerUserAgents.IsCrawler(userAgent).Should().BeFalse();

    // ---- the exceptions: people's devices whose name holds "bot" -----------------

    [TestCase("Mozilla/5.0 (Linux; Android 12; CUBOT KINGKONG 7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Mobile Safari/537.36")]
    [TestCase("Mozilla/5.0 (Linux; Android 12; Cubot KingKong 7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Mobile Safari/537.36")]
    [TestCase("Mozilla/5.0 (Linux; Android 12; cubot kingkong 7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Mobile Safari/537.36")]
    [TestCase("Mozilla/5.0 (Linux; Android 9; CUBOT_X18_Plus) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Mobile Safari/537.36")]
    public void ACubotPhone_Should_StayAVisitor(string userAgent) =>
        CrawlerUserAgents.IsCrawler(userAgent).Should().BeFalse();

    [TestCase("Mozilla/5.0 (Linux; Android 12; CUBOT KINGKONG 7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Mobile Safari/537.36 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")]
    [TestCase("Mozilla/5.0 (Linux; Android 12; CUBOT KINGKONG 7) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/158.0.0.0 Mobile Safari/537.36")]
    [TestCase("FocuBot/1.0")]
    public void ACrawler_Should_NotHideBehindAnException(string userAgent) =>
        CrawlerUserAgents.IsCrawler(userAgent).Should().BeTrue();

    [Test]
    public void ARequest_Should_BeJudgedByItsUserAgent()
    {
        var request = new DefaultHttpContext().Request;
        CrawlerUserAgents.IsCrawler(request).Should().BeTrue("it has none");

        request.Headers.UserAgent = "Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0";
        CrawlerUserAgents.IsCrawler(request).Should().BeFalse();

        request.Headers.UserAgent = "Uptime-Kuma/2.5.7";
        CrawlerUserAgents.IsCrawler(request).Should().BeTrue();
    }
}
