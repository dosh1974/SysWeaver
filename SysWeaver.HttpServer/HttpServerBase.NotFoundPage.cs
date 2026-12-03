using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Net
{
    public abstract partial class HttpServerBase
    {
        /// <summary>
        /// The local url of the template of the 404 page (srcWeb/app/404.html, embedded). An application replaces it like app/Home.html or
        /// app/Welcome.html: a service (or module) that serves its own "app/404.html".
        /// </summary>
        public const String NotFoundPageUrl = "app/404.html";

        /// <summary>
        /// The prefix of the variables of the 404 page template (besides the server's own variables, ex: "${#EnvInfo.AppDisplayName}"):
        /// <list type="bullet">
        /// <item>NotFound.Url: the url that wasn't found (the path as the client asked for it, without the query)</item>
        /// <item>NotFound.Root: the relative url of the site root ("./", "../" ...), use it as the base element (the page is served at the missing url)</item>
        /// <item>NotFound.Lang: the language of the texts</item>
        /// <item>NotFound.Title, NotFound.Message, NotFound.Home: the texts (translated)</item>
        /// </list>
        /// </summary>
        public const String NotFoundVarPrefix = "NotFound.";

        /// <summary>
        /// The parsed 404 page template and the etag of the file it was made from
        /// </summary>
        sealed class NotFoundPageCache
        {
            public NotFoundPageCache(String etag, TextTemplate template)
            {
                Etag = etag;
                Template = template;
            }

            public readonly String Etag;
            public readonly TextTemplate Template;
        }

        volatile NotFoundPageCache NotFoundPage;

        /// <summary>
        /// True if a missing url is (most likely) a page of a browser: it ends with ".html", ".htm" or "/" (a folder, the server adds "index.html")
        /// </summary>
        /// <param name="data">The request</param>
        /// <returns>True for a page</returns>
        static bool IsPageUrl(HttpServerRequest data)
        {
            if (data.DidIndex)
                return true;
            var s = data.LocalUrl.AsSpan();
            var q = s.IndexOf('?');
            if (q >= 0)
                s = s.Slice(0, q);
            return s.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) || s.EndsWith("/", StringComparison.Ordinal);
        }

        /// <summary>
        /// The relative url of the site root from a local url ("./" at the root, "../" one folder down ...)
        /// </summary>
        static String RootFrom(String localUrl)
        {
            var s = localUrl.AsSpan();
            var q = s.IndexOf('?');
            if (q >= 0)
                s = s.Slice(0, q);
            var depth = s.Count('/');
            if (depth <= 0)
                return "./";
            var sb = new StringBuilder(depth * 3);
            for (int i = 0; i < depth; ++i)
                sb.Append("../");
            return sb.ToString();
        }

        /// <summary>
        /// The url that wasn't found as the client asked for it: the path (without the "index.html" that the server adds to a folder; the query isn't part of it)
        /// </summary>
        static String MissingUrl(HttpServerRequest data)
        {
            var u = data.LocalUrl ?? "";
            if (data.DidIndex)
            {
                var q = u.IndexOf('?');
                var path = q < 0 ? u : u.Substring(0, q);
                if (path.EndsWith("index.html", StringComparison.Ordinal))
                    u = String.Concat(path.AsSpan(0, path.Length - 10), q < 0 ? "" : u.AsSpan(q));
            }
            return "/" + u;
        }

        /// <summary>
        /// Get the 404 page for a request (from the template <see cref="NotFoundPageUrl"/>, the texts in the language of the session)
        /// </summary>
        /// <param name="data">The request</param>
        /// <returns>The page (UTF-8), null if the template isn't available (the plain 404 text is used)</returns>
        async Task<ReadOnlyMemory<Byte>?> GetNotFoundPage(HttpServerRequest data)
        {
            var url = String.Concat(data.Prefix, NotFoundPageUrl);
            var cache = NotFoundPage;
            var read = await InternalRead(url, data.Session, cache?.Etag).ConfigureAwait(false);
            TextTemplate template;
            if (read == null)
            {
                //  Not modified (the cached template), or not available
                if ((cache == null) || (cache.Etag == null))
                    return null;
                template = cache.Template;
            }
            else
            {
                var text = Encoding.UTF8.GetString(read.Item1.Span);
                if (String.IsNullOrWhiteSpace(text))
                    return null;
                template = new TextTemplate(text, "${", "}", name => IsTemplateVariable(name) || name.StartsWith(NotFoundVarPrefix, StringComparison.Ordinal));
                //  (a handler without an etag is read every time)
                NotFoundPage = new NotFoundPageCache(read.Item2, template);
            }
            var lang = data.Language;
            var tr = Translator;
            var title = tr.TranslateSafe("Page not found", lang, "en", "The title of the page that is shown when a web page doesn't exist (a 404 error in a web application)");
            var message = tr.TranslateSafe("The page you asked for doesn't exist. It may have been moved or removed, or the address may be mistyped.", lang, "en", "The message of the page that is shown when a web page doesn't exist (a 404 error in a web application), below the address that wasn't found");
            var home = tr.TranslateSafe("Home", lang, "en", "The text of a button that goes to the start page of the web application, on the page that is shown when a web page doesn't exist");
            var vars = new Dictionary<String, String>(StringComparer.Ordinal)
            {
                [NotFoundVarPrefix + "Url"] = MissingUrl(data),
                [NotFoundVarPrefix + "Root"] = RootFrom(data.LocalUrl ?? ""),
                [NotFoundVarPrefix + "Lang"] = lang,
                [NotFoundVarPrefix + "Title"] = await title.ConfigureAwait(false),
                [NotFoundVarPrefix + "Message"] = await message.ConfigureAwait(false),
                [NotFoundVarPrefix + "Home"] = await home.ConfigureAwait(false),
            };
            return ApplyTemplate(template, GetVars(true, data), vars);
        }

        /// <summary>
        /// Set the body of a 404: the 404 page for a page url (see <see cref="IsPageUrl"/>), else the plain 404 text
        /// </summary>
        /// <param name="data">The request (the status code is set)</param>
        async Task Set404Body(HttpServerRequest data)
        {
            if (IsPageUrl(data))
            {
                ReadOnlyMemory<Byte>? page = null;
                try
                {
                    page = await GetNotFoundPage(data).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    NotFoundPageErrors.OnException(ex);
                }
                if (page != null)
                {
                    data.SetResMime("text/html; charset=utf-8");
                    //  (the texts depend on the session language, the url on the request)
                    data.SetResHeader("Cache-Control", "no-store");
                    data.SetResBody(page.Value.Span);
                    return;
                }
            }
            data.SetResText(await Get404Text(data.Language).ConfigureAwait(false));
        }

        /// <summary>
        /// Failures to make the 404 page (the plain 404 text is used instead)
        /// </summary>
        readonly ExceptionTracker NotFoundPageErrors = new ExceptionTracker();
    }
}
