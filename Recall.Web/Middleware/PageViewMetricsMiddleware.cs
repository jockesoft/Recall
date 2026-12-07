using Microsoft.AspNetCore.Mvc.RazorPages;
using Recall.Web.Services.Metrics;

namespace Recall.Web.Middleware;

/// <summary>
/// Counts page views for the site metrics: a GET of a Razor page that ended
/// in a 200 with an HTML body, by page type and whether the visitor was
/// signed in (the "served" views), or as a crawler's view. A visitor's view is
/// confirmed separately, by the browser (<see cref="PageViewTokens"/>). Static files, JSON handlers, the sitemap,
/// redirects and error pages are not views. Nothing about the request is kept
/// but the count (<see cref="SiteMetricKeys"/>). After authentication in the
/// pipeline, so it knows who is signed in.
/// </summary>
public sealed class PageViewMetricsMiddleware(RequestDelegate next, ISiteMetrics metrics)
{
    /// <summary>
    /// Set by the sign-in page to the funnel key its view also counts under
    /// (<see cref="SiteMetricKeys.SignInPageWithAction"/> or
    /// <see cref="SiteMetricKeys.SignInPageDirect"/>), so that, like every
    /// view, it is counted only for a page that rendered and not for a crawler.
    /// </summary>
    public const string FunnelViewItem = "Recall.SiteMetrics.FunnelView";

    public async Task InvokeAsync(HttpContext context)
    {
        await next(context);

        if (!IsPageView(context, checkContentType: true, out var page))
            return;

        if (CrawlerUserAgents.IsCrawler(context.Request))
        {
            metrics.Increment(SiteMetricKeys.CrawlerView);
            return;
        }

        metrics.Increment(SiteMetricKeys.ServedView(PageOf(page.ViewEnginePath), context.User.Identity?.IsAuthenticated == true));

        if (context.Items[FunnelViewItem] is string funnelKey)
            metrics.Increment(funnelKey);
    }

    /// <summary>
    /// The page type of a request that is (or, while its page renders, is about
    /// to be) a view counted under <see cref="SiteMetricKeys.ServedView"/>, or
    /// null: not a page view, or a crawler's. While the page renders its content
    /// type is not set yet, so the layout (<see cref="PageViewTokens.ForRender"/>)
    /// passes false for <paramref name="checkContentType"/>; a page drawn in the
    /// layout is HTML.
    /// </summary>
    public static SitePage? CountedPage(HttpContext context, bool checkContentType) =>
        IsPageView(context, checkContentType, out var page) && !CrawlerUserAgents.IsCrawler(context.Request)
            ? PageOf(page.ViewEnginePath)
            : null;

    private static bool IsPageView(HttpContext context, bool checkContentType, out PageActionDescriptor page)
    {
        page = null!;
        if (!HttpMethods.IsGet(context.Request.Method)
            || context.Response.StatusCode != StatusCodes.Status200OK
            || (checkContentType && context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) != true)
            || context.GetEndpoint()?.Metadata.GetMetadata<PageActionDescriptor>() is not { } descriptor)
        {
            return false;
        }

        page = descriptor;
        return true;
    }

    /// <summary>"/Series/Details" is a series page; anything not named is <see cref="SitePage.Other"/>.</summary>
    public static SitePage PageOf(string? viewEnginePath) => viewEnginePath switch
    {
        "/Index" => SitePage.Landing,
        "/Series/Details" => SitePage.Series,
        "/Movies/Details" => SitePage.Movie,
        "/Episodes/Details" => SitePage.Episode,
        "/Discover" => SitePage.Discover,
        "/Search" => SitePage.Search,
        "/Account/Login" => SitePage.Login,
        _ => SitePage.Other
    };
}
