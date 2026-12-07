using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Recall.Web.Infrastructure.Authentication;
using Recall.Web.Infrastructure.External;
using Recall.Web.Infrastructure.External.Omdb;
using Recall.Web.Infrastructure.External.TheTvDb;
using Recall.Web.Infrastructure.Mail;
using Recall.Web.Infrastructure.Persistence.OmdbCache;
using Recall.Web.Infrastructure.Push;
using Recall.Web.Infrastructure.Persistence.Repositories;
using Recall.Web.Infrastructure.Persistence.TvdbCache;
using Recall.Web.Services.Digest;
using Recall.Web.Services;
using Recall.Web.Services.Authentication;
using Recall.Web.Services.External.Omdb;
using Recall.Web.Services.External.TheTvDb;
using Recall.Web.Services.Favorites;
using Recall.Web.Services.Health;
using Recall.Web.Services.Import;
using Recall.Web.Services.Notifications;
using Recall.Web.Services.Push;
using Recall.Web.Services.Sitemap;
using Recall.Web.Services.Discover;
using Recall.Web.Services.Metrics;
using Recall.Web.Services.PendingActions;
using Recall.Web.Services.Stats;
using Recall.Web.Services.WatchTracking;

namespace Recall.Web.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddTheTvDb(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<TheTvDbOptions>(configuration.GetSection(TheTvDbOptions.SectionName));

        // Must outlive the transient typed client: it holds the bearer token and
        // the shared request throttle (see TheTvDbClientState).
        services.TryAddSingleton<TheTvDbClientState>();

        services.AddHttpClient<ITheTvDbApiClient, TheTvDbApiClient>((sp, client) =>
        {
            var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TheTvDbOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl);
            client.DefaultRequestHeaders.Accept.Add(new("application/json"));
            // No limit here: TheTvDbApiClient times each attempt itself (8 s, or
            // what the call asks for, such as Discover's filter lists), since a
            // request can only shorten HttpClient.Timeout, never lengthen it.
            // Retries are run by the client around each throttled attempt (see
            // ExternalHttpResilience), not inside this HttpClient.
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        });

        services.AddTheTvDbRetryPipeline();

        services.AddScoped<ITheTvDbService, TheTvDbService>();
        return services;
    }

    /// <summary>
    /// OMDb enrichment: the typed API client plus the snapshot stores. Series and
    /// movies are fetched by the hourly OMDb jobs; an episode is fetched on demand
    /// the first time a signed-in user opens it (never for an anonymous request).
    /// Every caller draws on the shared <see cref="IOmdbRequestBudget"/>.
    /// </summary>
    public static IServiceCollection AddOmdb(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OmdbOptions>(configuration.GetSection(OmdbOptions.SectionName));

        services.AddHttpClient<IOmdbApiClient, OmdbApiClient>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<OmdbOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl);
            client.DefaultRequestHeaders.Accept.Add(new("application/json"));
            // Overall budget for one call, its single retry included.
            client.Timeout = ExternalHttpResilience.OmdbOverallTimeout;
        }).AddOmdbResilience();

        services.AddScoped<IOmdbSnapshotStore, OmdbSnapshotStore>();
        services.AddScoped<IEpisodeOmdbSnapshotStore, EpisodeOmdbSnapshotStore>();
        services.AddScoped<IMovieOmdbSnapshotStore, MovieOmdbSnapshotStore>();
        services.AddSingleton<IOmdbRequestBudget, OmdbRequestBudget>();
        return services;
    }

    /// <summary>
    /// The weekly email digest: its options, and the check that it cannot be
    /// switched on half-configured. Digest emails are sent by a background job,
    /// which has no request to build links from, so an enabled digest without
    /// <c>Site:BaseUrl</c> would mail out links that lead nowhere. That fails
    /// startup instead.
    /// </summary>
    public static IServiceCollection AddWeeklyDigest(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<DigestOptions>(configuration.GetSection(DigestOptions.SectionName));
        services.Configure<SiteOptions>(configuration.GetSection(SiteOptions.SectionName));
        services.AddSingleton<IDigestUnsubscribeTokens, DigestUnsubscribeTokens>();
        services.AddScoped<IDigestRepository, DigestRepository>();
        services.AddScoped<IDigestComposer, DigestComposer>();
        services.AddScoped<IWeeklyDigestService, WeeklyDigestService>();

        var digest = configuration.GetSection(DigestOptions.SectionName).Get<DigestOptions>() ?? new DigestOptions();
        var site = configuration.GetSection(SiteOptions.SectionName).Get<SiteOptions>() ?? new SiteOptions();

        if (digest.Enabled && site.NormalizedBaseUrl is null)
        {
            throw new InvalidOperationException(
                "Digest:Enabled is true but Site:BaseUrl is not set to an absolute http(s) address " +
                "(for example https://recall.nu). The weekly digest needs it for the links in its emails. " +
                "Set Site__BaseUrl, or set Digest__Enabled=false.");
        }

        if (digest.HourUtc is < 0 or > 23)
            throw new InvalidOperationException($"Digest:HourUtc must be between 0 and 23, but is {digest.HourUtc}.");

        return services;
    }

    public static IServiceCollection AddApplicationServices(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        // The clock every air-date check reads (AirDate.Today); tests substitute a fixed one.
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<ITrackedSeriesRepository, TrackedSeriesRepository>();
        services.AddScoped<IEpisodeWatchRepository, EpisodeWatchRepository>();
        services.AddScoped<ILikeRepository, LikeRepository>();
        services.AddScoped<IMovieWatchRepository, MovieWatchRepository>();
        services.AddScoped<ITrackedMovieRepository, TrackedMovieRepository>();
        services.AddScoped<IDiscoverListRepository, DiscoverListRepository>();
        services.AddScoped<IDiscoverUserRepository, DiscoverUserRepository>();
        services.AddScoped<IMovieTrackingService, MovieTrackingService>();
        services.AddScoped<IRatingRepository, RatingRepository>();
        services.AddScoped<IWatchProgressService, WatchProgressService>();
        services.AddScoped<ISeriesLibraryService, SeriesLibraryService>();
        // When a series in the queue counts as "haven't watched in a while" (ContinueWatchingOrder.Arrange).
        services.AddOptions<LibraryOptions>().BindConfiguration(LibraryOptions.SectionName);
        services.AddScoped<IStatsService, StatsService>();
        // Discover: the lists the daily job fetches, and the settings of its rows.
        services.AddOptions<DiscoverOptions>().BindConfiguration(DiscoverOptions.SectionName);
        services.AddScoped<IDiscoverListRefresher, DiscoverListRefresher>();
        services.AddScoped<IDiscoverService, DiscoverService>();
        services.AddScoped<IFavoritesService, FavoritesService>();
        services.AddScoped<ITvdbSnapshotStore, TvdbSnapshotStore>();
        services.AddScoped<ISitemapService, SitemapService>();
        services.AddScoped<IDbHealthProbe, DbHealthProbe>();

        return services;
    }

    /// <summary>
    /// In-app notifications: the repository plus <see cref="NotificationService"/>.
    /// The app resolves the service to read/mark notifications; the
    /// <c>NewEpisodeNotificationTimer</c> job resolves it to raise them.
    /// </summary>
    public static IServiceCollection AddNotifications(this IServiceCollection services)
    {
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<INotificationService, NotificationService>();

        return services;
    }

    /// <summary>
    /// Web Push notifications: the options, the subscription repository, the
    /// sender (a typed client) and <see cref="PushNotificationService"/>.
    /// Off unless <c>Push:Enabled</c> is set, and then only with a VAPID key
    /// pair that belongs together and a <c>mailto:</c> subject; anything less
    /// fails startup with a message that says what to set, since a push signed
    /// with a broken key is rejected by every push service without a word.
    /// </summary>
    public static IServiceCollection AddPush(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<PushOptions>(configuration.GetSection(PushOptions.SectionName));
        services.AddScoped<IPushSubscriptionRepository, PushSubscriptionRepository>();
        services.AddScoped<IPushNotificationService, PushNotificationService>();

        // A push service answers at once or not at all. No redirects: the
        // request goes to the subscription's endpoint and nowhere else.
        services.AddHttpClient<IPushSender, WebPushSender>(client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        var push = configuration.GetSection(PushOptions.SectionName).Get<PushOptions>() ?? new PushOptions();
        if (push.Enabled && VapidKeys.Problem(push) is { } problem)
        {
            throw new InvalidOperationException(
                $"Push:Enabled is true, but the push settings cannot be used: {problem} " +
                "Generate a key pair once with `dotnet run --project Recall.Web -- generate-vapid-keys`, " +
                "then set Push__PublicKey, Push__PrivateKey and Push__Subject (mailto:you@example.com), " +
                "or set Push__Enabled=false.");
        }

        return services;
    }

    /// <summary>
    /// Outbound mail: the queue repository plus <see cref="MailService"/>, which
    /// both the app (to enqueue) and the <c>MailTimer</c> job (to send) resolve.
    /// </summary>
    public static IServiceCollection AddMail(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MailOptions>(configuration.GetSection(MailOptions.SectionName));
        services.AddScoped<IEmailRepository, EmailRepository>();
        services.AddScoped<IMailService, MailService>();

        return services;
    }

    /// <summary>
    /// Bulk import of an IMDb list export: the queue repository plus
    /// <see cref="WatchlistImportService"/>, which both the upload page (to
    /// enqueue) and the <c>WatchlistImportTimer</c> job (to drain) resolve.
    /// </summary>
    public static IServiceCollection AddWatchlistImport(this IServiceCollection services)
    {
        services.AddScoped<IWatchlistImportRepository, WatchlistImportRepository>();
        services.AddScoped<IWatchlistImportService, WatchlistImportService>();

        return services;
    }

    /// <summary>
    /// Passwordless (magic-link) sign-in: the token repository plus
    /// <see cref="IPasswordlessAuthService"/>, backed by the in-memory
    /// <see cref="ILoginAbuseGuard"/> (per-address/site-wide volumetric caps) and
    /// the Cloudflare Turnstile CAPTCHA verifier used on the login page. Cookie
    /// authentication itself is wired up separately, in <c>AddCookieAuthentication</c>.
    /// </summary>
    public static IServiceCollection AddPasswordlessAuth(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<LoginTokenOptions>(configuration.GetSection(LoginTokenOptions.SectionName));
        services.Configure<TurnstileOptions>(configuration.GetSection(TurnstileOptions.SectionName));
        services.AddScoped<ILoginTokenRepository, LoginTokenRepository>();
        services.AddScoped<IPasswordlessAuthService, PasswordlessAuthService>();
        // What a signed-out visitor pressed on a Details page, done after they sign in.
        services.AddSingleton<IPendingActions, PendingActions>();
        services.AddScoped<IPendingActionService, PendingActionService>();
        services.AddSingleton<ILoginAbuseGuard, LoginAbuseGuard>();
        // No retry (it's a POST, and a human can just resubmit the form) — but
        // don't let a slow Cloudflare hold the sign-in request for the default 100 s.
        services.AddHttpClient<ITurnstileVerifier, TurnstileVerifier>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        });

        return services;
    }

    /// <summary>
    /// The site metrics: anonymous daily counts kept in memory
    /// (<see cref="SiteMetricsBuffer"/>, which is <see cref="ISiteMetrics"/>)
    /// and written to <c>site_metric_daily</c> every minute and at shutdown by
    /// <see cref="SiteMetricsFlusher"/>. Page views are counted by
    /// <c>PageViewMetricsMiddleware</c>.
    /// </summary>
    public static IServiceCollection AddSiteMetrics(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<SiteMetricsBuffer>();
        services.AddSingleton<ISiteMetrics>(sp => sp.GetRequiredService<SiteMetricsBuffer>());
        services.AddSingleton<PageViewTokens>();
        services.AddScoped<ISiteMetricRepository, SiteMetricRepository>();
        services.AddSingleton<SiteMetricsFlusher>();
        services.AddHostedService(sp => sp.GetRequiredService<SiteMetricsFlusher>());
        return services;
    }
}