using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Recall.Web.Services.Metrics;

/// <summary>
/// The signed token a visitor's page carries so the browser can confirm the
/// view (<see cref="SiteMetricKeys.ConfirmedView"/>): some scrapers send an
/// ordinary browser's user agent, so a view the server sent is not proof that
/// a person saw it, but such scrapers do not run the page's script.
/// <para>
/// The value is "v1|{page type}|{issued ticks}|{nonce}", protected with Data
/// Protection under its own purpose, so a token that was changed, or made for
/// another purpose or key ring, does not unprotect. It holds the page type and
/// nothing about the visitor; the issue time limits it to
/// <see cref="Lifetime"/>, and the random nonce lets each token confirm one
/// view only (a replayed token counts nothing). The nonces seen are kept in
/// memory for the token's lifetime: one app instance, a permanent assumption.
/// </para>
/// </summary>
public sealed class PageViewTokens(
    IDataProtectionProvider dataProtection,
    TimeProvider timeProvider,
    ILogger<PageViewTokens> logger)
{
    /// <summary>How long after the page was sent its view can still be confirmed.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>The Data Protection purpose. Public for the tests that sign values of their own.</summary>
    public const string Purpose = "Recall.PageView.v1";

    /// <summary>Anything longer is not one of ours and is not unprotected at all.</summary>
    public const int MaxLength = 512;

    private const string Version = "v1";

    /// <summary>A token issued this far ahead of the server's clock is refused (it cannot be one of ours).</summary>
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _used = new(StringComparer.Ordinal);
    private DateTimeOffset _nextPrune = DateTimeOffset.MinValue;

    /// <summary>A new token for one view of a page of this type.</summary>
    public string Issue(SitePage page)
    {
        var plain = string.Join('|',
            Version,
            page.ToString(),
            timeProvider.GetUtcNow().UtcTicks.ToString(CultureInfo.InvariantCulture),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));

        return _protector.Protect(plain);
    }

    /// <summary>
    /// The page type of a valid, unexpired token not used before, which is
    /// then used up; false for anything else (missing, too long, changed,
    /// another purpose's, a page type that is not one by name, too old, from
    /// the future, or already used).
    /// </summary>
    public bool TryConfirm(string? token, out SitePage page)
    {
        page = default;
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxLength)
            return false;

        string plain;
        try
        {
            plain = _protector.Unprotect(token);
        }
        catch (CryptographicException)
        {
            logger.LogDebug("A page-view token did not unprotect (changed, or from another key ring) and was ignored.");
            return false;
        }

        var parts = plain.Split('|');
        if (parts.Length != 4 || parts[0] != Version)
            return false;

        // By name only: "1" is a defined value of the enum too, and is not allowed.
        if (!Enum.TryParse(parts[1], ignoreCase: false, out SitePage parsed)
            || !Enum.IsDefined(parsed)
            || int.TryParse(parts[1], out _))
        {
            return false;
        }

        if (!long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return false;
        }

        var now = timeProvider.GetUtcNow();
        var issued = new DateTimeOffset(ticks, TimeSpan.Zero);
        var age = now - issued;
        if (age < -ClockSkew || age > Lifetime)
            return false;

        if (parts[3].Length == 0)
            return false;

        Prune(now);
        if (!_used.TryAdd(parts[3], issued + Lifetime + ClockSkew))
            return false;

        page = parsed;
        return true;
    }

    /// <summary>Forgets nonces whose token has expired, at most once a minute.</summary>
    private void Prune(DateTimeOffset now)
    {
        if (now < _nextPrune)
            return;

        _nextPrune = now + TimeSpan.FromMinutes(1);
        foreach (var entry in _used)
        {
            if (entry.Value < now)
                _used.TryRemove(entry.Key, out _);
        }
    }

    /// <summary>
    /// The token for the page being rendered, or null when this render is not
    /// a visitor's view the server counts: the layout calls it, and the same
    /// rules as <see cref="Middleware.PageViewMetricsMiddleware"/> apply
    /// (a GET of a Razor page that is about to answer 200, not a crawler),
    /// plus one: only visitors' views are confirmed.
    /// </summary>
    public string? ForRender(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated == true
            || Middleware.PageViewMetricsMiddleware.CountedPage(context, checkContentType: false) is not { } page)
        {
            return null;
        }

        return Issue(page);
    }
}
