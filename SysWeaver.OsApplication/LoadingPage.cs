using System;
using System.Net;
using System.Text.Json;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// The loading screen shown while the services load: the application icon, name and description, a busy indicator, a progress bar and the last line of the log.
    /// A self contained html document (no external resources), updated by running the script returned by <see cref="UpdateScript"/>.
    /// </summary>
    public static class LoadingPage
    {
        /// <summary>
        /// Build the html of the loading page
        /// </summary>
        /// <param name="p">The application parameters (display name and description)</param>
        /// <param name="iconUrl">The url of the application icon (ex: a data url), null for none</param>
        /// <returns>The html document</returns>
        public static String Build(AppParams p, String iconUrl)
        {
            var title = WebUtility.HtmlEncode(p.DisplayName ?? p.Name ?? "");
            var desc = WebUtility.HtmlEncode(p.Description ?? "");
            var icon = String.IsNullOrEmpty(iconUrl) ? "" : "<img class=\"icon\" alt=\"\" src=\"" + WebUtility.HtmlEncode(iconUrl) + "\">";
            return Html
                .Replace("$(Title)", title)
                .Replace("$(Description)", desc)
                .Replace("$(Icon)", icon);
        }

        /// <summary>
        /// Get the script that shows a status on the loading page
        /// </summary>
        /// <param name="s">The status</param>
        /// <returns>The script to run in the page</returns>
        public static String UpdateScript(AppLoadStatus s)
        {
            var json = JsonSerializer.Serialize(new
            {
                s.Text,
                Level = s.Level.ToString(),
                s.Done,
                s.Total,
                s.Loaded,
                s.Error,
                s.Problems,
            });
            return "window.SwLoading && window.SwLoading.Update(" + json + ");";
        }

        const String Html = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="color-scheme" content="light dark">
<title>$(Title)</title>
<style>
:root { --bg: #f3f3f3; --fg: #1b1b1b; --dim: #5f5f5f; --track: #dcdcdc; --accent: #2f6fdf; --warn: #9a5b00; --err: #c42b1c; }
@media (prefers-color-scheme: dark) {
  :root { --bg: #202020; --fg: #f0f0f0; --dim: #a8a8a8; --track: #3a3a3a; --accent: #5b9bff; --warn: #f0b35a; --err: #ff8a7a; }
}
html, body { height: 100%; margin: 0; }
body { background: var(--bg); color: var(--fg); font: 14px/1.4 "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif; display: flex; align-items: center; justify-content: center; overflow: hidden; user-select: none; cursor: progress; }
main { display: flex; flex-direction: column; align-items: center; gap: 14px; width: min(560px, 86vw); text-align: center; }
.icon { width: 96px; height: 96px; object-fit: contain; image-rendering: auto; }
h1 { font-size: 22px; font-weight: 600; margin: 4px 0 0; }
.desc { color: var(--dim); margin: -6px 0 6px; }
.desc:empty { display: none; }
.spin { width: 28px; height: 28px; border-radius: 50%; border: 3px solid var(--track); border-top-color: var(--accent); animation: spin 0.9s linear infinite; }
@keyframes spin { to { transform: rotate(360deg); } }
@media (prefers-reduced-motion: reduce) { .spin { animation-duration: 3s; } }
.bar { width: 100%; height: 4px; border-radius: 2px; background: var(--track); overflow: hidden; }
.bar > div { height: 100%; width: 0; background: var(--accent); transition: width 0.25s ease-out; }
.line { width: 100%; min-height: 1.4em; color: var(--dim); font-size: 12px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.line.Warning { color: var(--warn); }
.line.Error { color: var(--err); }
.error { display: none; width: 100%; text-align: left; color: var(--err); font-size: 13px; user-select: text; cursor: auto; }
.error ul { margin: 8px 0 0; padding-left: 18px; color: var(--dim); font-size: 12px; }
body.failed { cursor: auto; }
body.failed .spin, body.failed .bar, body.failed .line { display: none; }
body.failed .error { display: block; }
</style>
</head>
<body>
<main role="status" aria-live="polite">
$(Icon)
<h1>$(Title)</h1>
<div class="desc">$(Description)</div>
<div class="spin" aria-hidden="true"></div>
<div class="bar" aria-hidden="true"><div id="bar"></div></div>
<div class="line" id="line">Starting...</div>
<div class="error" id="error"><div id="errorText"></div><ul id="problems"></ul></div>
</main>
<script>
window.SwLoading = {
  Update(s) {
    const line = document.getElementById("line");
    if (s.Text) {
      line.textContent = s.Text;
      line.title = s.Text;
      line.className = "line " + (s.Level || "");
    }
    const bar = document.getElementById("bar");
    bar.style.width = s.Loaded ? "100%" : (s.Total > 0 ? Math.min(100, Math.round(100 * s.Done / s.Total)) + "%" : "0");
    if (s.Error) {
      document.body.classList.add("failed");
      document.getElementById("errorText").textContent = s.Error;
      const ul = document.getElementById("problems");
      ul.replaceChildren(...(s.Problems || []).filter(x => x !== s.Error).map(x => { const li = document.createElement("li"); li.textContent = x; return li; }));
    }
  }
};
document.addEventListener("contextmenu", e => e.preventDefault());
</script>
</body>
</html>
""";
    }
}
