using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Recall.Tests.TestSupport.Sitemap;
using Recall.Web.Pages;
using Recall.Web.Services.Sitemap;

namespace Recall.Tests.Pages;

/// <summary>
/// What <see cref="SitemapModel"/> writes for the entries it is given: the
/// static pages, a Series and a Movie Details address per entry, a lastmod
/// only where the change time is known, and always a valid sitemap. Which
/// titles the real cache yields is in <c>SitemapServiceTests</c>, the whole
/// thing through the app in <c>SitemapPipelineTests</c>.
/// </summary>
[TestFixture]
public sealed class SitemapModelTests
{
    private static readonly XNamespace Ns = SitemapModel.Ns;

    private static async Task<(string Xml, XDocument Document)> RenderAsync(SitemapContent content)
    {
        var service = new Mock<ISitemapService>();
        service.Setup(x => x.GetCachedContentAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(content);

        return await RenderAsync(service.Object);
    }

    private static async Task<(string Xml, XDocument Document)> RenderAsync(ISitemapService service)
    {
        var result = await new SitemapModel(service, NullLogger<SitemapModel>.Instance).OnGetAsync(CancellationToken.None);

        var xml = result.Should().BeOfType<ContentResult>().Which.Content!;
        return (xml, XDocument.Parse(xml));
    }

    private static Dictionary<string, string?> LastModByLoc(XDocument document) =>
        document.Root!.Elements(Ns + "url").ToDictionary(
            u => u.Element(Ns + "loc")!.Value,
            u => u.Element(Ns + "lastmod")?.Value);

    [Test]
    public async Task ThePages_Should_BeTheLandingPage_Privacy_AndEachSeriesAndMovie()
    {
        var (_, document) = await RenderAsync(new SitemapContent(
            Series: [new SitemapEntry(81189), new SitemapEntry(121361)],
            Movies: [new SitemapEntry(287533)]));

        LastModByLoc(document).Keys.Should().Equal(
            "https://recall.nu/",
            "https://recall.nu/Privacy",
            "https://recall.nu/Series/Details/81189",
            "https://recall.nu/Series/Details/121361",
            "https://recall.nu/Movies/Details/287533");
    }

    [Test]
    public async Task ALastmod_Should_BeWritten_OnlyWhereTheChangeTimeIsKnown()
    {
        var (xml, document) = await RenderAsync(new SitemapContent(
            Series: [new SitemapEntry(81189, new DateTime(2026, 11, 3, 22, 15, 0, DateTimeKind.Utc)), new SitemapEntry(121361)],
            Movies: [new SitemapEntry(287533, new DateTime(2025, 2, 28, 0, 0, 0, DateTimeKind.Utc)), new SitemapEntry(1)]));

        LastModByLoc(document).Should().Equal(new Dictionary<string, string?>
        {
            ["https://recall.nu/"] = null,
            ["https://recall.nu/Privacy"] = null,
            ["https://recall.nu/Series/Details/81189"] = "2026-11-03",
            ["https://recall.nu/Series/Details/121361"] = null,
            ["https://recall.nu/Movies/Details/287533"] = "2025-02-28",
            ["https://recall.nu/Movies/Details/1"] = null
        });
        SitemapSchema.Problems(xml).Should().BeEmpty("a sitemap with and without lastmod is valid");
    }

    [Test]
    public async Task TheSitemap_Should_BeValidAgainstTheSitemapSchema()
    {
        var (xml, _) = await RenderAsync(new SitemapContent(
            Series: Enumerable.Range(1, 50).Select(i => new SitemapEntry(i)).ToList(),
            Movies: Enumerable.Range(1, 50).Select(i => new SitemapEntry(i, new DateTime(2026, 1, i % 28 + 1, 0, 0, 0, DateTimeKind.Utc))).ToList()));

        xml.Should().StartWith("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        SitemapSchema.Problems(xml).Should().BeEmpty();
    }

    [Test]
    public async Task WhenTheCacheCannotBeRead_TheStaticPages_Should_StillBeAValidSitemap()
    {
        var service = new Mock<ISitemapService>();
        service.Setup(x => x.GetCachedContentAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var (xml, document) = await RenderAsync(service.Object);

        LastModByLoc(document).Keys.Should().Equal("https://recall.nu/", "https://recall.nu/Privacy");
        SitemapSchema.Problems(xml).Should().BeEmpty();
    }

    [Test]
    public async Task TheCache_Should_BeAskedForAtMostTheProtocolsLimit_LessTheStaticPages()
    {
        var service = new Mock<ISitemapService>();
        service.Setup(x => x.GetCachedContentAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SitemapContent([], []));

        await RenderAsync(service.Object);

        service.Verify(x => x.GetCachedContentAsync(SitemapModel.MaxUrls - 2, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public void TheSchemaCheck_Should_CatchAnInvalidSitemap()
    {
        // The check itself: a sitemap with an unknown changefreq, a lastmod that
        // is not a date and a url without a loc is reported.
        const string invalid = """
            <?xml version="1.0" encoding="UTF-8"?>
            <urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
              <url><loc>https://recall.nu/</loc><lastmod>last week</lastmod><changefreq>sometimes</changefreq></url>
              <url><priority>0.5</priority></url>
            </urlset>
            """;

        SitemapSchema.Problems(invalid).Should().HaveCountGreaterThanOrEqualTo(3);
    }
}
