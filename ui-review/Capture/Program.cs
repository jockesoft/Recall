using System.Globalization;
using System.Text.Json;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;
using Recall.UiReview;

// Captures every page of Recall at a desktop and a phone width, and records
// what axe-core and a few layout checks say about each one.
//
//   dotnet run --project ui-review/Capture -- \
//     --signed-in http://localhost:7461 --empty http://localhost:7462 \
//     --anonymous http://localhost:7463 --out ui-review/screenshots
//
// Normally started by ../review.sh capture, which also explains the three
// instances. Optional: --only <text> captures just the shots whose name
// contains the text; --install downloads the Chromium build Playwright needs;
// --check-launch-guard checks that BrowserLaunch refuses every unsafe launch.
//
// Every shot also checks its lists collapsed by count, the cast and crew lists
// and the Dashboard's Continue watching (CheckCollapsedListsAsync): nothing may
// be drawn half outside a list, and nothing may cover the last item shown. A
// problem fails the run.
//
// Every shot with a title hero over art also checks the hero's text against a
// white and a black picture in place of the art (CheckHeroContrastAsync): axe
// cannot judge text over an image, so this measures it. A problem fails the run.
//
// After the shots it times the toasts in a real browser (RunToastChecksAsync,
// results in toast-checks.json): how long each kind stays, pausing, Escape.
// A failed check fails the run. --only toast-checks runs just those. Then it
// checks Profile's push section the same way (RunPushChecksAsync,
// push-checks.json): the browser is asked for permission only after "Turn on"
// is pressed. --only push-checks runs just those. Then it checks that a
// visitor's page view is confirmed by the browser (RunViewChecksAsync,
// view-checks.json): one beacon once the page is shown, a 204, no cookie, and
// none from a signed-in page. --only view-checks runs just those.

var options = Options.Parse(args);

if (options.Install)
    return Microsoft.Playwright.Program.Main(["install", "chromium", "webkit"]);

if (options.CheckLaunchGuard)
{
    var failures = BrowserLaunch.SelfCheck();
    foreach (var failure in failures)
        Console.Error.WriteLine($"launch guard: {failure}");
    Console.WriteLine(failures.Count == 0 ? "launch guard: every unsafe launch is refused" : "launch guard: FAILED");
    return failures.Count == 0 ? 0 : 1;
}

Directory.CreateDirectory(options.OutputDirectory);

// Series and movies the seed (../seed.sql) puts in known states.
const int Watching = 81189;      // Breaking Bad
const int UpToDate = 403245;     // Silo
const int AllWatched = 334824;   // Dark
const int NotStarted = 370112;   // Mare of Easttown
const int Stopped = 417223;      // Baby Reindeer
const int NotInLibrary = 367506; // The Lord of the Rings: The Rings of Power: a long title, not tracked
const int GuestStarSeries = 76177; // Saturday Night Live: not tracked; its episodes list their hosts and guests
const int NoStillSeries = 417648;  // The Penguin: the seed takes S01E01's still away (background-art fallback)
const int WatchedMovie = 290272;     // Dune: Part Two
const int NoArtMovie = 287533;      // Oppenheimer: watched, cached before background art was kept
const int WatchlistMovie = 1305;    // Heat
const int NotWatchedMovie = 219;    // Arrival: neither watched nor on the watchlist
const int UnreleasedMovie = 356047; // Dune: Part Three: the seed moves its release to a year after the run

// The made-up account the after-sign-in shot signs in with (removed again by its cleanup).
const string PendingActionAddress = "ui-review-pending@example.com";
const string PendingInboxAddress = "ui-review-inbox@example.com";

// Profile's push section in the states a browser can be in. Headless Chromium
// cannot really subscribe (it has no push service), so the browser's side is
// played by an init script; the server's side is the seed's two devices.
const string SeededAndroidEndpoint = "https://fcm.googleapis.com/fcm/send/ui-review-android";
const string IPhoneSafari =
    "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1";
const string BrowserSubscribed =
    $$"""
    Object.defineProperty(Notification, 'permission', { get: () => 'granted', configurable: true });
    (() => {
        const subscription = { endpoint: '{{SeededAndroidEndpoint}}', unsubscribe: async () => true };
        navigator.serviceWorker.getRegistration = async () => ({ pushManager: { getSubscription: async () => subscription } });
    })();
    """;
const string BrowserWithoutPush = "delete window.PushManager;";
const string BrowserDenied = "Object.defineProperty(Notification, 'permission', { get: () => 'denied', configurable: true });";

string? cachedEpisodePath = null;

List<Shot> shots =
[
    // ---- Signed in, with a full library --------------------------------------
    new("dashboard", "populated", Site.SignedIn, "/Dashboard"),
    // More than nine series in Continue watching (continue-watching-many.sql, put in place for the
    // shot and undone after it): collapsed, the first nine and "Show all N"; then expanded in place.
    new("dashboard", "continue-watching-collapsed", Site.SignedIn, "/Dashboard",
        Prepare: async page =>
        {
            await RunReviewScriptAsync(options, "continue-watching-many", "on");
            await page.ReloadAsync();
            await page.Locator("#continueWatchingToggle[aria-expanded=false]").WaitForAsync();
        },
        Cleanup: _ => RunReviewScriptAsync(options, "continue-watching-many", "off")),
    new("dashboard", "continue-watching-expanded", Site.SignedIn, "/Dashboard",
        Prepare: async page =>
        {
            await RunReviewScriptAsync(options, "continue-watching-many", "on");
            await page.ReloadAsync();
            var toggle = page.Locator("#continueWatchingToggle");
            await toggle.ScrollIntoViewIfNeededAsync();
            await toggle.ClickAsync();
            await page.Locator("#continueWatchingList.is-expanded").WaitForAsync();
            if (await toggle.GetAttributeAsync("aria-expanded") != "true" || !page.Url.Contains("all=true"))
                throw new InvalidOperationException("\"Show all\" did not expand the list in place.");
        },
        Cleanup: _ => RunReviewScriptAsync(options, "continue-watching-many", "off")),
    // A mark from the expanded list (the last series, beyond the first nine): the page comes back
    // expanded, at the same place in the list (now another series': the marked one has moved to the
    // top), with the Undo toast; and the marked series' card has its picture, by the shared image
    // rule, not the placeholder. Undone afterwards.
    new("dashboard", "expanded-mark", Site.SignedIn, "/Dashboard", ViewportOnly: true,
        Prepare: async page =>
        {
            await RunReviewScriptAsync(options, "continue-watching-many", "on");
            await page.ReloadAsync();
            await page.Locator("#continueWatchingToggle").ClickAsync();
            await page.Locator("#continueWatchingList.is-expanded").WaitForAsync();
            var check = page.Locator(".tvdb-catchup-check button:visible, .tvdb-catchup-row__check button:visible").Last;
            await check.ScrollIntoViewIfNeededAsync();

            // The place pressed ("catchup-row-12") and the series marked, read from the check's form.
            var pressed = await check.EvaluateAsync<JsonElement>(
                """
                button => ({
                    place: button.closest('.tvdb-catchup-card, .tvdb-catchup-row').id,
                    last: !!button.form.querySelector('input[name=last]'),
                    series: new URL(button.form.action).searchParams.get('seriesId'),
                })
                """);
            var place = pressed.GetProperty("place").GetString()!;
            var series = pressed.GetProperty("series").GetString()!;
            var placeNumber = int.Parse(place[(place.LastIndexOf('-') + 1)..], CultureInfo.InvariantCulture);

            await check.ClickAsync();
            await page.Locator(".tvdb-toast-action").WaitForAsync();

            var hash = new Uri(page.Url).Fragment;
            var returnedNumber = int.TryParse(hash[(hash.LastIndexOf('-') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;
            var samePlace = hash.StartsWith("#catchup-", StringComparison.Ordinal)
                && (returnedNumber == placeNumber || (pressed.GetProperty("last").GetBoolean() && returnedNumber == placeNumber - 1));
            if (!page.Url.Contains("all=true", StringComparison.Ordinal) || !samePlace
                || await page.Locator("#continueWatchingList.is-expanded").CountAsync() != 1)
                throw new InvalidOperationException($"A mark at {place} of the expanded list came back to {page.Url}, not expanded at the same place.");

            // The page stays where it was: the card or row now at that place (whichever is drawn at
            // this width) is on screen, and the page is not back at the top. Waited for, briefly: the
            // browser scrolls to the fragment once the page has loaded.
            const string atThePlace =
                """
                number => {
                    const drawn = el => !!el && el.getClientRects().length > 0;
                    const el = ['card', 'row'].map(kind => document.getElementById('catchup-' + kind + '-' + number)).find(drawn);
                    const r = el ? el.getBoundingClientRect() : null;
                    return !!r && r.bottom > 0 && r.top < innerHeight && window.scrollY >= 200;
                }
                """;
            try
            {
                await page.WaitForFunctionAsync(atThePlace, returnedNumber, new() { Timeout = 5000 });
            }
            catch (TimeoutException)
            {
                var scrolled = await page.EvaluateAsync<double>("() => window.scrollY");
                throw new InvalidOperationException($"After a mark at {place} the page is not at that place ({page.Url}, scrolled {scrolled:0}px).");
            }

            // The marked series (now first) shows a picture: its card has an image that loads, not the placeholder.
            var art = await page.EvaluateAsync<string>(
                """
                async seriesId => {
                    const card = Array.from(document.querySelectorAll('.tvdb-catchup-card'))
                        .find(c => c.querySelector('a.tvdb-catchup-show')?.getAttribute('href') === '/Series/Details/' + seriesId);
                    if (!card) return 'no card';
                    if (card.querySelector('.tvdb-catchup-media.is-empty')) return 'the placeholder';
                    const img = card.querySelector('.tvdb-catchup-media img');
                    if (!img) return 'no image';
                    const probe = new Image();
                    probe.src = img.currentSrc || img.src;
                    try { await probe.decode(); } catch { return 'an image that does not load: ' + probe.src; }
                    return probe.naturalWidth > 0 ? 'ok' : 'an empty image: ' + probe.src;
                }
                """, series);
            if (art != "ok")
                throw new InvalidOperationException($"After the mark, series {series}'s card shows {art}.");
        },
        Cleanup: async page =>
        {
            try
            {
                var undo = page.Locator(".tvdb-toast-action");
                if (await undo.CountAsync() > 0)
                {
                    await undo.First.ClickAsync();
                    await page.Locator(".tvdb-toast-stack .alert-info").WaitForAsync();
                }
            }
            finally
            {
                await RunReviewScriptAsync(options, "continue-watching-many", "off");
            }
        }),
    new("search", "empty", Site.SignedIn, "/Search"),
    new("search", "results", Site.SignedIn, "/Search?Query=dark"),
    new("search", "show-more", Site.SignedIn, "/Search?Query=dark",
        Prepare: async page =>
        {
            // The rest of the results are on the page, hidden; each press reveals the next twenty.
            await page.Locator("#showMoreResults").ClickAsync();
            await page.Locator("#searchResults > li:not([hidden])").Nth(39).WaitForAsync();
        }),
    new("search", "no-results", Site.SignedIn, "/Search?Query=zzqqxxzzqq"),
    // The Gentlemen is a series the seed stops: its badge says "Stopped", not "In library".
    new("search", "stopped", Site.SignedIn, "/Search?Query=the+gentlemen", ViewportOnly: true),
    new("library", "populated", Site.SignedIn, "/Library"),
    // Watching on its own: every card with a released next episode has the round check.
    new("library", "section-watching", Site.SignedIn, "/Library?section=watching"),

    // Discover, from discover-seed.sql (its job is off: no TheTVDB request). The rows, then the
    // two actions on a poster: each comes back to the same place in the row, now holding the
    // next title, with a toast whose Undo (the cleanup) takes it back. A movie is added, not a
    // series: a series nobody has opened would be fetched from TheTVDB to go in the library.
    new("discover", "populated", Site.SignedIn, "/Discover"),
    // The same pages in WebKit with an iPhone's screen (Safari's engine), phone width only:
    // the corner buttons on posters and stills once sat out of their corner there.
    new("discover", "populated-webkit", Site.SignedIn, "/Discover", Engine: Engine.WebKit),
    new("library", "section-watching-webkit", Site.SignedIn, "/Library?section=watching", Engine: Engine.WebKit),
    new("dashboard", "populated-webkit", Site.SignedIn, "/Dashboard", Engine: Engine.WebKit),
    new("discover", "after-add", Site.SignedIn, "/Discover", ViewportOnly: true,
        Prepare: page => DiscoverActionAsync(page, "#discover-movies-2", ".tvdb-discover-card-add button", "Added "),
        Cleanup: UndoDiscoverAsync),
    new("discover", "not-interested", Site.SignedIn, "/Discover", ViewportOnly: true,
        Prepare: page => DiscoverActionAsync(page, "#discover-new-1", ".tvdb-discover-card-hide button", "Hidden from Discover."),
        Cleanup: UndoDiscoverAsync),
    new("library", "section-watched", Site.SignedIn, "/Library?section=watched"),
    new("library", "section-dormant", Site.SignedIn, "/Library?section=dormant"),
    new("library", "dormant-expanded", Site.SignedIn, "/Library",
        Prepare: async page =>
        {
            // From 576px the "haven't watched in a while" group is collapsed behind a button; on a phone it is a row.
            var toggle = page.Locator("#dormant .tvdb-subgroup__toggle");
            if (await toggle.IsVisibleAsync())
            {
                await toggle.ClickAsync();
                await page.Locator("#dormantSeries.show").WaitForAsync();
            }

            await page.Locator("#dormant").ScrollIntoViewIfNeededAsync();
        }),
    // Series the user stopped watching: the last section, collapsed from 576px and a row on a phone.
    new("library", "section-stopped", Site.SignedIn, "/Library?section=stopped"),
    new("library", "stopped-expanded", Site.SignedIn, "/Library",
        Prepare: async page =>
        {
            var toggle = page.Locator("#stopped .tvdb-subgroup__toggle");
            if (await toggle.IsVisibleAsync())
            {
                await toggle.ClickAsync();
                await page.Locator("#stoppedSeries.show").WaitForAsync();
            }

            await page.Locator("#stopped").ScrollIntoViewIfNeededAsync();
        }),
    // "You stopped watching on …" and "Resume watching" in place of the next episode.
    new("series-details", "stopped", Site.SignedIn, $"/Series/Details/{Stopped}"),
    new("series-details", "toast-stopped-undo", Site.SignedIn, $"/Series/Details/{Watching}", ViewportOnly: true,
        Prepare: async page =>
        {
            // No confirmation: the toast carries the Undo.
            await StopWatchingAsync(page);
            await page.Locator(".tvdb-toast-stack .alert-success .tvdb-toast-action").WaitForAsync();
        },
        // Undo, so the series is being watched again for the shots that follow.
        Cleanup: async page =>
        {
            await page.Locator(".tvdb-toast-stack").GetByRole(AriaRole.Button, new() { Name = "Undo" }).ClickAsync();
            await page.Locator(".tvdb-toast-stack .alert-info").WaitForAsync();
        }),
    // The hero with background art and the next episode as the primary button.
    new("series-details", "next", Site.SignedIn, $"/Series/Details/{NotStarted}"),
    // Breaking Bad: watching, more than three seasons, and cached before background art was kept.
    new("series-details", "no-background-art", Site.SignedIn, $"/Series/Details/{Watching}"),
    new("series-details", "many-seasons", Site.SignedIn, $"/Series/Details/{Watching}", ViewportOnly: true,
        Prepare: async page =>
        {
            // The seasons before the three latest are behind a disclosure; open it.
            var earlier = page.Locator(".tvdb-earlier-seasons");
            if (await earlier.GetAttributeAsync("open") is null)
                await earlier.Locator("> summary").ClickAsync();
            await earlier.ScrollIntoViewIfNeededAsync();
        }),
    new("series-details", "more-menu", Site.SignedIn, $"/Series/Details/{Watching}", ViewportOnly: true,
        Prepare: async page =>
        {
            // The "⋯" menu of the action row, opened with the keyboard.
            await page.Locator("#titleMenuButton").FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            await page.Locator(".tvdb-title-actions .dropdown-menu.show").WaitForAsync();
        }),
    new("series-details", "rating-open", Site.SignedIn, $"/Series/Details/{NotStarted}", ViewportOnly: true,
        Prepare: async page =>
        {
            await page.Locator(".tvdb-rating-disclosure > summary").ClickAsync();
            await page.Locator(".tvdb-rating-disclosure[open] .tvdb-rating-pills").WaitForAsync();
        }),
    new("series-details", "up-to-date", Site.SignedIn, $"/Series/Details/{UpToDate}"),
    new("series-details", "all-watched", Site.SignedIn, $"/Series/Details/{AllWatched}"),
    // A long title, and "Add to library": the series is not in the library.
    new("series-details", "not-in-library", Site.SignedIn, $"/Series/Details/{NotInLibrary}"),
    new("series-details", "prior-episodes-modal", Site.SignedIn, $"/Series/Details/{NotStarted}", ViewportOnly: true,
        Prepare: async page =>
        {
            // Marking a later episode while earlier ones are unwatched asks what to do.
            await page.Locator("form[data-prior-check='true'] button").Nth(2).ClickAsync();
            await page.Locator(".modal.show").WaitForAsync();
        }),
    new("series-details", "toast-success-undo", Site.SignedIn, $"/Series/Details/{NotStarted}", ViewportOnly: true,
        Prepare: async page =>
        {
            await MarkSeasonWatchedAsync(page);
            await page.Locator(".tvdb-toast-stack .alert-success").WaitForAsync();
        },
        // Undo, so the series is back to "nothing watched" for the next shot.
        Cleanup: async page =>
        {
            await page.Locator(".tvdb-toast-stack").GetByRole(AriaRole.Button, new() { Name = "Undo" }).ClickAsync();
            await page.Locator(".tvdb-toast-stack .alert-info").WaitForAsync();
        }),
    new("series-details", "toast-info", Site.SignedIn, $"/Series/Details/{NotStarted}", ViewportOnly: true,
        Prepare: async page =>
        {
            // Mark and undo, which also leaves the series as it was.
            await MarkSeasonWatchedAsync(page);
            await page.Locator(".tvdb-toast-stack").GetByRole(AriaRole.Button, new() { Name = "Undo" }).ClickAsync();
            await page.Locator(".tvdb-toast-stack .alert-info").WaitForAsync();
        }),
    new("series-details", "season-menu", Site.SignedIn, $"/Series/Details/{Watching}", ViewportOnly: true,
        Prepare: async page =>
        {
            // The "⋯" of the open season card.
            var menu = page.Locator(".tvdb-season-card:has(> details[open]) .tvdb-season-card__menu button").First;
            await menu.ScrollIntoViewIfNeededAsync();
            await menu.ClickAsync();
            await page.Locator(".tvdb-season-card__menu .dropdown-menu.show").WaitForAsync();
        }),
    new("series-details", "remove-confirm", Site.SignedIn, $"/Series/Details/{Watching}", ViewportOnly: true,
        Prepare: async page =>
        {
            await page.Locator("#titleMenuButton").ClickAsync();
            await page.Locator("#removeFromLibrary").ClickAsync();
            await page.Locator("#removeFromLibraryModal.show").WaitForAsync();
        }),
    // Episode Details: the shared hero with the episode's still, the action row in each state,
    // the Up next card under it, then the overview, the guest stars and previous/next.
    // Watched, with the next episode watched too (Up next's green check).
    new("episode-details", "watched", Site.SignedIn, $"/Series/Details/{AllWatched}",
        Prepare: async page =>
        {
            await OpenFirstEpisodeAsync(page);
            // Remembered for the signed-out shot: that instance has no TheTVDB
            // key, so it can only show an episode this visit has cached.
            cachedEpisodePath = new Uri(page.Url).PathAndQuery;
            await page.Locator(".tvdb-up-next #upNextMark[aria-pressed=true]").WaitForAsync();
        }),
    // Not watched: "Mark as watched", and Up next's ring.
    new("episode-details", "not-watched", Site.SignedIn, $"/Series/Details/{NotStarted}",
        Prepare: async page =>
        {
            await OpenFirstEpisodeAsync(page);
            await page.Locator(".tvdb-up-next #upNextMark[aria-pressed=false]").WaitForAsync();
        }),
    new("episode-details", "not-watched-webkit", Site.SignedIn, $"/Series/Details/{NotStarted}",
        Prepare: OpenFirstEpisodeAsync, Engine: Engine.WebKit),
    // Up next's check on an episode with an unwatched one before it asks first.
    new("episode-details", "prior-episodes-modal", Site.SignedIn, $"/Series/Details/{NotStarted}", ViewportOnly: true,
        Prepare: async page =>
        {
            await OpenFirstEpisodeAsync(page);
            await page.Locator("#upNextMark").ClickAsync();
            await page.Locator("#seriesCatchUpModal.show").WaitForAsync();
        }),
    // Not released yet (the seed moves Silo's announced episodes to the coming weeks):
    // "Airs …" in the viewer's time, and no way to mark it.
    new("episode-details", "not-aired", Site.SignedIn, $"/Series/Details/{UpToDate}",
        Prepare: async page =>
        {
            await OpenEpisodeLinkAsync(page, "li.tvdb-ep:has(.tvdb-ep-mark--upcoming) a[href^='/Episodes/Details/']");
            await page.Locator(".tvdb-status-box time").WaitForAsync();
        }),
    // A special: "Special · E1" and "Special 1 of N", no bar.
    new("episode-details", "special", Site.SignedIn, $"/Series/Details/{Watching}",
        Prepare: page => OpenEpisodeLinkAsync(page, ".tvdb-season-card--specials a[href^='/Episodes/Details/']")),
    // No still on TheTVDB: the series' background art stands in, behind the hero.
    new("episode-details", "no-still", Site.SignedIn, $"/Series/Details/{NoStillSeries}",
        Prepare: async page =>
        {
            await OpenFirstEpisodeAsync(page);
            var art = await page.Locator(".tvdb-hero__art").GetAttributeAsync("src");
            if (art is null || !art.Contains("/fanart/", StringComparison.Ordinal) && !art.Contains("backgrounds", StringComparison.Ordinal))
                throw new InvalidOperationException($"The hero shows {art ?? "no art"}, not the series' background art.");
        }),
    // Guest stars, from the episode's own record (fetched on this visit, so it has them).
    new("episode-details", "guest-stars", Site.SignedIn, $"/Series/Details/{GuestStarSeries}",
        Prepare: async page =>
        {
            // Season 51's first episode (Bad Bunny, Oct 2025). TheTVDB lists no one yet on the
            // newest episodes (S52E01 had nobody on 2026-11-27); this one has its host,
            // musical guest and guest stars.
            await OpenEpisodeLinkAsync(page, "#season-51 a[href^='/Episodes/Details/']");
            await page.Locator("#guestStarsList").WaitForAsync();
        }),
    new("movie-details", "not-watched", Site.SignedIn, $"/Movies/Details/{NotWatchedMovie}"),
    new("movie-details", "watched", Site.SignedIn, $"/Movies/Details/{WatchedMovie}"),
    new("movie-details", "watched-menu", Site.SignedIn, $"/Movies/Details/{WatchedMovie}", ViewportOnly: true,
        Prepare: async page =>
        {
            // "Mark as unwatched" is in the "⋯" menu.
            await page.Locator("#titleMenuButton").ClickAsync();
            await page.Locator(".tvdb-title-actions .dropdown-menu.show").WaitForAsync();
        }),
    new("movie-details", "watchlist", Site.SignedIn, $"/Movies/Details/{WatchlistMovie}"),
    new("movie-details", "crew-expanded", Site.SignedIn, $"/Movies/Details/{WatchedMovie}", ViewportOnly: true,
        Prepare: async page =>
        {
            // "Show all N" renders the people the collapse left out.
            var toggle = page.Locator("[data-cast]:has(#crewList) [data-cast-toggle]");
            await toggle.ClickAsync();
            await page.Locator("[data-cast].is-expanded #crewList").WaitForAsync();
            if (await toggle.GetAttributeAsync("aria-expanded") != "true")
                throw new InvalidOperationException("the button does not say the list is expanded");
            await page.Locator("#crewList > li").Last.ScrollIntoViewIfNeededAsync();
        }),
    new("movie-details", "unreleased", Site.SignedIn, $"/Movies/Details/{UnreleasedMovie}"),
    new("movie-details", "no-background-art", Site.SignedIn, $"/Movies/Details/{NoArtMovie}"),
    new("profile", "populated", Site.SignedIn, "/Account/Profile"),
    // This browser has notifications on: "On", "Turn off", and its row in the device list says "This device".
    new("profile", "push-enabled", Site.SignedIn, "/Account/Profile", ViewportOnly: true,
        InitScript: BrowserSubscribed, Prepare: page => ShowPushSectionAsync(page, "on")),
    // Safari on an iPhone, not opened from the Home Screen: the instructions instead of the switch.
    new("profile", "push-ios", Site.SignedIn, "/Account/Profile", ViewportOnly: true,
        UserAgent: IPhoneSafari, Prepare: page => ShowPushSectionAsync(page, "ios")),
    new("profile", "push-unsupported", Site.SignedIn, "/Account/Profile", ViewportOnly: true,
        InitScript: BrowserWithoutPush, Prepare: page => ShowPushSectionAsync(page, "unsupported")),
    new("profile", "push-denied", Site.SignedIn, "/Account/Profile", ViewportOnly: true,
        InitScript: BrowserDenied, Prepare: page => ShowPushSectionAsync(page, "denied")),
    new("edit-profile", "default", Site.SignedIn, "/Account/EditProfile"),
    new("edit-profile", "validation", Site.SignedIn, "/Account/EditProfile",
        Prepare: async page =>
        {
            await page.Locator("#Input_Username").FillAsync("a");
            await page.Locator("#editProfileSubmit").ClickAsync(new() { Force = true });
            await page.Locator(".field-validation-error, #usernameStatus:not([hidden])").First
                .WaitForAsync(new() { Timeout = 5000 });
        }),
    new("edit-profile", "username-taken", Site.SignedIn, "/Account/EditProfile",
        Prepare: async page =>
        {
            // "saga" is one of the two extra users in the seed.
            await page.Locator("#Input_Username").FillAsync("saga");
            await page.Locator("#usernameStatus:not([hidden])").WaitForAsync(new() { Timeout = 5000 });
        }),
    // In the seeded clone the dev user is the only administrator: the page explains instead of offering the form.
    new("delete-account", "only-admin", Site.SignedIn, "/Account/Delete"),
    // A year of dated watches from the seed, with the dev user's own bulk-marked history under the footnote.
    new("stats", "populated", Site.SignedIn, "/Account/Stats"),
    new("stats", "table-open", Site.SignedIn, "/Account/Stats", ViewportOnly: true,
        Prepare: async page =>
        {
            // The same figures as a table, behind the native disclosure.
            await page.Locator(".tvdb-disclosure > summary").ClickAsync();
            await page.Locator(".tvdb-stats-table").ScrollIntoViewIfNeededAsync();
        }),
    // The caught-up toasts. Each shot unmarks the last watched episode and marks it again with the
    // header's button, so the series ends up as it was (the "finished" toast with Undo and "Rate it"
    // is the season mark on an unrated series: series-details_toast-success-undo above).
    new("series-details", "toast-finished", Site.SignedIn, $"/Series/Details/{AllWatched}", ViewportOnly: true,
        Prepare: RewatchLastEpisodeAsync),
    new("series-details", "toast-up-to-date", Site.SignedIn, $"/Series/Details/{UpToDate}", ViewportOnly: true,
        Prepare: RewatchLastEpisodeAsync),
    new("favorites", "populated", Site.SignedIn, "/Account/Favorites"),
    new("notifications", "populated", Site.SignedIn, "/Account/Notifications"),
    new("import-watchlist", "completed", Site.SignedIn, "/Account/ImportWatchlist"),
    new("import-watchlist", "in-progress", Site.SignedIn, "/Account/ImportWatchlist",
        Prepare: async page =>
        {
            // An import with rows still waiting only exists for this shot:
            // left in place, the import job would work through it.
            await RunReviewScriptAsync(options, "import-progress", "on");
            await page.ReloadAsync();
            await page.Locator(".tvdb-import-progress").WaitForAsync();
        },
        Cleanup: _ => RunReviewScriptAsync(options, "import-progress", "off")),
    new("admin", "default", Site.SignedIn, "/Admin"),
    new("admin", "digest-preview", Site.SignedIn, "/Admin/DigestPreview"),
    // The site metrics: whatever the review itself has counted today on the seeded clone.
    new("admin", "metrics", Site.SignedIn, "/Admin/Metrics"),
    new("digest-unsubscribe", "confirm", Site.SignedIn, "/Admin/DigestPreview", ViewportOnly: true,
        Prepare: async page =>
        {
            // The link needs a signed token; the preview page shows the one for the dev user.
            // Only the page with the button is opened: nothing is unsubscribed.
            var href = await page.Locator("#previewUnsubscribeLink").GetAttributeAsync("href");
            await page.GotoAsync(href!);
            await page.Locator("#unsubscribeConfirm").WaitForAsync();
        }),
    new("privacy", "signed-in", Site.SignedIn, "/Privacy"),
    new("error", "signed-in", Site.SignedIn, "/Error"),
    new("nav", "bell-unread", Site.SignedIn, "/Dashboard", ViewportOnly: true, Prepare: OpenMobileMenuAsync),
    new("nav", "account-menu-open", Site.SignedIn, "/Dashboard", ViewportOnly: true,
        Prepare: async page =>
        {
            // On a phone the account links are rows of the collapsed menu; the
            // avatar dropdown only exists on wider screens.
            await OpenMobileMenuAsync(page);
            var avatar = page.Locator("#accountMenu");
            if (await avatar.IsVisibleAsync())
            {
                await avatar.ClickAsync();
                await page.Locator(".dropdown-menu.show").WaitForAsync();
            }
        }),
    new("dashboard", "catch-up-undo", Site.SignedIn, "/Dashboard", ViewportOnly: true,
        Prepare: async page =>
        {
            // One tap on a catch-up card marks the episode watched; the toast offers the undo.
            await page.Locator(".tvdb-catchup-check button").First.ClickAsync();
            await page.Locator(".tvdb-toast-action").WaitForAsync();
        },
        Cleanup: async page =>
        {
            await page.Locator(".tvdb-toast-action").ClickAsync();
            await page.Locator(".tvdb-toast-stack .alert-info").WaitForAsync();
        }),

    new("dashboard", "card-menu", Site.SignedIn, "/Dashboard", ViewportOnly: true,
        Prepare: async page =>
        {
            // The "⋯" menu of a Continue watching card, opened with the keyboard.
            var menu = page.Locator(".tvdb-catchup-menu button").First;
            await menu.ScrollIntoViewIfNeededAsync();
            await menu.FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            await page.Locator(".tvdb-catchup-menu .dropdown-menu.show").WaitForAsync();
        }),
    new("dashboard", "stop-undo", Site.SignedIn, "/Dashboard", ViewportOnly: true,
        Prepare: async page =>
        {
            // "Stop watching" in the card's menu: the card goes and the toast offers the undo.
            await page.Locator(".tvdb-catchup-menu button").First.ClickAsync();
            await page.Locator(".tvdb-catchup-menu .dropdown-menu.show").GetByRole(AriaRole.Button, new() { Name = "Stop watching" }).ClickAsync();
            await page.Locator(".tvdb-toast-stack .alert-success .tvdb-toast-action").WaitForAsync();
        },
        Cleanup: async page =>
        {
            await page.Locator(".tvdb-toast-action").ClickAsync();
            await page.Locator(".tvdb-toast-stack .alert-info").WaitForAsync();
        }),

    // The countdown bar partly run down: a plain toast (5 seconds) after two, and one
    // with an Undo (10 seconds) after four. The capture freezes the bar where it is.
    new("toasts", "countdown-success", Site.SignedIn, $"/Series/Details/{NotStarted}", ViewportOnly: true,
        Prepare: async page =>
        {
            await RateAsync(page);
            await page.WaitForTimeoutAsync(2000);
        },
        Cleanup: ClearRatingAsync),
    new("toasts", "countdown-undo", Site.SignedIn, $"/Series/Details/{Watching}", ViewportOnly: true,
        Prepare: async page =>
        {
            await StopWatchingAsync(page);
            await page.Locator(".tvdb-toast-stack .alert-success .tvdb-toast-action").WaitForAsync();
            await page.WaitForTimeoutAsync(4000);
        },
        Cleanup: async page =>
        {
            await page.Locator(".tvdb-toast-stack").GetByRole(AriaRole.Button, new() { Name = "Undo" }).ClickAsync();
            await page.Locator(".tvdb-toast-stack .alert-info").WaitForAsync();
        }),

    // ---- Signed in, nothing tracked: the empty states ------------------------
    new("dashboard", "empty", Site.Empty, "/Dashboard"),
    new("library", "empty", Site.Empty, "/Library"),
    // No list stored yet: the empty clone has none.
    new("discover", "empty", Site.Empty, "/Discover"),
    // The empty clone has a second administrator, so the confirmation form is offered. Nothing is submitted.
    new("delete-account", "confirmation", Site.Empty, "/Account/Delete"),
    new("delete-account", "ready", Site.Empty, "/Account/Delete", ViewportOnly: true,
        Prepare: async page =>
        {
            // The email address is accepted as well as the username, and the dev user's is known.
            await page.Locator("#Confirmation").FillAsync("dev@example.com");
            await page.Locator("#deleteAccountSubmit:not([disabled])").WaitForAsync();
        }),
    new("stats", "empty", Site.Empty, "/Account/Stats"),
    new("stats", "sparse", Site.Empty, "/Account/Stats",
        Prepare: async page =>
        {
            // Only bulk-marked and imported history: totals and top lists, and
            // an explanation where the chart would be. It exists for this shot
            // only, so the other shots of this instance still find nothing.
            await RunReviewScriptAsync(options, "stats-sparse", "on");
            await page.ReloadAsync();
            await page.Locator("#statsTotals").WaitForAsync();
        },
        Cleanup: _ => RunReviewScriptAsync(options, "stats-sparse", "off")),
    new("favorites", "empty", Site.Empty, "/Account/Favorites"),
    new("notifications", "empty", Site.Empty, "/Account/Notifications"),
    new("profile", "empty", Site.Empty, "/Account/Profile"),
    new("import-watchlist", "empty", Site.Empty, "/Account/ImportWatchlist"),

    // ---- Signed out ----------------------------------------------------------
    new("landing", "signed-out", Site.Anonymous, "/"),
    new("login", "default", Site.Anonymous, "/Account/Login"),
    new("login", "validation", Site.Anonymous, "/Account/Login",
        Prepare: async page =>
        {
            await page.Locator("#Email").FillAsync("not-an-email");
            await page.GetByRole(AriaRole.Button, new() { Name = "Send sign-in link" }).ClickAsync();
            await page.Locator("#Email-error, .field-validation-error").First.WaitForAsync(new() { Timeout = 5000 });
        }),
    new("login", "link-sent", Site.Anonymous, "/Account/Login",
        Prepare: async page =>
        {
            await page.Locator("#Email").FillAsync("ui-review@example.com");
            await page.WaitForTimeoutAsync(2500); // the form refuses a submit faster than a person could type
            await page.GetByRole(AriaRole.Button, new() { Name = "Send sign-in link" }).ClickAsync();
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
            // "Check your inbox" has the field for the code from the email.
            await page.Locator("#code").WaitForAsync();
        }),
    // A code that does not work: the one message for wrong, expired and unknown,
    // and the field kept for another try. (Five of them would lock the address
    // out, but would also use up most of the code POSTs one IP may make.)
    new("login", "code-error", Site.Anonymous, "/Account/Login",
        Prepare: async page =>
        {
            await page.Locator("#Email").FillAsync("ui-review-code@example.com");
            await page.WaitForTimeoutAsync(2500);
            await page.GetByRole(AriaRole.Button, new() { Name = "Send sign-in link" }).ClickAsync();
            await page.Locator("#code").FillAsync("000 000");
            await page.Locator("#signInCodeSubmit").ClickAsync();
            await page.Locator("#codeMessage:not(:empty)").WaitForAsync();
        }),
    new("verify", "invalid-link", Site.Anonymous, "/Account/Verify?token=not-a-real-token"),
    // A visitor pressed "Add to library" on a series: the sign-in page says so at the top.
    new("login", "pending-series", Site.Anonymous, $"/Series/Details/{NotInLibrary}", Prepare: PressAsVisitorAsync),
    // ...or "Mark as watched" on an episode (one the anonymous instance can show: see episode-details_signed-out).
    new("login", "pending-episode", Site.Anonymous, $"/Series/Details/{AllWatched}",
        Prepare: async page =>
        {
            if (cachedEpisodePath is null)
                await OpenFirstEpisodeAsync(page);
            else
                await page.GotoAsync(options.BaseUrl(Site.Anonymous) + cachedEpisodePath);
            await SettleAsync(page);
            await PressAsVisitorAsync(page);
            await page.Locator("#signInContext").GetByText("as watched").WaitForAsync();
        }),
    // ...and after asking for the email: "Check your inbox" says what happens once signed in.
    // Asking creates the account row, so the cleanup removes it again.
    new("login", "pending-inbox", Site.Anonymous, $"/Series/Details/{NotInLibrary}",
        Prepare: async page =>
        {
            await PressAsVisitorAsync(page);
            await page.Locator("#Email").FillAsync(PendingInboxAddress);
            await page.WaitForTimeoutAsync(2500); // the form refuses a submit faster than a person could type
            await page.GetByRole(AriaRole.Button, new() { Name = "Send sign-in link" }).ClickAsync();
            await page.Locator("#signInAfter").WaitForAsync();
        },
        Cleanup: _ => RunReviewScriptAsync(options, "remove-account", PendingInboxAddress)),
    // ...and once signed in with the code from the email, the series page with the series
    // added and the usual toast, with its Undo. The account exists only for this shot.
    new("series-details", "after-sign-in", Site.Anonymous, $"/Series/Details/{NotInLibrary}", ViewportOnly: true,
        Prepare: async page =>
        {
            await PressAsVisitorAsync(page);
            await SignInWithTheCodeAsync(page, options, PendingActionAddress);
            await page.Locator(".tvdb-toast-stack .alert-success").GetByText("to your library").WaitForAsync();
            await page.Locator(".tvdb-toast-stack .tvdb-toast-action").GetByText("Undo").WaitForAsync();
            await page.Locator("#titleMenuButton").WaitForAsync(); // in the library: the "⋯" menu has Remove
        },
        Cleanup: _ => RunReviewScriptAsync(options, "remove-account", PendingActionAddress)),
    new("series-details", "signed-out", Site.Anonymous, $"/Series/Details/{Watching}"),
    new("series-details", "long-title", Site.Anonymous, $"/Series/Details/{NotInLibrary}"),
    new("episode-details", "signed-out", Site.Anonymous, $"/Series/Details/{AllWatched}",
        Prepare: async page =>
        {
            if (cachedEpisodePath is null)
                await OpenFirstEpisodeAsync(page);
            else
                await page.GotoAsync(options.BaseUrl(Site.Anonymous) + cachedEpisodePath);
            await SettleAsync(page);
        }),
    new("episode-details", "load-error", Site.Anonymous, "/Episodes/Details/999999999", ViewportOnly: true),
    new("movie-details", "signed-out", Site.Anonymous, $"/Movies/Details/{WatchlistMovie}"),
    new("digest-unsubscribe", "invalid-link", Site.Anonymous, "/Digest/Unsubscribe?token=not-a-real-token", ViewportOnly: true),
    new("privacy", "signed-out", Site.Anonymous, "/Privacy"),
    new("error", "signed-out", Site.Anonymous, "/Error"),
    new("not-found", "signed-out", Site.Anonymous, "/this-page-does-not-exist"),
];

// Both at a Retina scale factor: a shot taken at scale 1 is drawn doubled on
// a Retina screen, where every curve becomes a staircase (until 2026-11-23 the
// desktop shots were, and their round buttons and photos looked jagged).
// Every figure the capture measures is in CSS pixels, whatever the scale.
Viewport[] viewports =
[
    new(1280, 800, DeviceScaleFactor: 2, IsMobile: false),
    new(390, 844, DeviceScaleFactor: 2, IsMobile: true),
];

const string ToastChecksName = "toast-checks";
const string PushChecksName = "push-checks";
const string ViewChecksName = "view-checks";

if (options.Only is { } only)
    shots = shots.Where(s => s.Name.Contains(only, StringComparison.OrdinalIgnoreCase)).ToList();

using var playwright = await Playwright.CreateAsync();
// Through BrowserLaunch only (the launch methods are banned anywhere else): Playwright's
// bundled Chromium (and WebKit, for the shots that ask for it), a throwaway profile
// per context, never the keychain.
await using var browser = await BrowserLaunch.LaunchAsync(playwright.Chromium);
await using var webkit = shots.Any(s => s.Engine == Engine.WebKit) ? await BrowserLaunch.LaunchAsync(playwright.Webkit) : null;

// The app counts a user agent with "headless" in it as a crawler's
// (CrawlerUserAgents), which would leave admin_metrics without a visitor: the
// shots send this browser's own user agent without the word.
string chromiumUserAgent;
await using (var probe = await browser.NewContextAsync())
    chromiumUserAgent = (await (await probe.NewPageAsync()).EvaluateAsync<string>("navigator.userAgent")).Replace("HeadlessChrome", "Chrome");

// What WebKit pretends to be: an iPhone's Safari (its user agent and pixel density), at the phone viewport.
var iPhone = playwright.Devices["iPhone 13"];

var results = new List<ShotResult>();

foreach (var viewport in viewports)
{
    foreach (var shot in shots)
    {
        // A WebKit shot is a phone's: it is taken once, at the phone width.
        if (shot.Engine == Engine.WebKit && !viewport.IsMobile)
            continue;

        var result = await CaptureAsync(shot, viewport);
        results.Add(result);
        Console.WriteLine(
            $"{result.File,-58} {(result.Error is null ? "ok" : "FAILED: " + result.Error)}" +
            (result.OverflowPx > 0 ? $"  overflow {result.OverflowPx}px" : "") +
            (result.Violations.Count > 0 ? $"  axe {result.Violations.Count}" : "") +
            (result.CollapsedListProblems.Count > 0 ? $"  LIST: {string.Join("; ", result.CollapsedListProblems)}" : "") +
            (result.CornerButtonProblems.Count > 0 ? $"  CORNER: {string.Join("; ", result.CornerButtonProblems.Take(3))}" +
                (result.CornerButtonProblems.Count > 3 ? $" (+{result.CornerButtonProblems.Count - 3} more)" : "") : "") +
            (result.HeroContrastProblems.Count > 0 ? $"  CONTRAST: {string.Join("; ", result.HeroContrastProblems.Take(3))}" +
                (result.HeroContrastProblems.Count > 3 ? $" (+{result.HeroContrastProblems.Count - 3} more)" : "") : ""));
    }
}

var reportPath = Path.Combine(options.OutputDirectory, "report.json");

// A partial run (--only) replaces its own entries and keeps the rest.
if (options.Only is not null && File.Exists(reportPath))
{
    var previous = JsonSerializer.Deserialize<List<ShotResult>>(await File.ReadAllTextAsync(reportPath)) ?? [];
    var rerun = results.Select(r => r.File).ToHashSet();
    results = previous.Where(r => !rerun.Contains(r.File)).Concat(results).ToList();
}

await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));

Console.WriteLine();
Console.WriteLine($"{results.Count(r => r.Error is null)} screenshots recorded in {options.OutputDirectory}; details in {reportPath}");

// The toasts' timing, which a screenshot cannot show. Part of a full run, or asked for by name.
var toastChecks = new List<ToastCheck>();
if (options.Only is null || ToastChecksName.Contains(options.Only, StringComparison.OrdinalIgnoreCase))
{
    toastChecks = await RunToastChecksAsync();
    foreach (var check in toastChecks)
        Console.WriteLine($"{ToastChecksName}: {(check.Passed ? "ok    " : "FAILED")} {check.Name}: {check.Detail}");

    await File.WriteAllTextAsync(
        Path.Combine(options.OutputDirectory, "toast-checks.json"),
        JsonSerializer.Serialize(toastChecks, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"{toastChecks.Count(c => c.Passed)} of {toastChecks.Count} toast checks passed");
}

// Profile's push section in a real browser. Part of a full run, or asked for by name.
var pushChecks = new List<ToastCheck>();
if (options.Only is null || PushChecksName.Contains(options.Only, StringComparison.OrdinalIgnoreCase))
{
    pushChecks = await RunPushChecksAsync();
    foreach (var check in pushChecks)
        Console.WriteLine($"{PushChecksName}: {(check.Passed ? "ok    " : "FAILED")} {check.Name}: {check.Detail}");

    await File.WriteAllTextAsync(
        Path.Combine(options.OutputDirectory, "push-checks.json"),
        JsonSerializer.Serialize(pushChecks, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"{pushChecks.Count(c => c.Passed)} of {pushChecks.Count} push checks passed");
}

// The browser's confirmation of a visitor's page view. Part of a full run, or asked for by name.
var viewChecks = new List<ToastCheck>();
if (options.Only is null || ViewChecksName.Contains(options.Only, StringComparison.OrdinalIgnoreCase))
{
    viewChecks = await RunViewChecksAsync();
    foreach (var check in viewChecks)
        Console.WriteLine($"{ViewChecksName}: {(check.Passed ? "ok    " : "FAILED")} {check.Name}: {check.Detail}");

    await File.WriteAllTextAsync(
        Path.Combine(options.OutputDirectory, "view-checks.json"),
        JsonSerializer.Serialize(viewChecks, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"{viewChecks.Count(c => c.Passed)} of {viewChecks.Count} view checks passed");
}

var listProblems = results.Sum(r => r.CollapsedListProblems.Count);
Console.WriteLine(listProblems == 0
    ? "collapsed lists: ok on every shot"
    : $"collapsed lists: FAILED, {listProblems} problem(s) on {results.Count(r => r.CollapsedListProblems.Count > 0)} shot(s) (CollapsedListProblems in report.json)");

var cornerProblems = results.Sum(r => r.CornerButtonProblems.Count);
Console.WriteLine(cornerProblems == 0
    ? $"corner buttons: ok on every shot ({results.Count(r => r.Engine == Engine.WebKit)} in WebKit)"
    : $"corner buttons: FAILED, {cornerProblems} button(s) out of their corner on {results.Count(r => r.CornerButtonProblems.Count > 0)} shot(s) (CornerButtonProblems in report.json)");

var contrastProblems = results.Sum(r => r.HeroContrastProblems.Count);
var heroShots = results.Where(r => r.HeroContrastChecked > 0).ToList();
Console.WriteLine(contrastProblems == 0
    ? $"hero contrast: ok on every shot with hero art ({heroShots.Count} shots, {heroShots.Sum(r => r.HeroContrastChecked)} texts on a white and a black picture; lowest {heroShots.Select(r => r.HeroContrastLowest).DefaultIfEmpty(0).Min():0.00}:1, {heroShots.OrderBy(r => r.HeroContrastLowest).FirstOrDefault()?.File}: {heroShots.OrderBy(r => r.HeroContrastLowest).FirstOrDefault()?.HeroContrastLowestText})"
    : $"hero contrast: FAILED, {contrastProblems} text(s) below the minimum on {results.Count(r => r.HeroContrastProblems.Count > 0)} shot(s) (HeroContrastProblems in report.json)");

return results.Any(r => r.Error is not null) || listProblems > 0 || cornerProblems > 0 || contrastProblems > 0
       || toastChecks.Any(c => !c.Passed) || pushChecks.Any(c => !c.Passed) || viewChecks.Any(c => !c.Passed) ? 1 : 0;

// A visitor's page view confirmed by the browser (js/tvdb-view.js posting the
// page's token to /Metrics/Shown with sendBeacon). The contexts send Chromium's
// user agent without "Headless", which the app would take for a crawler's and
// give no token. Only the anonymous instance's metrics change, by a count.
async Task<List<ToastCheck>> RunViewChecksAsync()
{
    var checks = new List<ToastCheck>();

    async Task CheckAsync(string name, string? initScript, Func<IBrowserContext, IPage, List<IRequest>, List<string>, Task<string>> body)
    {
        await using var context = await browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = 1280, Height = 800 }, Locale = "en-US", UserAgent = chromiumUserAgent
        });
        if (initScript is not null)
            await context.AddInitScriptAsync(initScript);

        var page = await context.NewPageAsync();
        var beacons = new List<IRequest>();
        var consoleErrors = new List<string>();
        page.Request += (_, request) =>
        {
            if (request.Url.Contains("/Metrics/Shown", StringComparison.OrdinalIgnoreCase))
                beacons.Add(request);
        };
        page.Console += (_, message) =>
        {
            if (message.Type == "error") consoleErrors.Add(message.Text);
        };

        try
        {
            checks.Add(new ToastCheck(name, true, await body(context, page, beacons, consoleErrors)));
        }
        catch (Exception ex)
        {
            checks.Add(new ToastCheck(name, false, ex.Message.Split('\n')[0]));
        }
    }

    await CheckAsync("a visitor's page sends one beacon once shown, answered 204 with no cookie", null, async (context, page, beacons, consoleErrors) =>
    {
        var beacon = page.WaitForRequestAsync(r => r.Url.Contains("/Metrics/Shown", StringComparison.OrdinalIgnoreCase), new() { Timeout = 10000 });
        await page.GotoAsync(options.BaseUrl(Site.Anonymous) + "/");
        var request = await beacon;

        if (request.Method != "POST")
            throw new InvalidOperationException($"the beacon was a {request.Method}");
        if (request.PostData is not { } body || !body.StartsWith("token=", StringComparison.Ordinal))
            throw new InvalidOperationException($"the beacon's body was \"{request.PostData}\"");

        var response = await request.ResponseAsync() ?? throw new InvalidOperationException("the beacon had no answer");
        if (response.Status != 204)
            throw new InvalidOperationException($"the beacon was answered {response.Status}");
        if (response.Headers.ContainsKey("set-cookie"))
            throw new InvalidOperationException("the answer set a cookie");

        await page.WaitForTimeoutAsync(1500);
        if (beacons.Count != 1)
            throw new InvalidOperationException($"{beacons.Count} beacons for one view");
        if ((await context.CookiesAsync()).Count is var cookies and > 0)
            throw new InvalidOperationException($"the landing page and its beacon left {cookies} cookie(s)");
        if (consoleErrors.Count > 0)
            throw new InvalidOperationException($"console error: {consoleErrors[0]}");

        return "one POST with the token, 204, no cookie in the browser, no console error";
    });

    // Headless Chromium is always "visible": the init script plays a tab opened in the background.
    const string HiddenTab =
        """
        window.__visibility = 'hidden';
        Object.defineProperty(Document.prototype, 'visibilityState', { get: () => window.__visibility, configurable: true });
        """;

    await CheckAsync("a page opened in the background waits until it is shown", HiddenTab, async (_, page, beacons, _) =>
    {
        await page.GotoAsync(options.BaseUrl(Site.Anonymous) + "/Privacy");
        await page.WaitForTimeoutAsync(2000);
        if (beacons.Count != 0)
            throw new InvalidOperationException("sent while the page was hidden");

        var beacon = page.WaitForRequestAsync(r => r.Url.Contains("/Metrics/Shown", StringComparison.OrdinalIgnoreCase), new() { Timeout = 5000 });
        await page.EvaluateAsync("() => { window.__visibility = 'visible'; document.dispatchEvent(new Event('visibilitychange')); }");
        await beacon;

        return "nothing for 2 s while hidden; one beacon when shown";
    });

    await CheckAsync("a signed-in page sends no beacon", null, async (_, page, beacons, _) =>
    {
        await page.GotoAsync(options.BaseUrl(Site.SignedIn) + "/Dashboard");
        await page.WaitForTimeoutAsync(2000);
        if (beacons.Count != 0 || await page.Locator("script[data-view-token]").CountAsync() != 0)
            throw new InvalidOperationException("a signed-in page carried a view token");

        return "no token and no beacon";
    });

    return checks;
}

// Profile's push section on the signed-in instance. The browser's permission
// prompt is played by an init script that counts the calls, so the check sees
// exactly when the page asks.
async Task<List<ToastCheck>> RunPushChecksAsync()
{
    var checks = new List<ToastCheck>();
    var profile = options.BaseUrl(Site.SignedIn) + "/Account/Profile";

    async Task CheckAsync(string name, string initScript, Func<IPage, Task<string>> body)
    {
        await using var context = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1280, Height = 800 }, Locale = "en-US" });
        await context.AddInitScriptAsync(initScript);
        var page = await context.NewPageAsync();

        try
        {
            checks.Add(new ToastCheck(name, true, await body(page)));
        }
        catch (Exception ex)
        {
            checks.Add(new ToastCheck(name, false, ex.Message.Split('\n')[0]));
        }
    }

    const string CountingPrompt =
        """
        window.__permissionRequests = 0;
        Object.defineProperty(Notification, 'permission', { get: () => 'default', configurable: true });
        Notification.requestPermission = async () => { window.__permissionRequests++; return 'denied'; };
        """;

    await CheckAsync("the page asks for no permission on load, and Turn on asks once", CountingPrompt, async page =>
    {
        await page.GotoAsync(profile);
        await page.Locator("[data-push-state='off']").WaitForAsync();
        await page.WaitForTimeoutAsync(1500);

        var onLoad = await page.EvaluateAsync<int>("() => window.__permissionRequests");
        if (onLoad != 0)
            throw new InvalidOperationException($"asked {onLoad} time(s) before anything was pressed");

        await page.Locator("#pushSwitchOn").ClickAsync();
        await page.Locator("[data-push-state='denied']").WaitForAsync(new() { Timeout = 5000 });

        var afterTap = await page.EvaluateAsync<int>("() => window.__permissionRequests");
        if (afterTap != 1)
            throw new InvalidOperationException($"asked {afterTap} time(s) after one press");

        return "0 requests on load; 1 after pressing Turn on; a refusal shows how to unblock";
    });

    await CheckAsync("the browser's own subscription is marked as this device", BrowserSubscribed, async page =>
    {
        await page.GotoAsync(profile);
        await page.Locator("[data-push-state='on']").WaitForAsync();

        var row = page.Locator(".tvdb-device", new() { HasText = "Chrome on Android" });
        await row.Locator("[data-this-device]").WaitForAsync();
        if (await page.Locator(".tvdb-device [data-this-device]:visible").CountAsync() != 1)
            throw new InvalidOperationException("more than one device is marked as this one");

        return "state on; \"This device\" on the Chrome on Android row only";
    });

    return checks;
}

// Times the toasts on the signed-in instance, at the desktop width (hovering
// needs a mouse; the behaviour does not depend on the width). Every check
// leaves the clone as it found it. The windows are generous on purpose: the
// point is "about five seconds", not a stopwatch.
async Task<List<ToastCheck>> RunToastChecksAsync()
{
    var checks = new List<ToastCheck>();
    var baseUrl = options.BaseUrl(Site.SignedIn);

    async Task CheckAsync(string name, Func<IPage, Task<string>> body, ReducedMotion motion = ReducedMotion.NoPreference)
    {
        await using var context = await browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = 1280, Height = 800 },
            Locale = "en-US",
            ReducedMotion = motion,
        });
        var page = await context.NewPageAsync();

        try
        {
            checks.Add(new ToastCheck(name, true, await body(page)));
        }
        catch (Exception ex)
        {
            checks.Add(new ToastCheck(name, false, ex.Message.Split('\n')[0]));
        }
    }

    // How long the toast stays from the moment the page that shows it has loaded.
    // Fails when it is gone before `stillThereMs`, or still there at `goneByMs`.
    static async Task<string> ExpectClosesAsync(ILocator toast, System.Diagnostics.Stopwatch shown, int stillThereMs, int goneByMs)
    {
        var wait = stillThereMs - (int)shown.ElapsedMilliseconds;
        if (wait > 0)
            await toast.Page.WaitForTimeoutAsync(wait);

        if (!await toast.IsVisibleAsync())
            throw new InvalidOperationException($"gone after {shown.ElapsedMilliseconds} ms, expected to still be there at {stillThereMs} ms");

        try
        {
            await toast.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = goneByMs - (int)shown.ElapsedMilliseconds });
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException($"still there after {goneByMs} ms");
        }

        return $"there at {stillThereMs} ms, gone after {shown.ElapsedMilliseconds} ms";
    }

    static async Task<string> DurationOfAsync(ILocator toast) =>
        await toast.GetAttributeAsync("data-toast-duration") ?? "none";

    // Away from the toast stack (bottom right), so nothing is hovered by accident.
    static Task MouseAwayAsync(IPage page) => page.Mouse.MoveAsync(5, 5);

    await CheckAsync("a success toast is gone after about 5 seconds", async page =>
    {
        await page.GotoAsync($"{baseUrl}/Series/Details/{NotStarted}");
        await MouseAwayAsync(page);
        await RateAsync(page);
        var shown = System.Diagnostics.Stopwatch.StartNew();
        var toast = page.Locator(".tvdb-toast.alert-success");

        try
        {
            if (await DurationOfAsync(toast) != "5000")
                throw new InvalidOperationException($"data-toast-duration is {await DurationOfAsync(toast)}, expected 5000");
            if (await toast.Locator(".tvdb-toast-timer").CountAsync() != 1)
                throw new InvalidOperationException("no countdown bar");

            return await ExpectClosesAsync(toast, shown, stillThereMs: 3500, goneByMs: 7000);
        }
        finally
        {
            await ClearRatingAsync(page);
        }
    });

    await CheckAsync("an Undo toast is still there after 5 seconds and gone after about 10", async page =>
    {
        await page.GotoAsync($"{baseUrl}/Series/Details/{Watching}");
        await MouseAwayAsync(page);
        await StopWatchingAsync(page);
        await MouseAwayAsync(page);
        var toast = page.Locator(".tvdb-toast.alert-success");
        await toast.Locator(".tvdb-toast-action").WaitForAsync();
        var shown = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            if (await DurationOfAsync(toast) != "10000")
                throw new InvalidOperationException($"data-toast-duration is {await DurationOfAsync(toast)}, expected 10000");

            await page.WaitForTimeoutAsync(5500);
            if (!await toast.IsVisibleAsync())
                throw new InvalidOperationException("gone after 5.5 seconds: it must outlast a plain toast");

            return await ExpectClosesAsync(toast, shown, stillThereMs: 8500, goneByMs: 12500);
        }
        finally
        {
            // The Undo went with the toast: resume from the header instead.
            await page.GetByRole(AriaRole.Button, new() { Name = "Resume watching" }).ClickAsync();
            await page.Locator(".tvdb-toast.alert-success").WaitForAsync();
        }
    });

    await CheckAsync("hovering pauses the countdown, and leaving resumes it", async page =>
    {
        await page.GotoAsync($"{baseUrl}/Series/Details/{NotStarted}");
        await MouseAwayAsync(page);
        await RateAsync(page);
        var toast = page.Locator(".tvdb-toast.alert-success");

        try
        {
            await toast.Locator(".tvdb-toast-text").HoverAsync();
            var hovered = System.Diagnostics.Stopwatch.StartNew();
            await page.WaitForTimeoutAsync(7500);

            if (!await toast.IsVisibleAsync())
                throw new InvalidOperationException("closed while hovered");

            var playState = await toast.Locator(".tvdb-toast-timer").EvaluateAsync<string>("bar => getComputedStyle(bar).animationPlayState");
            if (playState != "paused")
                throw new InvalidOperationException($"the bar is {playState} while hovered");

            await MouseAwayAsync(page);
            var left = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await toast.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 6500 });
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException("still there 6.5 seconds after the mouse left");
            }

            return $"there after {hovered.ElapsedMilliseconds - left.ElapsedMilliseconds} ms hovered (bar paused), gone {left.ElapsedMilliseconds} ms after leaving";
        }
        finally
        {
            await ClearRatingAsync(page);
        }
    });

    await CheckAsync("keyboard focus inside the toast pauses it too", async page =>
    {
        await page.GotoAsync($"{baseUrl}/Series/Details/{NotStarted}");
        await MouseAwayAsync(page);
        await RateAsync(page);
        var toast = page.Locator(".tvdb-toast.alert-success");

        try
        {
            var focusedOnArrival = await page.EvaluateAsync<bool>("() => !!document.activeElement.closest('.tvdb-toast')");
            if (focusedOnArrival)
                throw new InvalidOperationException("the toast took focus when it appeared");

            await toast.Locator(".tvdb-close").FocusAsync();
            await page.WaitForTimeoutAsync(7000);
            if (!await toast.IsVisibleAsync())
                throw new InvalidOperationException("closed while its close button had focus");

            // Escape closes the toast that has focus.
            await page.Keyboard.PressAsync("Escape");
            await toast.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 2000 });
            return "there after 7000 ms with focus inside, closed by Escape";
        }
        finally
        {
            await ClearRatingAsync(page);
        }
    });

    await CheckAsync("an error toast is still there after 15 seconds, and Escape closes it", async page =>
    {
        // "Stop watching" for a series that is not in the library is refused with an error toast.
        await page.GotoAsync($"{baseUrl}/Dashboard");
        await MouseAwayAsync(page);
        await page.Locator(".tvdb-catchup-menu form").First.EvaluateAsync(
            "form => { form.action = form.action.replace(/seriesId=\\d+/, 'seriesId=999999999'); form.submit(); }");
        var toast = page.Locator(".tvdb-toast.alert-danger");
        await toast.WaitForAsync();

        if (await DurationOfAsync(toast) != "none")
            throw new InvalidOperationException($"data-toast-duration is {await DurationOfAsync(toast)}, expected none");
        if (await toast.Locator(".tvdb-toast-timer").CountAsync() != 0)
            throw new InvalidOperationException("an error toast has a countdown bar");

        await page.WaitForTimeoutAsync(15000);
        if (!await toast.IsVisibleAsync())
            throw new InvalidOperationException("gone within 15 seconds");

        // Nothing has focus in it: Escape closes the newest toast.
        await page.Keyboard.PressAsync("Escape");
        await toast.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 2000 });
        return "there after 15000 ms, no duration and no bar, closed by Escape";
    });

    await CheckAsync("with reduced motion the bar is hidden and the toast still closes after about 5 seconds", async page =>
    {
        await page.GotoAsync($"{baseUrl}/Series/Details/{NotStarted}");
        await MouseAwayAsync(page);
        await RateAsync(page);
        var shown = System.Diagnostics.Stopwatch.StartNew();
        var toast = page.Locator(".tvdb-toast.alert-success");

        try
        {
            var opacity = await toast.Locator(".tvdb-toast-timer").EvaluateAsync<string>("bar => getComputedStyle(bar).opacity");
            if (opacity != "0")
                throw new InvalidOperationException($"the bar's opacity is {opacity}");

            return "bar hidden; " + await ExpectClosesAsync(toast, shown, stillThereMs: 3500, goneByMs: 7000);
        }
        finally
        {
            await ClearRatingAsync(page);
        }
    }, ReducedMotion.Reduce);

    return checks;
}

async Task<ShotResult> CaptureAsync(Shot shot, Viewport viewport)
{
    var file = $"{shot.Name}_{viewport.Width}.png";
    var result = new ShotResult { File = file, Page = shot.Page, State = shot.State, Width = viewport.Width, Engine = shot.Engine };
    var isWebKit = shot.Engine == Engine.WebKit;

    // A new context every shot: a throwaway profile, nothing kept between shots.
    await using var context = await (isWebKit ? webkit! : browser).NewContextAsync(new()
    {
        ViewportSize = new() { Width = viewport.Width, Height = viewport.Height },
        DeviceScaleFactor = isWebKit ? iPhone.DeviceScaleFactor : viewport.DeviceScaleFactor,
        IsMobile = viewport.IsMobile,
        HasTouch = viewport.IsMobile,
        Locale = "en-US",
        UserAgent = shot.UserAgent ?? (isWebKit ? iPhone.UserAgent : chromiumUserAgent),
    });
    if (shot.InitScript is not null)
        await context.AddInitScriptAsync(shot.InitScript);

    var page = await context.NewPageAsync();
    page.Console += (_, message) =>
    {
        if (message.Type == "error") result.ConsoleErrors.Add(message.Text);
    };
    page.Response += (_, response) =>
    {
        if (response.Status >= 400) result.FailedRequests.Add($"{response.Status} {response.Url}");
    };
    page.Dialog += async (_, dialog) => await dialog.AcceptAsync();

    try
    {
        var response = await page.GotoAsync(options.BaseUrl(shot.Site) + shot.Path, new() { WaitUntil = WaitUntilState.Load });
        result.Status = response?.Status ?? 0;
        await SettleAsync(page);

        if (shot.Prepare is not null)
        {
            await shot.Prepare(page);
            result.Url = new Uri(page.Url).PathAndQuery;
        }
        else
        {
            result.Url = shot.Path;
        }

        if (!shot.ViewportOnly)
            await LoadLazyImagesAsync(page);

        // Every shot, the viewport ones too: after a Prepare that navigated (a
        // mark's redirect) an image the browser has not fetched before is still
        // loading, and the shot would show an empty frame where the page has a
        // picture (the "missing art" of dashboard_expanded-mark until 2026-11-24).
        await WaitForImagesOnScreenAsync(page);

        await FreezeToastCountdownsAsync(page);

        await page.ScreenshotAsync(new()
        {
            Path = Path.Combine(options.OutputDirectory, file),
            FullPage = !shot.ViewportOnly,
            Animations = ScreenshotAnimations.Disabled,
        });

        await MeasureAsync(page, result);
        await CheckCollapsedListsAsync(page, result);
        await CheckCornerButtonsAsync(page, result);
        await CheckHeroContrastAsync(page, result);

        if (shot.Cleanup is not null)
            await shot.Cleanup(page);
    }
    catch (Exception ex)
    {
        result.Error = ex.Message.Split('\n')[0];

        // A shot that changed the data (a mark, a script turned on) puts it back
        // even when it failed, so the shots after it see the seed as it was.
        if (shot.Cleanup is not null)
        {
            try
            {
                await shot.Cleanup(page);
            }
            catch (Exception cleanupEx)
            {
                result.Error += $" (cleanup failed too: {cleanupEx.Message.Split('\n')[0]})";
            }
        }
    }

    return result;
}

// A toast now closes itself, and a screenshot with animations disabled runs
// every finite animation to its end, which is exactly what closes one. So the
// countdown bars are stopped where they are first: the shot shows the bar as
// it was, and the toast is still there for the shot's cleanup to press Undo.
static Task FreezeToastCountdownsAsync(IPage page) =>
    page.EvaluateAsync(
        """
        () => document.querySelectorAll('.tvdb-toast-timer').forEach(bar => {
            const transform = getComputedStyle(bar).transform;
            bar.style.animation = 'none';
            bar.style.transform = transform;
        })
        """);

// Waits for the push section to settle in the given state and brings it to the top of the window.
static async Task ShowPushSectionAsync(IPage page, string state)
{
    await page.Locator($"[data-push-state='{state}']").WaitForAsync();
    // Instant: the theme scrolls smoothly, and a screenshot would catch it halfway.
    await page.Locator("#push").EvaluateAsync("section => section.scrollIntoView({ block: 'start', behavior: 'instant' })");
}

// A rating is the simplest toast without an action: "Rating saved."
// The rating pills are behind the hero's "Rate" disclosure.
static async Task OpenRatingAsync(IPage page)
{
    var disclosure = page.Locator(".tvdb-rating-disclosure");
    if (await disclosure.GetAttributeAsync("open") is null)
        await disclosure.Locator("> summary").ClickAsync();
}

static async Task RateAsync(IPage page)
{
    await OpenRatingAsync(page);
    await page.GetByRole(AriaRole.Button, new() { Name = "Rate this series 7 out of 10" }).ClickAsync();
    await page.Locator(".tvdb-toast.alert-success").WaitForAsync();
}

// Takes the rating away again, so the series is as the seed left it.
static async Task ClearRatingAsync(IPage page)
{
    await OpenRatingAsync(page);
    await page.Locator("button.tvdb-rating-clear").ClickAsync();
    await page.Locator(".tvdb-toast.alert-info").WaitForAsync();
}

// "Stop watching" is in the action row's "⋯" menu.
static async Task StopWatchingAsync(IPage page)
{
    await page.Locator("#titleMenuButton").ClickAsync();
    await page.Locator("#stopWatching").ClickAsync();
}

static async Task SettleAsync(IPage page)
{
    try
    {
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new() { Timeout = 15000 });
    }
    catch (TimeoutException)
    {
        // A slow poster must not fail the shot.
    }

    await page.EvaluateAsync("() => document.fonts.ready");
}

// The images drawn in the viewport, lazy ones included (on screen, they load),
// must have finished loading (or failed: MeasureAsync reports broken ones).
static async Task WaitForImagesOnScreenAsync(IPage page)
{
    try
    {
        await page.WaitForFunctionAsync(
            """
            () => Array.from(document.images)
                .filter(i => {
                    if (i.getClientRects().length === 0) return false;
                    const r = i.getBoundingClientRect();
                    return r.bottom > 0 && r.top < innerHeight && r.right > 0 && r.left < innerWidth;
                })
                .every(i => i.complete)
            """, null, new() { Timeout = 15000 });
    }
    catch (TimeoutException)
    {
        // A slow image must not fail the shot.
    }
}

// Images are loading="lazy": scroll through the page so a full-page
// screenshot does not show empty frames below the fold.
static async Task LoadLazyImagesAsync(IPage page)
{
    await page.EvaluateAsync(
        """
        async () => {
            const step = window.innerHeight;
            for (let y = 0; y < document.documentElement.scrollHeight; y += step) {
                window.scrollTo(0, y);
                await new Promise(r => setTimeout(r, 80));
            }
            window.scrollTo(0, 0);
        }
        """);

    try
    {
        await page.WaitForFunctionAsync(
            "() => Array.from(document.images).every(i => i.complete)", null, new() { Timeout = 15000 });
    }
    catch (TimeoutException)
    {
    }
}

// A list collapsed behind "Show all" ([data-collapsible] without .is-expanded,
// around one or more [data-collapsible-list]: the cast and crew lists, and the
// Dashboard's Continue watching cards and phone rows)
// must show whole people only: every item that is drawn lies fully inside the
// list's box (one cut off by the box, or drawn outside it, is a problem; one
// that is not rendered at all is fine), and nothing covers the last item shown
// (a fixed overlay, such as an open modal or a toast, does not count).
// Run after the screenshot: it scrolls each list's last item into view, since
// elementFromPoint only sees the viewport.
static async Task CheckCollapsedListsAsync(IPage page, ShotResult result)
{
    var problems = await page.EvaluateAsync<string[]>(
        """
        async () => {
            const problems = [];
            const drawn = el => el.getClientRects().length > 0 && getComputedStyle(el).visibility !== 'hidden';
            // An overlay over the whole page (an open modal and its backdrop, the
            // toasts) is fixed in place: it is not content overlapping the list.
            const inOverlay = el => {
                for (let node = el; node && node !== document.body; node = node.parentElement)
                    if (getComputedStyle(node).position === 'fixed') return true;
                return false;
            };
            const lists = Array.from(document.querySelectorAll('[data-collapsible]:not(.is-expanded) [data-collapsible-list]'));
            for (const list of lists) {
                const name = list.id ? '#' + list.id : '.' + list.className.trim().split(/\s+/)[0];
                const box = list.getBoundingClientRect();
                let last = null;
                Array.from(list.children).forEach((item, index) => {
                    if (!drawn(item)) return;
                    // The item and its content: content can spill out of an item's own box.
                    const rects = [item, ...item.querySelectorAll('*')].filter(drawn)
                        .map(e => e.getBoundingClientRect()).filter(r => r.width > 0 && r.height > 0);
                    if (rects.length === 0) return;
                    const top = Math.min(...rects.map(r => r.top));
                    const bottom = Math.max(...rects.map(r => r.bottom));
                    if (top < box.top - 1 || bottom > box.bottom + 1) {
                        problems.push(`${name}: item ${index + 1} is drawn partly or wholly outside the list's box`);
                        return;
                    }
                    last = item;
                });
                if (!last) continue;

                last.scrollIntoView({ block: 'center' });
                await new Promise(r => requestAnimationFrame(() => r()));
                const r = last.getBoundingClientRect();
                const covered = [];
                for (const fx of [0.15, 0.5, 0.85]) {
                    for (const fy of [0.2, 0.5, 0.8]) {
                        const x = r.left + r.width * fx, y = r.top + r.height * fy;
                        const top = document.elementFromPoint(x, y);
                        if (top && !last.contains(top) && !top.contains(last) && !inOverlay(top)) covered.push(top);
                    }
                }
                if (covered.length > 0)
                    problems.push(`${name}: the last item shown is covered (${covered.length} of 9 points)`);
            }
            window.scrollTo(0, 0);
            return problems;
        }
        """);

    result.CollapsedListProblems = problems.ToList();
}

// The round buttons on a picture's corner (a poster's heart, "×" and add or
// check, a Continue watching card's check and "⋯") must sit in that corner:
// 8px (±2) from its right edge and from its top or bottom edge, measured
// against the picture's frame, in every engine. In WebKit the bottom-right
// one once sat 23px in and 35px up, over the title, while Chromium had it
// right. Hidden buttons (cards past the first nine) are skipped.
static async Task CheckCornerButtonsAsync(IPage page, ShotResult result)
{
    var problems = await page.EvaluateAsync<string[]>(
        """
        () => {
            const problems = [];
            const drawn = el => el.getClientRects().length > 0 && getComputedStyle(el).visibility !== 'hidden';
            const holders = '.tvdb-series-card-mark, .tvdb-series-card-like, .tvdb-discover-card-hide, .tvdb-catchup-check, .tvdb-catchup-menu';
            for (const button of document.querySelectorAll('.tvdb-round-button--on-image')) {
                if (!button.closest(holders) || !drawn(button)) continue;
                const card = button.closest('.tvdb-series-card-wrap, .tvdb-catchup-card');
                const frame = card && card.querySelector('.tvdb-series-poster, .tvdb-catchup-media');
                if (!frame || !drawn(frame)) continue;
                const b = button.getBoundingClientRect(), f = frame.getBoundingClientRect();
                if (b.width === 0 || f.width === 0) continue;
                const right = f.right - b.right;
                const atTop = (b.top + b.bottom) / 2 < (f.top + f.bottom) / 2;
                const vertical = atTop ? b.top - f.top : f.bottom - b.bottom;
                if (Math.abs(right - 8) > 2 || Math.abs(vertical - 8) > 2) {
                    const name = button.getAttribute('aria-label') || button.title || button.className;
                    problems.push(`${card.id ? '#' + card.id + ' ' : ''}"${name}": ${Math.round(right)}px from the right, ` +
                        `${Math.round(vertical)}px from the ${atTop ? 'top' : 'bottom'} (want 8±2)`);
                }
            }
            return problems;
        }
        """);

    result.CornerButtonProblems = problems.ToList();
}

// The title hero's text over its art (Series, Movie and Episode Details). axe
// cannot see behind text that sits over an <img> (it reports it for review), so
// the art is replaced by a plain white picture, then a plain black one, and
// each text is measured against what is really drawn behind it: the text is
// made transparent (its own children hidden), the box of its own line boxes
// screenshotted (not the element's padding or border: a chip's rounded edge
// would count as background), and its colour compared with the lightest and
// the darkest pixel there, 1px in from the edges. WCAG AA: 4.5:1, 3:1 for large text (24px, or
// 18.66px bold). Text on something opaque (a paper card, the amber button) is
// left to axe. Toasts, modals, menus and the navbar are hidden meanwhile.
// Runs last, after the screenshot: it changes the page.
static async Task CheckHeroContrastAsync(IPage page, ShotResult result)
{
    if (await page.Locator(".tvdb-hero.has-art .tvdb-hero__art").CountAsync() == 0)
        return;

    var items = await page.EvaluateAsync<JsonElement>(
        """
        () => {
            const style = document.createElement('style');
            style.id = 'contrast-probe-style';
            style.textContent = `
                [data-contrast-probe-active] { color: transparent !important; -webkit-text-fill-color: transparent !important; text-shadow: none !important; }
                [data-contrast-probe-active] * { visibility: hidden !important; }
                .tvdb-toast-stack, .modal, .modal-backdrop, .dropdown-menu, .navbar { visibility: hidden !important; }`;
            document.head.appendChild(style);

            const hero = document.querySelector('.tvdb-hero.has-art');
            const opaque = el => {
                const s = getComputedStyle(el);
                if (s.backgroundImage !== 'none') return true;
                const m = s.backgroundColor.match(/rgba?\(([^)]+)\)/);
                const parts = m ? m[1].split(',').map(Number) : [];
                return parts.length === 3 || parts[3] >= 1;
            };
            const items = [];
            for (const el of hero.querySelectorAll('*')) {
                if (el.closest('template')) continue;
                if (!Array.from(el.childNodes).some(n => n.nodeType === 3 && n.textContent.trim())) continue;
                const s = getComputedStyle(el);
                const r = el.getBoundingClientRect();
                if (el.getClientRects().length === 0 || s.visibility === 'hidden' || r.width < 4 || r.height < 4) continue;
                let onOpaque = false;
                for (let a = el; a && a !== hero; a = a.parentElement) if (opaque(a)) { onOpaque = true; break; }
                if (onOpaque) continue;
                const index = items.length;
                el.setAttribute('data-contrast-probe', String(index));
                const cls = typeof el.className === 'string' && el.className.trim() ? '.' + el.className.trim().split(/\s+/)[0] : '';
                items.push({
                    index,
                    name: el.tagName.toLowerCase() + cls,
                    text: el.textContent.trim().replace(/\s+/g, ' ').slice(0, 40),
                    color: s.color,
                    large: parseFloat(s.fontSize) >= 24 || (parseFloat(s.fontSize) >= 18.66 && parseInt(s.fontWeight, 10) >= 700),
                });
            }
            return items;
        }
        """);

    var lowest = double.MaxValue;
    foreach (var (picture, fill) in new[] { ("white", "#ffffff"), ("black", "#000000") })
    {
        await page.EvaluateAsync(
            """
            async fill => {
                const canvas = document.createElement('canvas');
                canvas.width = 160; canvas.height = 90;
                const context = canvas.getContext('2d');
                context.fillStyle = fill;
                context.fillRect(0, 0, 160, 90);
                const art = document.querySelector('.tvdb-hero__art');
                art.removeAttribute('srcset');
                art.src = canvas.toDataURL('image/png');
                await art.decode();
            }
            """, fill);

        foreach (var item in items.EnumerateArray())
        {
            var index = item.GetProperty("index").GetInt32();
            var probe = page.Locator($"[data-contrast-probe='{index}']");

            // The box of the element's own text (its line boxes), in the window: what
            // the glyphs sit on, not the element's padding or border (a chip's edge).
            var box = await probe.EvaluateAsync<JsonElement>(
                """
                el => {
                    el.scrollIntoView({ block: 'center', behavior: 'instant' });
                    const range = document.createRange();
                    let box = null;
                    for (const node of el.childNodes) {
                        if (node.nodeType !== 3 || !node.textContent.trim()) continue;
                        range.selectNodeContents(node);
                        for (const r of range.getClientRects()) {
                            if (r.width < 1 || r.height < 1) continue;
                            box = box
                                ? { left: Math.min(box.left, r.left), top: Math.min(box.top, r.top), right: Math.max(box.right, r.right), bottom: Math.max(box.bottom, r.bottom) }
                                : { left: r.left, top: r.top, right: r.right, bottom: r.bottom };
                        }
                    }
                    if (!box) return null;
                    el.setAttribute('data-contrast-probe-active', '');
                    return {
                        x: Math.max(0, box.left), y: Math.max(0, box.top),
                        width: Math.min(innerWidth, box.right) - Math.max(0, box.left),
                        height: Math.min(innerHeight, box.bottom) - Math.max(0, box.top),
                    };
                }
                """);
            if (box.ValueKind != JsonValueKind.Object || box.GetProperty("width").GetDouble() < 2 || box.GetProperty("height").GetDouble() < 2)
                continue;

            byte[] png;
            try
            {
                png = await page.ScreenshotAsync(new()
                {
                    Clip = new()
                    {
                        X = (float)box.GetProperty("x").GetDouble(),
                        Y = (float)box.GetProperty("y").GetDouble(),
                        Width = (float)box.GetProperty("width").GetDouble(),
                        Height = (float)box.GetProperty("height").GetDouble(),
                    },
                    Animations = ScreenshotAnimations.Disabled,
                });
            }
            finally
            {
                await probe.EvaluateAsync("el => el.removeAttribute('data-contrast-probe-active')");
            }

            var ratio = await page.EvaluateAsync<double>(
                """
                async ({ png, color }) => {
                    const image = new Image();
                    image.src = 'data:image/png;base64,' + png;
                    await image.decode();
                    const canvas = document.createElement('canvas');
                    canvas.width = image.width; canvas.height = image.height;
                    const context = canvas.getContext('2d');
                    context.drawImage(image, 0, 0);
                    const data = context.getImageData(0, 0, canvas.width, canvas.height).data;
                    const inset = Math.round(devicePixelRatio);
                    const channel = c => { c /= 255; return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4; };
                    const luminance = ([r, g, b]) => 0.2126 * channel(r) + 0.7152 * channel(g) + 0.0722 * channel(b);
                    let light = null, dark = null;
                    for (let y = inset; y < canvas.height - inset; y++) {
                        for (let x = inset; x < canvas.width - inset; x++) {
                            const i = (y * canvas.width + x) * 4;
                            const pixel = [data[i], data[i + 1], data[i + 2]];
                            const l = luminance(pixel);
                            if (!light || l > light.l) light = { l, pixel };
                            if (!dark || l < dark.l) dark = { l, pixel };
                        }
                    }
                    if (!light) return 21;
                    const parts = color.match(/rgba?\(([^)]+)\)/)[1].split(',').map(Number);
                    const alpha = parts.length > 3 ? parts[3] : 1;
                    const contrast = background => {
                        const text = [0, 1, 2].map(k => parts[k] * alpha + background[k] * (1 - alpha));
                        const a = luminance(text), b = luminance(background);
                        return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
                    };
                    return Math.min(contrast(light.pixel), contrast(dark.pixel));
                }
                """, new { png = Convert.ToBase64String(png), color = item.GetProperty("color").GetString() });

            if (ratio < lowest)
                result.HeroContrastLowestText = $"{picture}: {item.GetProperty("name").GetString()} \"{item.GetProperty("text").GetString()}\"";
            lowest = Math.Min(lowest, ratio);
            var minimum = item.GetProperty("large").GetBoolean() ? 3.0 : 4.5;
            if (ratio < minimum)
                result.HeroContrastProblems.Add(
                    $"{picture}: {item.GetProperty("name").GetString()} \"{item.GetProperty("text").GetString()}\" {ratio:0.00}:1 (needs {minimum:0.0})");
        }
    }

    result.HeroContrastChecked = items.GetArrayLength();
    result.HeroContrastLowest = lowest == double.MaxValue ? 0 : Math.Round(lowest, 2);
    await page.EvaluateAsync("() => document.getElementById('contrast-probe-style')?.remove()");
}

static async Task MeasureAsync(IPage page, ShotResult result)
{
    var metrics = await page.EvaluateAsync<JsonElement>(
        """
        () => {
            const doc = document.documentElement;
            const describe = el => el.tagName.toLowerCase()
                + (el.id ? '#' + el.id : '')
                + (typeof el.className === 'string' && el.className.trim() ? '.' + el.className.trim().split(/\s+/).join('.') : '');
            const tooWide = Array.from(document.body.querySelectorAll('*'))
                .filter(el => el.getBoundingClientRect().right > doc.clientWidth + 1 && el.getBoundingClientRect().width > 0)
                .slice(0, 8).map(describe);
            const broken = Array.from(document.images)
                .filter(i => i.complete && i.naturalWidth === 0).map(i => i.currentSrc || i.src);
            return {
                overflow: Math.max(0, doc.scrollWidth - doc.clientWidth),
                tooWide,
                height: doc.scrollHeight,
                imagesWithoutAlt: Array.from(document.images).filter(i => !i.hasAttribute('alt')).length,
                brokenImages: broken,
                title: document.title,
                h1: Array.from(document.querySelectorAll('h1')).map(h => h.textContent.trim()),
            };
        }
        """);

    result.OverflowPx = metrics.GetProperty("overflow").GetInt32();
    result.TooWide = metrics.GetProperty("tooWide").EnumerateArray().Select(e => e.GetString()!).ToList();
    result.PageHeight = metrics.GetProperty("height").GetInt32();
    result.ImagesWithoutAlt = metrics.GetProperty("imagesWithoutAlt").GetInt32();
    result.BrokenImages = metrics.GetProperty("brokenImages").EnumerateArray().Select(e => e.GetString()!).ToList();
    result.Title = metrics.GetProperty("title").GetString();
    result.H1 = metrics.GetProperty("h1").EnumerateArray().Select(e => e.GetString()!).ToList();

    // Not inside frames: the only one in the app is the digest preview's sandboxed
    // frame, where scripts are off, so the scan could never be injected and would wait forever.
    var axe = await page.RunAxe(new Deque.AxeCore.Commons.AxeRunOptions { Iframes = false });
    result.Violations = axe.Violations
        .Select(v => new Violation(
            v.Id,
            v.Impact,
            v.Help,
            v.Nodes.Length,
            v.Nodes.Take(5).Select(n => n.Html.Length > 200 ? n.Html[..200] + "…" : n.Html).ToList(),
            v.Nodes.Take(3).Select(n => n.Any.Concat(n.All).Concat(n.None).FirstOrDefault()?.Message ?? "").ToList()))
        .ToList();
}

// "Mark season watched" lives in the season's "⋯" menu.
static async Task MarkSeasonWatchedAsync(IPage page)
{
    await page.Locator(".tvdb-season-card:has(> details[open]) .tvdb-season-card__menu button").First.ClickAsync();
    await page.GetByRole(AriaRole.Button, new() { Name = "Mark season watched" }).ClickAsync();
}

// Unmarks the last watched episode, then marks it again with the hero's "Mark SxxEyy watched"
// button: the mark that brings the series back to up to date (or finished).
static async Task RewatchLastEpisodeAsync(IPage page)
{
    // The last watched episode may be in a closed season card: open them all first.
    await page.EvaluateAsync("() => document.querySelectorAll('.tvdb-season-cards details, .tvdb-earlier-seasons').forEach(d => d.open = true)");
    // A regular episode: a special never changes whether the series is up to date.
    await page.Locator(".tvdb-season-card:not(.tvdb-season-card--specials) button.tvdb-ep-mark--on").Last.ClickAsync();
    await page.Locator(".tvdb-toast-stack .alert-info").WaitForAsync();
    await page.Locator("#primaryAction").ClickAsync();
    await page.Locator(".tvdb-toast-stack .alert-success[data-toast-kind]").WaitForAsync();
}

// Opens the episode a link on the page points at, also one inside a closed season card.
static async Task OpenEpisodeLinkAsync(IPage page, string selector)
{
    var href = await page.Locator(selector).First.GetAttributeAsync("href")
               ?? throw new InvalidOperationException($"No episode link matches {selector}.");
    await page.GotoAsync(new Uri(new Uri(page.Url), href).ToString());
    await SettleAsync(page);
}

static async Task OpenFirstEpisodeAsync(IPage page)
{
    // The first episode of the season card that is open.
    await page.Locator(".tvdb-season-card details[open] a[href^='/Episodes/Details/']").First.ClickAsync();
    await page.WaitForURLAsync("**/Episodes/Details/**");
    await SettleAsync(page);
}

// Changes the review clone through ../review.sh, which knows the database.
// Returns what the script printed (signin-code prints the code).
static async Task<string> RunReviewScriptAsync(Options options, params string[] arguments)
{
    if (options.ReviewScript is null)
        throw new InvalidOperationException("This shot needs --review-script (review.sh capture passes it).");

    var start = new System.Diagnostics.ProcessStartInfo("bash") { RedirectStandardError = true, RedirectStandardOutput = true };
    start.ArgumentList.Add(options.ReviewScript);
    foreach (var argument in arguments)
        start.ArgumentList.Add(argument);

    using var process = System.Diagnostics.Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var error = await process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();

    if (process.ExitCode != 0)
        throw new InvalidOperationException($"review.sh {string.Join(' ', arguments)} failed: {error}");

    return (await output).Trim();
}

// A signed-out visitor presses the page's primary action ("Add to library") and
// lands on the sign-in page, which says what will happen once they sign in.
static async Task PressAsVisitorAsync(IPage page)
{
    await page.Locator("#primaryAction").ClickAsync();
    await page.WaitForURLAsync(url => url.Contains("/Account/Login", StringComparison.Ordinal));
    await page.Locator("#signInContext").WaitForAsync();
}

// Then signs in with the code from the email (read from the clone's queue),
// and comes back to the page with the action done and its toast.
static async Task SignInWithTheCodeAsync(IPage page, Options options, string email)
{
    await page.Locator("#Email").FillAsync(email);
    await page.WaitForTimeoutAsync(2500); // the form refuses a submit faster than a person could type
    await page.GetByRole(AriaRole.Button, new() { Name = "Send sign-in link" }).ClickAsync();
    await page.Locator("#code").WaitForAsync();

    var code = await RunReviewScriptAsync(options, "signin-code", email);
    await page.Locator("#code").FillAsync(code);
    await page.Locator("#signInCodeSubmit").ClickAsync();
    await page.WaitForURLAsync(url => !url.Contains("/Account/Login", StringComparison.Ordinal));
    await page.Locator(".tvdb-toast-stack .alert-success").WaitForAsync();
}

// On a phone the navigation is collapsed behind the toggler.
static async Task OpenMobileMenuAsync(IPage page)
{
    var toggler = page.Locator(".navbar-toggler");
    if (await toggler.IsVisibleAsync())
    {
        await toggler.ClickAsync();
        await page.Locator(".navbar-collapse.show").WaitForAsync();
    }
}

// A button on a Discover poster pressed: the page must come back to the same card place
// (now another title's) with the toast, or the shot fails.
static async Task DiscoverActionAsync(IPage page, string card, string button, string toast)
{
    var place = page.Locator(card);
    await place.ScrollIntoViewIfNeededAsync();
    var before = await place.Locator("a.tvdb-series-card").GetAttributeAsync("href");

    await place.Locator(button).ClickAsync();
    await page.Locator(".tvdb-toast-stack .alert-success .tvdb-toast-action").WaitForAsync();

    var text = await page.Locator(".tvdb-toast-stack .alert-success .tvdb-toast-text").InnerTextAsync();
    var after = await page.Locator(card + " a.tvdb-series-card").GetAttributeAsync("href");
    if (new Uri(page.Url).Fragment != card || !text.StartsWith(toast, StringComparison.Ordinal) || after == before)
        throw new InvalidOperationException($"{card}: came back to {page.Url} with \"{text}\", the card holding {after} (was {before}).");
}

static async Task UndoDiscoverAsync(IPage page)
{
    await page.Locator(".tvdb-toast-stack").GetByRole(AriaRole.Button, new() { Name = "Undo" }).ClickAsync();
    await page.Locator(".tvdb-toast-stack .alert-info").WaitForAsync();
}

enum Site { SignedIn, Empty, Anonymous }

/// <summary>Which of Playwright's bundled engines takes a shot: Chromium at both widths, WebKit (Safari's) as an iPhone.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<Engine>))]
enum Engine { Chromium, WebKit }

record Shot(
    string Page,
    string State,
    Site Site,
    string Path,
    Func<IPage, Task>? Prepare = null,
    Func<IPage, Task>? Cleanup = null,
    bool ViewportOnly = false,
    string? UserAgent = null,
    string? InitScript = null,
    Engine Engine = Engine.Chromium)
{
    public string Name => $"{Page}_{State}";
}

record Viewport(int Width, int Height, float DeviceScaleFactor, bool IsMobile);

record ToastCheck(string Name, bool Passed, string Detail);

record Violation(string Rule, string? Impact, string Help, int Nodes, List<string> Examples, List<string> Messages);

class ShotResult
{
    public string File { get; set; } = "";
    public string Page { get; set; } = "";
    public string State { get; set; } = "";
    public int Width { get; set; }
    public string? Url { get; set; }
    public int Status { get; set; }
    public string? Title { get; set; }
    public List<string> H1 { get; set; } = [];
    public int PageHeight { get; set; }
    public int OverflowPx { get; set; }
    public List<string> TooWide { get; set; } = [];
    public int ImagesWithoutAlt { get; set; }
    public List<string> BrokenImages { get; set; } = [];
    public List<string> ConsoleErrors { get; set; } = [];
    public List<string> FailedRequests { get; set; } = [];
    public List<Violation> Violations { get; set; } = [];
    public List<string> CollapsedListProblems { get; set; } = [];

    /// <summary>The engine the shot was taken in.</summary>
    public Engine Engine { get; set; }

    /// <summary>Round buttons on a picture that are not 8±2px from their corner (CheckCornerButtonsAsync).</summary>
    public List<string> CornerButtonProblems { get; set; } = [];

    /// <summary>Hero texts below WCAG AA over a white or a black picture (CheckHeroContrastAsync).</summary>
    public List<string> HeroContrastProblems { get; set; } = [];

    /// <summary>How many hero texts were measured (0: no hero over art on the page).</summary>
    public int HeroContrastChecked { get; set; }

    /// <summary>The lowest contrast measured in the hero, as a ratio to 1.</summary>
    public double HeroContrastLowest { get; set; }

    /// <summary>Which text measured <see cref="HeroContrastLowest"/>, and over which picture.</summary>
    public string? HeroContrastLowestText { get; set; }
    public string? Error { get; set; }
}

class Options
{
    public string SignedIn { get; private set; } = "http://localhost:7461";
    public string Empty { get; private set; } = "http://localhost:7462";
    public string Anonymous { get; private set; } = "http://localhost:7463";
    public string OutputDirectory { get; private set; } = "screenshots";
    public string? Only { get; private set; }
    public bool Install { get; private set; }

    /// <summary>--check-launch-guard: check that BrowserLaunch refuses every unsafe launch, without starting a browser.</summary>
    public bool CheckLaunchGuard { get; private set; }
    public string? ReviewScript { get; private set; }

    public string BaseUrl(Site site) => site switch
    {
        Site.SignedIn => SignedIn,
        Site.Empty => Empty,
        _ => Anonymous,
    };

    public static Options Parse(string[] args)
    {
        var options = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--signed-in": options.SignedIn = args[++i].TrimEnd('/'); break;
                case "--empty": options.Empty = args[++i].TrimEnd('/'); break;
                case "--anonymous": options.Anonymous = args[++i].TrimEnd('/'); break;
                case "--out": options.OutputDirectory = args[++i]; break;
                case "--only": options.Only = args[++i]; break;
                case "--install": options.Install = true; break;
                case "--check-launch-guard": options.CheckLaunchGuard = true; break;
                case "--review-script": options.ReviewScript = args[++i]; break;
                default: throw new ArgumentException($"Unknown argument: {args[i]}");
            }
        }

        return options;
    }
}
