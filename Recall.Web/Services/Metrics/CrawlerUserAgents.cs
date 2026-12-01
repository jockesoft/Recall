using System.Text.RegularExpressions;

namespace Recall.Web.Services.Metrics;

/// <summary>
/// Whether a request comes from a crawler, by its user agent: the one rule,
/// for the site metrics and anything else that asks. A view from one is
/// counted as <see cref="SiteMetricKeys.CrawlerView"/> and under no page type,
/// so the funnel counts people. The user agent is only looked at, never kept.
/// A crawler is
/// <list type="bullet">
/// <item>a request without a user agent (every browser sends one),</item>
/// <item>one of the <see cref="Named"/> crawlers,</item>
/// <item>anything with one of the <see cref="Words"/> crawlers use for
/// themselves, which is what catches those nobody has listed,</item>
/// <item>one of the <see cref="Monitors"/>.</item>
/// </list>
/// All matched anywhere in the user agent, ignoring case, once the names in
/// <see cref="Exceptions"/> have been taken out of it.
/// </summary>
public static class CrawlerUserAgents
{
    /// <summary>
    /// When the rule went from the named list alone to this one: the UTC date
    /// of the deploy. Counts before it hold some crawlers as visitors, and
    /// <c>/Admin/Metrics</c> says so. Change it with the rule.
    /// </summary>
    public static readonly DateOnly WidenedOn = new(2026, 12, 1);

    /// <summary>
    /// Known search engines, link previews and AI crawlers. Most are caught by
    /// a word as well; the list says who they are, and holds the ones whose
    /// names say nothing (WhatsApp, ChatGPT-User).
    /// </summary>
    public static IReadOnlyList<string> Named { get; } =
    [
        "Googlebot", "Google-InspectionTool", "Storebot-Google", "AdsBot-Google", "Mediapartners-Google",
        "bingbot", "BingPreview", "DuckDuckBot", "YandexBot", "Baiduspider", "Applebot", "Slurp",
        "facebookexternalhit", "meta-webindexer", "meta-externalagent",
        "Twitterbot", "LinkedInBot", "Slackbot", "Discordbot", "WhatsApp", "TelegramBot",
        "AhrefsBot", "SemrushBot", "MJ12bot", "DotBot", "PetalBot", "SeznamBot", "Bytespider",
        "GPTBot", "ChatGPT-User", "OAI-SearchBot", "ClaudeBot", "Claude-User", "PerplexityBot", "ExaSearchBot", "CCBot", "Amazonbot"
    ];

    /// <summary>What crawlers call themselves.</summary>
    public static IReadOnlyList<string> Words { get; } =
    [
        "bot", "crawl", "spider", "slurp", "webindexer", "externalagent", "externalhit", "headless", "preview"
    ];

    /// <summary>Uptime and monitoring checks.</summary>
    public static IReadOnlyList<string> Monitors { get; } =
    [
        "Uptime-Kuma", "Pingdom", "StatusCake", "Site24x7", "Zabbix", "check_http"
    ];

    /// <summary>
    /// Names that hold one of the words above but belong to people's devices.
    /// Only the name itself is overlooked, where it starts a word: a crawler
    /// that mentions one is still a crawler by the rest of its user agent, and
    /// so is one whose own name merely ends with it ("FocuBot").
    /// </summary>
    public static IReadOnlyList<string> Exceptions { get; } =
    [
        "CUBOT"   // Android phones: "Android 12; CUBOT KINGKONG 7"
    ];

    private static readonly string[] AllTokens = [.. Named, .. Words, .. Monitors];

    private static readonly Regex ExceptionNames = new(
        $"(?<![a-z0-9])(?:{string.Join('|', Exceptions.Select(Regex.Escape))})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool IsCrawler(HttpRequest request) => IsCrawler(request.Headers.UserAgent.ToString());

    public static bool IsCrawler(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
            return true;

        var judged = ExceptionNames.Replace(userAgent, " ");

        foreach (var token in AllTokens)
        {
            if (judged.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
