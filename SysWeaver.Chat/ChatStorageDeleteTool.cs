using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SysWeaver.AI;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.Chat
{
    /// <summary>
    /// The AI tool that deletes stored files and links of the user (<see cref="IUserStorageService"/>).
    /// The <see cref="ChatService"/> registers it in the service manager when <see cref="ChatServiceParams.AiCanDeleteStored"/> is true
    /// (and a user storage service is present), so AI chats and the MCP service only see the tool then.
    /// </summary>
    [AiToolPrefix("")]
    public sealed class ChatStorageDeleteTool : IHaveAiTools
    {
        /// <summary>
        /// Create the tool.
        /// </summary>
        /// <param name="store">The user storage to delete from</param>
        public ChatStorageDeleteTool(IUserStorageService store)
        {
            Store = store ?? throw new ArgumentNullException(nameof(store));
        }

        readonly IUserStorageService Store;

        /// <summary>
        /// The most files and links that one call deletes.
        /// </summary>
        public const int MaxItems = 500;

        /// <summary>
        /// The longest pattern accepted.
        /// </summary>
        public const int MaxPatternLength = 300;

        /// <summary>
        /// ⚠️ DANGEROUS: PERMANENTLY DELETES the user's stored files and/or stored links. A deleted item CAN NOT BE RESTORED, and every link to it that was shared with other people stops working.
        /// ONLY use this tool when the user explicitly asks to delete stored files or links. NEVER use it to tidy up, to free space, to fix an error or on your own initiative.
        /// Required steps, every time:
        /// 1. Call it with DryRun true (the default): nothing is deleted, the result lists every item the pattern matches.
        /// 2. Show the user that list (or the count and some examples when it is long) and ask the user to confirm the deletion. Use the narrowest pattern that matches only what the user wants deleted; a pattern like "*" deletes EVERYTHING the user ever stored.
        /// 3. Only after the user confirmed in their own message, call it again with the same pattern, DryRun false, ConfirmedByUser true and ExpectedCount set to the count of the dry run. If the items changed in between, nothing is deleted.
        /// Wild cards: * matches any text, ? one character, case is ignored. A pattern without / is matched against the file name (ex: "*.png", "draft_*"), a pattern with / against the whole url as GetStoredFiles / GetStoredLinks give it (with or without the leading "../").
        /// A file that is part of a stored link can't be deleted while the link exists: delete the link too (Links and Files both true deletes the links first). At most 500 items are deleted in one call.
        /// </summary>
        /// <param name="request">What to delete</param>
        /// <param name="context">The context for the http request (ignore)</param>
        /// <returns>The matched items, what was deleted and what failed</returns>
        [WebApiAuth]
        [WebApiAudit("UserStorage")]
        [AiTool("🗑️⚠️")]
        public async Task<ChatDeleteStoredResult> DeleteStoredFilesAndLinks(ChatDeleteStored request, HttpServerRequest context)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));
            if (!(request.Files || request.Links))
                throw HttpResponseException.Refused("Set Files and/or Links to true: nothing to delete");
            var pattern = CleanPattern(request.Pattern, context.Prefix);
            if (pattern == null)
                throw HttpResponseException.Refused("A Pattern is required (ex: \"*.png\"): nothing was deleted");
            var matchUrl = pattern.IndexOf('/') >= 0;
            var store = Store;
            const String listPrefix = "../";
            //  Links first: a file that is part of a link can only be deleted after the link
            List<String> links = new();
            List<String> files = new();
            if (request.Links)
                foreach (var x in await store.GetAllStoredLinks(context).ConfigureAwait(false))
                    if (IsMatch(x.Url, pattern, matchUrl))
                        links.Add(x.Url);
            if (request.Files)
                foreach (var x in await store.GetAllStoredFiles(context).ConfigureAwait(false))
                    if (IsMatch(x.Url, pattern, matchUrl))
                        files.Add(x.Url);
            var count = links.Count + files.Count;
            var res = new ChatDeleteStoredResult
            {
                DryRun = request.DryRun,
                Matched = count,
                Links = links.ConvertAll(x => listPrefix + x).ToArray(),
                Files = files.ConvertAll(x => listPrefix + x).ToArray(),
            };
            if (count <= 0)
            {
                res.Message = "Nothing matches the pattern " + pattern.ToQuoted() + ": nothing was deleted";
                return res;
            }
            if (request.DryRun)
            {
                res.Message = "DRY RUN, nothing was deleted. " + count + " item(s) match. Show them to the user and ask for confirmation; only after the user confirmed, call again with DryRun false, ConfirmedByUser true and ExpectedCount " + count + ". Deleting can't be undone.";
                return res;
            }
            if (!request.ConfirmedByUser)
                throw HttpResponseException.Refused("Nothing was deleted: the user must confirm the deletion first (show the items of a dry run, then set ConfirmedByUser true)");
            if (request.ExpectedCount != count)
                throw HttpResponseException.Refused("Nothing was deleted: " + count + " item(s) match now, but ExpectedCount is " + request.ExpectedCount + ". Run a dry run again and ask the user to confirm the new list");
            if (count > MaxItems)
                throw HttpResponseException.Refused("Nothing was deleted: " + count + " item(s) match, at most " + MaxItems + " are deleted in one call. Use a narrower pattern");
            List<String> deleted = new();
            List<String> failed = new();
            async Task Delete(String url, bool isLink)
            {
                try
                {
                    var ok = isLink
                        ? await store.DeleteStoredLink(context, url).ConfigureAwait(false)
                        : await store.DeleteStoredFile(context, url).ConfigureAwait(false);
                    if (ok)
                        deleted.Add(listPrefix + url);
                    else
                        failed.Add(listPrefix + url + ": not found (it may already be deleted)");
                }
                catch (UserNotAllowedException)
                {
                    failed.Add(listPrefix + url + ": the user may not delete it");
                }
                catch (HttpResponseException ex)
                {
                    failed.Add(listPrefix + url + ": " + ex.Message);
                }
            }
            foreach (var x in links)
                await Delete(x, true).ConfigureAwait(false);
            foreach (var x in files)
                await Delete(x, false).ConfigureAwait(false);
            res.Deleted = deleted.ToArray();
            res.Failed = failed.ToArray();
            res.Message = deleted.Count + " item(s) were permanently deleted" + (failed.Count > 0 ? (", " + failed.Count + " failed (see Failed)") : "");
            return res;
        }

        /// <summary>
        /// The pattern in the form of the storage urls: no server prefix, no leading "../" or "/", lower case.
        /// </summary>
        /// <param name="pattern">The pattern of the request</param>
        /// <param name="prefix">The server prefix (ex: "https://host/")</param>
        /// <returns>The pattern, null when it is empty</returns>
        static String CleanPattern(String pattern, String prefix)
        {
            pattern = pattern?.Trim();
            if (String.IsNullOrEmpty(pattern))
                return null;
            if (!String.IsNullOrEmpty(prefix) && pattern.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                pattern = pattern.Substring(prefix.Length);
            for (; ; )
            {
                if (pattern.StartsWith("../", StringComparison.Ordinal))
                    pattern = pattern.Substring(3);
                else if (pattern.StartsWith("./", StringComparison.Ordinal))
                    pattern = pattern.Substring(2);
                else if (pattern.StartsWith('/'))
                    pattern = pattern.Substring(1);
                else
                    break;
            }
            if (pattern.Length > MaxPatternLength)
                throw HttpResponseException.Refused("The Pattern is too long (at most " + MaxPatternLength + " characters): nothing was deleted");
            return pattern.Length > 0 ? pattern.ToLowerInvariant() : null;
        }

        /// <summary>
        /// Check if a stored url matches a pattern.
        /// </summary>
        /// <param name="url">The url of the item (as the storage gives it)</param>
        /// <param name="pattern">The cleaned pattern (lower case)</param>
        /// <param name="matchUrl">True to match the whole url, false to match the file name</param>
        /// <returns>True when it matches</returns>
        static bool IsMatch(String url, String pattern, bool matchUrl)
        {
            if (String.IsNullOrEmpty(url))
                return false;
            var s = matchUrl ? url : url.Substring(url.LastIndexOf('/') + 1);
            return Glob(s.ToLowerInvariant(), pattern);
        }

        /// <summary>
        /// Match a text against a wild card pattern in linear time (no regex, no backtracking blow up): * matches any text (also /), ? one character.
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="pattern">The pattern</param>
        /// <returns>True when the whole text matches</returns>
        static bool Glob(String text, String pattern)
        {
            int t = 0, p = 0, star = -1, mark = 0;
            while (t < text.Length)
            {
                if ((p < pattern.Length) && ((pattern[p] == '?') || (pattern[p] == text[t])))
                {
                    ++t;
                    ++p;
                    continue;
                }
                if ((p < pattern.Length) && (pattern[p] == '*'))
                {
                    star = p++;
                    mark = t;
                    continue;
                }
                if (star < 0)
                    return false;
                p = star + 1;
                t = ++mark;
            }
            while ((p < pattern.Length) && (pattern[p] == '*'))
                ++p;
            return p == pattern.Length;
        }
    }


    /// <summary>
    /// What <see cref="ChatStorageDeleteTool.DeleteStoredFilesAndLinks"/> deletes.
    /// </summary>
    public sealed class ChatDeleteStored
    {
        /// <summary>
        /// The wild card pattern of the items to delete (required). * matches any text, ? one character, case is ignored.
        /// Without a / it is matched against the file name (ex: "*.png"), with a / against the whole url.
        /// WARNING: "*" matches every stored item of the user.
        /// </summary>
        public String Pattern;

        /// <summary>
        /// True to delete matching stored files.
        /// </summary>
        public bool Files = true;

        /// <summary>
        /// True to delete matching stored links.
        /// </summary>
        public bool Links = true;

        /// <summary>
        /// True (default): nothing is deleted, the result lists what matches. Always do a dry run first and show the result to the user.
        /// </summary>
        public bool DryRun = true;

        /// <summary>
        /// Set to true ONLY when the user confirmed this exact deletion in their own message, after seeing the items of a dry run.
        /// </summary>
        public bool ConfirmedByUser;

        /// <summary>
        /// The number of items the dry run matched; when deleting, nothing is deleted if the pattern matches another number of items now.
        /// </summary>
        public int ExpectedCount;
    }


    /// <summary>
    /// The result of <see cref="ChatStorageDeleteTool.DeleteStoredFilesAndLinks"/>.
    /// </summary>
    public sealed class ChatDeleteStoredResult
    {
        /// <summary>
        /// True when nothing was deleted (a dry run).
        /// </summary>
        public bool DryRun;

        /// <summary>
        /// The number of files and links that match the pattern.
        /// </summary>
        public int Matched;

        /// <summary>
        /// What happened, and what to do next.
        /// </summary>
        public String Message;

        /// <summary>
        /// The matching links (urls).
        /// </summary>
        public String[] Links;

        /// <summary>
        /// The matching files (urls).
        /// </summary>
        public String[] Files;

        /// <summary>
        /// The items that were deleted (null in a dry run).
        /// </summary>
        public String[] Deleted;

        /// <summary>
        /// The items that couldn't be deleted, with the reason (null in a dry run).
        /// </summary>
        public String[] Failed;
    }
}
