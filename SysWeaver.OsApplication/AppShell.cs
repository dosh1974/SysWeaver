using System;
using System.Linq;
using System.Text.Json;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// Scripts that the OS back-ends run in the pages of the embedded browser (the same on every OS)
    /// </summary>
    public static class AppShell
    {
        /// <summary>
        /// The script that runs first in every top level page: window.SysWeaverHost says that the page runs in a native application,
        /// window.SysWeaverAppParams gets the defaults of <see cref="AppParams.ShellParams"/> (also when the page assigns its own object later, its own values win).
        /// </summary>
        /// <param name="p">The application parameters</param>
        /// <param name="hostType">The type of browser (window.SysWeaverHost.Type), ex: "WebView2"</param>
        /// <param name="hasNavigationButtons">True if the window has Back, Forward, Reload and Home buttons (then the shell shows no back button by default)</param>
        /// <returns>The script</returns>
        public static String BuildScript(AppParams p, String hostType, bool hasNavigationButtons)
        {
            var json = (p.ShellParams ?? (hasNavigationButtons ? "{}" : "{\"Navigation\":true}")).Trim();
            try
            {
                if (String.IsNullOrEmpty(json))
                    json = "{}";
                using var d = JsonDocument.Parse(json);
                if (d.RootElement.ValueKind != JsonValueKind.Object)
                    throw new Exception("Not an object");
            }
            catch (Exception ex)
            {
                AppHost.WriteError("Invalid " + nameof(AppParams.ShellParams) + " " + json.ToQuoted() + " (ignored)", ex);
                json = "{}";
            }
            return String.Concat(
                "(() => { if (window.top !== window.self) return;",
                "Object.defineProperty(window, \"SysWeaverHost\", { value: Object.freeze({ Type: ", JsonSerializer.Serialize(hostType ?? ""), ", Native: true }), enumerable: true });",
                "const defaults = ", json, ";",
                "const apply = v => { if (v && typeof v === \"object\") for (const k of Object.keys(defaults)) if (!(k in v)) v[k] = defaults[k]; return v; };",
                "let value = apply({});",
                "Object.defineProperty(window, \"SysWeaverAppParams\", { configurable: true, enumerable: true, get: () => value, set: v => { value = apply(v); } });",
                "})();");
        }

        /// <summary>
        /// A script that returns the descriptions of the unsaved edits of the page as a json array of strings (Sw.Page.DirtyTexts, includes the pages in frames).
        /// Parse the result with <see cref="ParseDirtyTexts"/>.
        /// </summary>
        public const String DirtyTextsScript = "(() => { try { const P = window.Sw && window.Sw.Page; if (!P || typeof P.DirtyTexts !== \"function\") return []; return P.DirtyTexts(true).map(x => (x && typeof x === \"object\") ? String(x.Text || \"\") : String(x)); } catch { return []; } })()";

        /// <summary>
        /// Parse the result of <see cref="DirtyTextsScript"/>
        /// </summary>
        /// <param name="json">The json result</param>
        /// <returns>The distinct, non empty descriptions (empty if none or on any error)</returns>
        public static String[] ParseDirtyTexts(String json)
        {
            try
            {
                if (String.IsNullOrEmpty(json))
                    return [];
                using var d = JsonDocument.Parse(json);
                if (d.RootElement.ValueKind != JsonValueKind.Array)
                    return [];
                return d.RootElement.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()?.Trim() : null).Where(x => !String.IsNullOrEmpty(x)).Distinct().ToArray();
            }
            catch
            {
                return [];
            }
        }

        /// <summary>
        /// The "Close without saving?" question for the unsaved edits
        /// </summary>
        /// <param name="texts">The descriptions of the unsaved edits (from <see cref="ParseDirtyTexts"/>)</param>
        /// <returns>The question</returns>
        public static String CloseWithoutSavingText(String[] texts)
            => "There are unsaved changes:\n\n" + String.Join("\n", texts.Take(8).Select(x => "- " + x)) + "\n\nClose without saving?";
    }
}
