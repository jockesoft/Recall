// Confirms a visitor's page view for the site metrics. The layout loads this
// only on a page the server counted as a visitor's view, with that view's
// signed token on the script element. Once the page has loaded and is shown
// (a tab opened in the background waits until it is looked at), the token is
// sent back with navigator.sendBeacon, once. The token says only what kind of
// page this is; no cookie is set and nothing is stored in the browser. A
// scraper that does not run the page's script never confirms its view.
(function () {
    "use strict";

    var script = document.currentScript;
    if (!script || !navigator.sendBeacon) {
        return;
    }

    var token = script.getAttribute("data-view-token");
    var url = script.getAttribute("data-view-url");
    if (!token || !url) {
        return;
    }

    var sent = false;

    function sendWhenShown() {
        if (sent || document.visibilityState !== "visible") {
            return;
        }

        sent = true;
        document.removeEventListener("visibilitychange", sendWhenShown);
        try {
            navigator.sendBeacon(url, new URLSearchParams({ token: token }));
        } catch (e) {
            // Counting a view is never worth an error on the page.
        }
    }

    function loaded() {
        sendWhenShown();
        if (!sent) {
            document.addEventListener("visibilitychange", sendWhenShown);
        }
    }

    if (document.readyState === "complete") {
        loaded();
    } else {
        window.addEventListener("load", loaded, { once: true });
    }
})();
