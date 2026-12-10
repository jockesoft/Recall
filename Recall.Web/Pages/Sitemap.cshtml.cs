using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Recall.Web.Services.Sitemap;
using Recall.Web.Extensions;

namespace Recall.Web.Pages;

/// <summary>
/// Dynamic sitemap.xml: the pages people search for. The landing page and
/// Privacy (the only other indexable pages: Discover and everything else that
/// needs sign-in is noindex), then a Series or Movie Details page for every
/// title in the local TheTVDB cache. Each address once, with no query string.
/// <para>
/// Episode pages are left out on purpose. They outnumbered everything else
/// about forty to one (28,960 against 694 on 2026-12-10), and search engines
/// spent their crawling on them and left most of them "discovered, not
/// indexed". They stay indexable with their canonical and are reached through
/// the links on the series pages; only this list leaves them out.
/// </para>
/// <para>
/// A <c>&lt;lastmod&gt;</c> is given only where the time the title's data last
/// changed is known (<see cref="SitemapEntry.LastChangedUtc"/>, today never),
/// never the time it was last fetched. Never requires sign-in; nothing here
/// reads user data.
/// </para>
/// </summary>
public sealed class SitemapModel(ISitemapService sitemapService, ILogger<SitemapModel> logger) : PageModel
{
    private const string SiteUrl = "https://recall.nu";

    /// <summary>
    /// The sitemap protocol's limit on URLs in one file; search engines reject a
    /// larger one. Far off: about 700 addresses on 2026-12-10. The cache only
    /// holds titles someone opened, so a sitemap index with numbered files is
    /// not needed; past the limit the most recently refreshed are kept.
    /// </summary>
    public const int MaxUrls = 50_000;
    public static readonly XNamespace Ns = "http://www.sitemaps.org/schemas/sitemap/0.9";

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        var urls = new List<XElement>
        {
            BuildUrl("/", changeFreq: "daily", priority: "1.0"),
            BuildUrl("/Privacy", changeFreq: "yearly", priority: "0.3")
        };

        try
        {
            // Series first, movies with the room that's left.
            var content = await sitemapService.GetCachedContentAsync(MaxUrls - urls.Count, cancellationToken);

            urls.AddRange(content.Series.Select(e =>
                BuildUrl($"/Series/Details/{e.TvdbId}", e.LastChangedUtc, "weekly", "0.7")));
            urls.AddRange(content.Movies.Select(e =>
                BuildUrl($"/Movies/Details/{e.TvdbId}", e.LastChangedUtc, "monthly", "0.7")));
        }
        catch (Exception ex) when (ex.IsNotCancellationBy(cancellationToken))
        {
            // A broken sitemap is worse than an incomplete one — serve the static
            // pages rather than a 500, and let the next crawl pick up the rest.
            logger.LogError(ex, "Failed to load cached content for the sitemap; serving static pages only.");
        }

        var document = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XElement(Ns + "urlset", urls));

        // XDocument.ToString() omits the declaration by design — prepend it manually.
        var xml = document.Declaration + Environment.NewLine + document.Root;

        return Content(xml, "application/xml", Encoding.UTF8);
    }

    private static XElement BuildUrl(string path, DateTime? lastChangedUtc = null, string? changeFreq = null, string? priority = null)
    {
        var url = new XElement(Ns + "url", new XElement(Ns + "loc", SiteUrl + path));

        if (lastChangedUtc is { } lastMod)
            url.Add(new XElement(Ns + "lastmod", lastMod.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

        if (changeFreq is not null)
            url.Add(new XElement(Ns + "changefreq", changeFreq));

        if (priority is not null)
            url.Add(new XElement(Ns + "priority", priority));

        return url;
    }
}
