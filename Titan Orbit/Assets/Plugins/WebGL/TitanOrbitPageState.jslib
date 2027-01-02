// TitanOrbitPageState.jslib
// A phone that dims and locks freezes the page. No packets go out, and Unity
// Relay drops a silent player after about ten seconds. This plugin holds the
// browser's screen wake lock during a match and measures how long the page was
// hidden, so the game can reconnect right away instead of waiting out a timer.

mergeInto(LibraryManager.library, {
  $TitanOrbitPage: {
    installed: false,
    wantAwake: false,
    lock: null,
    pending: false,
    hiddenSince: 0,
    hiddenMs: 0,

    install: function () {
      if (TitanOrbitPage.installed || typeof document === "undefined")
        return;
      TitanOrbitPage.installed = true;

      document.addEventListener("visibilitychange", function () {
        if (document.visibilityState === "hidden") {
          TitanOrbitPage.hiddenSince = Date.now();
          return;
        }
        if (TitanOrbitPage.hiddenSince > 0) {
          TitanOrbitPage.hiddenMs += Date.now() - TitanOrbitPage.hiddenSince;
          TitanOrbitPage.hiddenSince = 0;
        }
        // The browser releases the lock whenever the page is hidden.
        TitanOrbitPage.acquire();
      });

      // Some browsers only grant the lock from a tap, and battery savers can take it
      // back mid-match. The next touch asks again.
      var retry = function () { TitanOrbitPage.acquire(); };
      window.addEventListener("touchend", retry, { passive: true, capture: true });
      window.addEventListener("click", retry, { passive: true, capture: true });
    },

    acquire: function () {
      if (!TitanOrbitPage.wantAwake || TitanOrbitPage.lock || TitanOrbitPage.pending)
        return;
      if (typeof navigator === "undefined" || !navigator.wakeLock)
        return;
      if (document.visibilityState !== "visible")
        return;

      TitanOrbitPage.pending = true;
      navigator.wakeLock.request("screen").then(function (lock) {
        TitanOrbitPage.pending = false;
        // The match ended while the browser was still answering.
        if (!TitanOrbitPage.wantAwake) {
          lock.release();
          return;
        }
        TitanOrbitPage.lock = lock;
        lock.addEventListener("release", function () {
          if (TitanOrbitPage.lock === lock)
            TitanOrbitPage.lock = null;
        });
      }, function () {
        TitanOrbitPage.pending = false;
      });
    }
  },

  TitanOrbitPage_SetKeepAwake__deps: ["$TitanOrbitPage"],
  TitanOrbitPage_SetKeepAwake: function (on) {
    TitanOrbitPage.install();
    TitanOrbitPage.wantAwake = !!on;
    if (on) {
      TitanOrbitPage.acquire();
      return;
    }
    var lock = TitanOrbitPage.lock;
    TitanOrbitPage.lock = null;
    if (lock)
      lock.release();
  },

  TitanOrbitPage_ConsumeHiddenMs__deps: ["$TitanOrbitPage"],
  TitanOrbitPage_ConsumeHiddenMs: function () {
    TitanOrbitPage.install();
    var ms = TitanOrbitPage.hiddenMs;
    TitanOrbitPage.hiddenMs = 0;
    // Fits a C# int even after days in the background.
    return Math.min(ms, 2000000000) | 0;
  }
});
