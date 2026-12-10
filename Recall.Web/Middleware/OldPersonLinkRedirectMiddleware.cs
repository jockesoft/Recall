using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Recall.Web.Services.External.TheTvDb;

namespace Recall.Web.Middleware;

/// <summary>
/// Sends the person links our Details pages printed before 2026-12-01 on to
/// TheTVDB. A movie's credits carried only the person's slug
/// ("300345-gary-sinise"), which as an <c>href</c> resolved to
/// <c>/Movies/Details/300345-gary-sinise</c>; <see cref="PersonUrl"/> fixed the
/// links, but search engines and visitors from them still ask for the old
/// addresses. A GET (or HEAD) of exactly <c>/{Movies|Series|Episodes}/Details/{digits}-{slug}</c>,
/// the slug lowercase ASCII letters, digits and hyphens, is answered with a 301
/// to <c>https://thetvdb.com/people/{digits}-{slug}</c>.
/// <para>
/// The target is built only from the matched characters, so it can never point
/// anywhere but a person on TheTVDB. The match is made on the request target as
/// the client sent it, so a percent-encoded character, a query string, a
/// trailing slash or any other near miss is not redirected and goes on to
/// routing, where it is the 404 it always was (the pages take <c>{id:int}</c>).
/// It runs before routing: no page, no rate limiter, no call to TheTVDB or OMDb,
/// and no page view in the site metrics.
/// </para>
/// </summary>
public sealed partial class OldPersonLinkRedirectMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (TryGetTarget(context.Request, context.Features.Get<IHttpRequestFeature>()?.RawTarget, out var target))
        {
            context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            context.Response.Headers.Location = target;
            return Task.CompletedTask;
        }

        return next(context);
    }

    /// <summary>
    /// The TheTVDB address an old person link stands for, or false. Matched
    /// against <paramref name="rawTarget"/> (the request line's path and query,
    /// still encoded) when the server gives it, else against the decoded path
    /// with no query string at all.
    /// </summary>
    public static bool TryGetTarget(HttpRequest request, string? rawTarget, out string target)
    {
        target = "";

        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            return false;

        if (request.PathBase.HasValue)
            return false;

        string candidate;
        if (!string.IsNullOrEmpty(rawTarget))
        {
            candidate = rawTarget;
        }
        else
        {
            if (request.QueryString.HasValue)
                return false;
            candidate = request.Path.Value ?? "";
        }

        var match = OldPersonPath().Match(candidate);
        if (!match.Success)
            return false;

        target = PersonUrl.BaseUrl + match.Groups["person"].Value;
        return true;
    }

    /// <summary>
    /// The whole request target, case-sensitive: "/Movies/Details/300345-gary-sinise".
    /// <c>[0-9]</c> and <c>[a-z]</c> rather than <c>\d</c> and a case-insensitive
    /// match, so only ASCII gets through; <c>\z</c> rather than <c>$</c>, which
    /// would also allow a trailing newline. The lengths only bound the work.
    /// </summary>
    [GeneratedRegex(@"\A/(?:Movies|Series|Episodes)/Details/(?<person>[0-9]{1,10}-[a-z0-9-]{1,200})\z", RegexOptions.CultureInvariant)]
    private static partial Regex OldPersonPath();
}
