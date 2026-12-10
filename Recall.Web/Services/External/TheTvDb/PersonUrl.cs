using System.Text.RegularExpressions;

namespace Recall.Web.Services.External.TheTvDb;

/// <summary>
/// The link to a person on TheTVDB. A series' credits carry it whole
/// ("https://thetvdb.com/people/261868-lorenzo-lamas"); a movie's carry only
/// the slug ("261868-lorenzo-lamas"), which as an <c>href</c> resolves
/// against our own page and sent crawlers to
/// <c>/Movies/Details/261868-lorenzo-lamas</c>. Like <see cref="ArtworkUrl"/>
/// it is applied when a credit is mapped and again on every read.
/// </summary>
public static partial class PersonUrl
{
    /// <summary>Where a person's page is on TheTVDB; the slug ("261868-lorenzo-lamas") follows.</summary>
    public const string BaseUrl = "https://thetvdb.com/people/";

    /// <summary>The absolute link, or null for anything that is not one to a person: no link is better than a broken one.</summary>
    public static string? Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        url = url.Trim();

        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        return Slug().Match(url) is { Success: true } match ? BaseUrl + match.Groups["slug"].Value : null;
    }

    /// <summary>"261868-lorenzo-lamas" or "261868", on its own or as a path under "people/".</summary>
    [GeneratedRegex(@"^(?:/?people/)?(?<slug>[0-9]+(?:-[^\s/?#:""'<>\\]*)?)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Slug();
}
