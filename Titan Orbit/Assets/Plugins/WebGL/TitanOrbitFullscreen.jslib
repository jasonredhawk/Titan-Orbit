// TitanOrbitFullscreen.jslib
// Browser fullscreen must run inside the original pointer gesture. Unity's C#
// button click often arrives a frame later, and Chrome then refuses
// requestFullscreen. The page publishes the FULL chip rect; this plugin
// hit-tests pointerdown on the canvas and toggles immediately.

mergeInto(LibraryManager.library, {
  TitanOrbitFullscreen_Toggle: function () {
    if (typeof window.TitanOrbitToggleFullscreen === "function")
      window.TitanOrbitToggleFullscreen();
  },

  TitanOrbitFullscreen_IsActive: function () {
    var doc = document;
    if (doc.fullscreenElement || doc.webkitFullscreenElement || doc.mozFullScreenElement)
      return 1;
    return 0;
  },

  TitanOrbitFullscreen_SetButtonRect: function (x, y, w, h) {
    // Normalized 0–1, origin bottom-left (Unity screen space).
    window.TitanOrbitFullscreenRect = { x: x, y: y, w: w, h: h };
  }
});
