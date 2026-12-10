using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Recall.Web.Middleware;

namespace Recall.Tests.Middleware;

/// <summary>
/// Which requests <see cref="OldPersonLinkRedirectMiddleware"/> sends on to
/// TheTVDB, judged on the request target exactly as a client sent it (Kestrel's
/// <c>RawTarget</c>), so percent-encoding is seen before it is decoded. The
/// same rule through the real pipeline is in <c>OldPersonLinkRedirectPipelineTests</c>.
/// </summary>
[TestFixture]
public sealed class OldPersonLinkRedirectMiddlewareTests
{
    private static async Task<(HttpContext Context, bool CalledNext)> RunAsync(string rawTarget, string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;

        var queryAt = rawTarget.IndexOf('?');
        var rawPath = queryAt < 0 ? rawTarget : rawTarget[..queryAt];
        // Decoded, as Kestrel does; an absolute-form target ("https://host/…") gives its path.
        context.Request.Path = rawPath.StartsWith('/')
            ? PathString.FromUriComponent(rawPath)
            : PathString.FromUriComponent(new Uri(rawPath));
        if (queryAt >= 0)
            context.Request.QueryString = new QueryString(rawTarget[queryAt..]);
        context.Features.Get<IHttpRequestFeature>()!.RawTarget = rawTarget;

        var calledNext = false;
        var middleware = new OldPersonLinkRedirectMiddleware(_ =>
        {
            calledNext = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);
        return (context, calledNext);
    }

    [TestCase("/Movies/Details/300345-gary-sinise", "https://thetvdb.com/people/300345-gary-sinise")]
    [TestCase("/Movies/Details/261868-lorenzo-lamas", "https://thetvdb.com/people/261868-lorenzo-lamas")]
    [TestCase("/Series/Details/300345-gary-sinise", "https://thetvdb.com/people/300345-gary-sinise")]
    [TestCase("/Episodes/Details/261868-lorenzo-lamas", "https://thetvdb.com/people/261868-lorenzo-lamas")]
    [TestCase("/Movies/Details/7-50-cent", "https://thetvdb.com/people/7-50-cent")]
    public async Task AnOldPersonLink_Should_BeAPermanentRedirectToThePersonOnTheTvDb(string rawTarget, string expected)
    {
        var (context, calledNext) = await RunAsync(rawTarget);

        calledNext.Should().BeFalse("the redirect answers on its own, before routing");
        context.Response.StatusCode.Should().Be(StatusCodes.Status301MovedPermanently);
        context.Response.Headers.Location.ToString().Should().Be(expected);
    }

    [Test]
    public async Task AHeadRequest_Should_BeRedirectedLikeAGet()
    {
        var (context, calledNext) = await RunAsync("/Movies/Details/300345-gary-sinise", HttpMethods.Head);

        calledNext.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status301MovedPermanently);
    }

    [TestCase("POST")]
    [TestCase("PUT")]
    [TestCase("DELETE")]
    public async Task AnotherMethod_Should_GoOnToRouting(string method)
    {
        var (context, calledNext) = await RunAsync("/Movies/Details/300345-gary-sinise", method);

        calledNext.Should().BeTrue();
        context.Response.Headers.Location.Should().BeEmpty();
    }

    [TestCase("/Movies/Details/300345-Gary-Sinise", TestName = "Uppercase in the slug")]
    [TestCase("/movies/details/300345-gary-sinise", TestName = "Lowercase prefix")]
    [TestCase("/MOVIES/Details/300345-gary-sinise", TestName = "Uppercase prefix")]
    [TestCase("/Movies/Details/300345-gary.sinise", TestName = "A dot")]
    [TestCase("/Movies/Details/300345-gary-sinise.html", TestName = "A file extension")]
    [TestCase("/Movies/Details/300345-gary/sinise", TestName = "A slash inside")]
    [TestCase("/Movies/Details/300345-gary-sinise/", TestName = "A trailing slash")]
    [TestCase("//Movies/Details/300345-gary-sinise", TestName = "A double leading slash")]
    [TestCase("/Movies/Details//300345-gary-sinise", TestName = "A double slash before the id")]
    [TestCase("/Movies/Details/300345-gary%2Dsinise", TestName = "An encoded hyphen")]
    [TestCase("/Movies/Details/%33300345-gary-sinise", TestName = "An encoded digit")]
    [TestCase("/Movies/Details/300345-gary%2Fsinise", TestName = "An encoded slash")]
    [TestCase("/Movies/Details/300345-gary%20sinise", TestName = "An encoded space")]
    [TestCase("/Movies/Details/300345-g%C3%A4ry", TestName = "An encoded non-ASCII letter")]
    [TestCase("/Movies/Details/300345-gary-sinise%0A", TestName = "An encoded newline at the end")]
    [TestCase("/Movies/Details/300345-gary-sinise?x=1", TestName = "A query string")]
    [TestCase("/Movies/Details/300345-gary-sinise?", TestName = "An empty query string")]
    [TestCase("/Movies/Details/300345", TestName = "A bare number")]
    [TestCase("/Movies/Details/300345-", TestName = "No slug after the hyphen")]
    [TestCase("/Movies/Details/-gary-sinise", TestName = "No id before the hyphen")]
    [TestCase("/Movies/Details/gary-sinise", TestName = "A slug without an id")]
    [TestCase("/Movies/Details/300345gary-sinise", TestName = "No hyphen after the id")]
    [TestCase("/Movies/Details/300345_gary_sinise", TestName = "Underscores")]
    [TestCase("/Movies/Details/12345678901-gary-sinise", TestName = "An id of eleven digits")]
    [TestCase("/Movies/300345-gary-sinise", TestName = "Not under Details")]
    [TestCase("/People/Details/300345-gary-sinise", TestName = "Another section")]
    [TestCase("/Movies/Details/300345-gary-sinise/evil.example", TestName = "A host after the slug")]
    [TestCase("https://evil.example/Movies/Details/300345-gary-sinise", TestName = "An absolute-form target")]
    public async Task ANearMiss_Should_GoOnToRouting_WithNoRedirect(string rawTarget)
    {
        var (context, calledNext) = await RunAsync(rawTarget);

        calledNext.Should().BeTrue("anything but an exact old person link is left to routing, where it is a 404 or the real page");
        context.Response.Headers.Location.Should().BeEmpty();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, "the middleware itself set nothing");
    }

    [Test]
    public void WithoutARawTarget_TheDecodedPath_Should_BeMatched_AndAnyQueryStringRefused()
    {
        var plain = new DefaultHttpContext();
        plain.Request.Method = "GET";
        plain.Request.Path = "/Movies/Details/300345-gary-sinise";

        OldPersonLinkRedirectMiddleware.TryGetTarget(plain.Request, rawTarget: null, out var target).Should().BeTrue();
        target.Should().Be("https://thetvdb.com/people/300345-gary-sinise");

        var withQuery = new DefaultHttpContext();
        withQuery.Request.Method = "GET";
        withQuery.Request.Path = "/Movies/Details/300345-gary-sinise";
        withQuery.Request.QueryString = new QueryString("?x=1");

        OldPersonLinkRedirectMiddleware.TryGetTarget(withQuery.Request, rawTarget: null, out _).Should().BeFalse();
    }
}
