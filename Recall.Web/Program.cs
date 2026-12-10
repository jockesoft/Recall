using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Recall.Web.Extensions;
using Recall.Web.Infrastructure.Hosting;
using Recall.Web.Infrastructure.Persistence;
using Recall.Web.Infrastructure.Persistence.Repositories;
using Recall.Web.Infrastructure.Push;
using Recall.Web.Middleware;
using Recall.Web.Services.Health;
using Serilog;

// English-only site: don't inherit the host's language for dates and numbers.
AppCulture.PinToEnglish();

// One-off helper, not part of the app: prints a new VAPID key pair for the
// Push settings and exits (README, "Enabling push notifications").
//   dotnet run --project Recall.Web -- generate-vapid-keys
if (args is ["generate-vapid-keys"])
{
    var keys = VapidKeys.Generate();
    Console.WriteLine($"Push__PublicKey={keys.PublicKey}");
    Console.WriteLine($"Push__PrivateKey={keys.PrivateKey}");
    return;
}

// The container's healthcheck (HEALTHCHECK in Dockerfile.prod), since the
// hardened runtime image has no shell or curl: asks the running app's
// /health/live on its own port and exits 0 or 1. Before CreateBuilder, so it
// starts nothing and reads no configuration.
//   dotnet /app/Recall.Web.dll healthcheck
if (args is [HealthProbe.Command])
{
    Environment.ExitCode = await HealthProbe.RunAsync(HealthProbe.PortFrom(
        urls: Environment.GetEnvironmentVariable("ASPNETCORE_URLS"),
        httpPorts: Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")));
    return;
}

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, configuration) =>
{
    configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext();
});

// Add services to the container.
builder.Services.AddRazorPages();
builder.Services.AddAntiforgery();
builder.Services.AddHttpContextAccessor();

builder.Services.AddTrustedForwardedHeaders(builder.Configuration);

builder.Services.AddCookieAuthentication();
builder.Services.AddAuthorization();

builder.Services.AddRedisCache(builder.Configuration);
builder.Services.AddPostgres(builder.Configuration);

#if DEBUG
builder.Services.AddDatabaseDeveloperPageExceptionFilter();
#endif

// Add TheTVDB integration
builder.Services.AddTheTvDb(builder.Configuration);
builder.Services.AddOmdb(builder.Configuration);
builder.Services.AddApplicationServices();
builder.Services.AddWeeklyDigest(builder.Configuration);
builder.Services.AddNotifications();
builder.Services.AddPush(builder.Configuration);
builder.Services.AddMail(builder.Configuration);
builder.Services.AddWatchlistImport();
builder.Services.AddSiteMetrics();

// Deep health probe for uptime monitoring — GET /health returns 200 "Healthy"
// while Postgres answers a bare SELECT 1, 503 "Unhealthy" otherwise.
builder.Services.AddHealthChecks()
    .AddCheck<DbHealthCheck>("database", tags: ["ready"]);
builder.Services.AddPasswordlessAuth(builder.Configuration);
builder.Services.AddRateLimiting();

builder.Services.AddScoped<IAppUserRepository, AppUserRepository>();

builder.Services.AddScheduledJobs(builder.Configuration);

var app = builder.Build();

// Production keeps its Data Protection keys on a bind mount (compose.prod.yml).
// If the app cannot write there, the framework would quietly use keys it
// cannot keep, signing everyone out on every deploy and breaking every
// unsubscribe link already sent; stop instead, so the deploy's --wait fails.
if (app.Environment.IsProduction()
    && !DataProtectionKeyFolder.Verify(
        FileSystemXmlRepository.DefaultKeyStorageDirectory?.FullName,
        app.Services.GetRequiredService<ILogger<Program>>()))
{
    Environment.ExitCode = 1;
    await app.DisposeAsync();   // flushes the log sinks, so the reason is on disk too
    return;
}

// Bring the database schema up to the current model before serving traffic.
// In Production an empty database (no applied migrations) stops the app
// instead: it means the compose file points at the wrong volume, not that
// the schema should be created (Database:AllowEmptyDatabase for a first install).
if (!await app.MigrateDatabaseAsync())
{
    Environment.ExitCode = 1;
    await app.DisposeAsync();   // flushes the log sinks, so the reason is on disk too
    return;
}

//app.UseSerilogRequestLogging();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage(); // or app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler(errorApp =>
    {
        errorApp.Run(async context =>
        {
            var exceptionHandlerPathFeature =
                context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();

            var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
            logger.LogError(exceptionHandlerPathFeature?.Error, "Unhandled exception");

            context.Response.Redirect("/Error");
        });
    });

    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseForwardedHeaders();
app.UseHttpsRedirection();

// Person links printed under our Details pages before 2026-12-01
// ("/Movies/Details/300345-gary-sinise") are sent on to TheTVDB with a 301,
// before routing, so they reach no page and are not counted as page views.
app.UseMiddleware<OldPersonLinkRedirectMiddleware>();

// A response that ends with an error status and no body (an unknown URL, a
// rejected form, a rate limit) is re-run as Pages/Status, so the visitor gets
// a page inside the layout with the original status code instead of a blank one.
app.UseStatusCodePagesWithReExecute("/Status/{0}");
// Important for runtime-created files. The manifest and the service worker are
// revalidated on every use (AppShellFiles).
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = AppShellFiles.PrepareResponse });
app.UseRouting();

app.UseAuthentication();

#if DEBUG
app.UseMiddleware<DevAuthMiddleware>();
#endif

// After authentication: the public-details policy exempts signed-in users, so
// the limiter has to know who is asking.
app.UseRateLimiter();

app.UseAuthorization();

// Counts page views (anonymous daily totals, SiteMetricKeys) once the page has
// rendered; after authentication, so it knows whether the visitor is signed in.
app.UseMiddleware<PageViewMetricsMiddleware>();

// Anonymous, and the middleware sets its own no-store cache headers.
// /health = readiness (runs the DB check); /health/live = liveness (no checks,
// just "is the app serving requests?") so a container healthcheck won't restart
// the process during a transient DB outage.
app.MapHealthChecks("/health");
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });

app.MapStaticAssets();
app.MapRazorPages()
    .WithStaticAssets();

app.Run();

/// <summary>
/// Makes the top-level-statements entry point visible to Recall.Tests, whose
/// pipeline tests start the app through <c>WebApplicationFactory&lt;Program&gt;</c>.
/// </summary>
public partial class Program;
