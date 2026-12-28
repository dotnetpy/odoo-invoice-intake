// Dark mode is the default. Fluent UI keeps the user's choice under this key;
// when nothing is stored yet, store dark so the first paint and the theme
// toggle agree. A choice made with the toggle is kept as it is.
(function () {
  var key = "fluentui-blazor:theme-settings";
  try {
    var stored = JSON.parse(localStorage.getItem(key) || "null");
    if (!stored || typeof stored !== "object") {
      localStorage.setItem(key, JSON.stringify({ mode: "dark" }));
    } else if (stored.mode !== "dark" && stored.mode !== "light") {
      stored.mode = "dark";
      localStorage.setItem(key, JSON.stringify(stored));
    }
  } catch (e) {
    // Storage blocked: the data-theme attribute on <body> still selects dark.
  }
})();
