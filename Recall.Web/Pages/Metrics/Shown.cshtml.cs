using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Recall.Web.Services.Metrics;

namespace Recall.Web.Pages.Metrics;

/// <summary>
/// Where a visitor's browser confirms a page view (<c>js/tvdb-view.js</c>,
/// with <c>navigator.sendBeacon</c>): the page's signed token, posted once the
/// page has loaded and is shown, counts one
/// <see cref="SiteMetricKeys.ConfirmedView"/> of its page type.
/// <para>
/// A beacon carries no form of ours, and a visitor's page sets no antiforgery
/// cookie (the landing and Privacy pages set no cookie at all), so this page,
/// like <see cref="Digest.OneClickModel"/>, accepts a POST without an
/// antiforgery token: the signed, single-use token is the authorisation, and
/// all it can do is add one to a count. The answer is 204 whatever was sent,
/// with no body and no cookie; nothing from the request but the token's page
/// type is used, and a crawler's request counts nothing.
/// </para>
/// </summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public sealed class ShownModel(PageViewTokens tokens, ISiteMetrics metrics) : PageModel
{
    public IActionResult OnGet() => NotFound();

    public IActionResult OnPost([FromForm] string? token)
    {
        if (!CrawlerUserAgents.IsCrawler(Request) && tokens.TryConfirm(token, out var page))
            metrics.Increment(SiteMetricKeys.ConfirmedView(page));

        return new NoContentResult();
    }
}
