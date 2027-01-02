// TitanOrbitTouchPlay.jslib
// Unity WebGL cannot trust Application.isMobilePlatform — phone browsers report
// WebGLPlayer. This plugin reads the user agent so a phone gets the touch HUD
// while a desktop browser (even a touchscreen laptop) keeps mouse aim.

mergeInto(LibraryManager.library, {
  TitanOrbitTouchPlay_IsMobileBrowser: function () {
    // navigator is missing in some non-browser hosts; treat those as desktop.
    if (typeof navigator === "undefined")
      return 0;

    var ua = navigator.userAgent || "";
    // Classic phone / tablet tokens. iPadOS 13+ may omit iPad and look like Mac.
    if (/Android|iPhone|iPad|iPod|Mobile|webOS|BlackBerry|IEMobile|Opera Mini/i.test(ua))
      return 1;

    // iPadOS desktop-class UA: Macintosh + multi-touch is a tablet, not a laptop trackpad.
    if (navigator.platform === "MacIntel" && navigator.maxTouchPoints > 1)
      return 1;

    return 0;
  }
});
