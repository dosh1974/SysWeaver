using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Reflection;
using System.Threading.Tasks;
using SysWeaver.Compression;
using SysWeaver.Data;
using SysWeaver.Db;
using SysWeaver.IsoData;
using SysWeaver.Net;
using SysWeaver.Translation;

namespace SysWeaver.MicroService
{



    /// <summary>
    /// A service that uses a memory and database to cache translation request.
    /// </summary>
    [WebApiUrl("translator")]
    public class TranslatorDbCacheService : IHaveStats, IPerfMonitored, ITranslator
    {
        /// <summary>
        /// Create the service, the database tables are initialized in the background
        /// </summary>
        /// <param name="manager">The service manager (must contain an <see cref="IInternalTranslator"/> that does the actual translations)</param>
        /// <param name="p">Parameters, null uses defaults</param>
        public TranslatorDbCacheService(ServiceManager manager, TranslatorDbCacheParams p = null)
        {
            p = p ?? new TranslatorDbCacheParams();
            MemCaches[0] = new FastMemCache<string, string>(TimeSpan.FromSeconds(Math.Max(30, p.ShortMemCacheDuration)), StringComparer.Ordinal);
            MemCaches[1] = new FastMemCache<string, string>(TimeSpan.FromSeconds(Math.Max(30, p.MediumMemCacheDuration)), StringComparer.Ordinal);
            MemCaches[2] = new FastMemCache<string, string>(TimeSpan.FromSeconds(Math.Max(30, p.LongMemCacheDuration)), StringComparer.Ordinal);
            DbCacheDurations[0] = TimeSpan.FromHours(Math.Max(1, p.ShortDbCacheDuration)).Ticks;
            DbCacheDurations[1] = TimeSpan.FromHours(Math.Max(1, p.MediumDbCacheDuration)).Ticks;
            DbCacheDurations[2] = TimeSpan.FromHours(Math.Max(1, p.LongDbCacheDuration)).Ticks;
            RebuildInputs = p.RebuildInputs;
            MaxRandom = TimeSpan.FromHours(Math.Max(0, p.RandomizeExpiration)).Ticks;
            MaxRandomMask = MaxRandom.MaxMask();

            T = manager.Get<IInternalTranslator>(p.TranslatorInstance);
            var db = LegacyStart(p, manager);
            Db = db;
            Init(db, p).RunAsync();
            PruneTask = new PeriodicTask(Prune, 60000);
        }

        async Task<bool> Prune()
        {
            using (PerfMon.Track(nameof(Prune)))
            {
                long count = 0;
                foreach (var t in MemCaches)
                {
                    t.Prune();
                    count += t.GetCount();
                }
                Interlocked.Exchange(ref MemCacheSize, count);
                var cc = PruneCount;
                ++cc;
                PruneCount = cc;
                if ((cc & 127) != 1)
                    return true;
            }
            using (PerfMon.Track(nameof(Prune) + ".Db"))
            {
                //  Keep entries longer than the cache expiration, will re-use id's more frequent and probably lead to better db performance
                var now = DateTime.UtcNow.Ticks;
                await using var c = await Db.OpenAsync().ConfigureAwait(false);
                await c.DeleteAsync<DbTranslation>(x => x.Expiration < now).ConfigureAwait(false);
                await c.DeleteAsync<DbInput>(x => x.Expiration < now).ConfigureAwait(false);
                return true;
            }
        }

        long MemCacheSize;

        long PruneCount;


        readonly PeriodicTask PruneTask;

        /// <summary>
        /// Stops the periodic pruning of the caches
        /// </summary>
        public void Dispose()
        {
            PruneTask.Dispose();
        }

        // MIGRATION: old ReadOnly = "don't create / alter tables" (writes were allowed); the new DbParams.ReadOnly is strict.
        static Database LegacyStart(DbParams p, IMessageHost msg)
        {
            var ro = p.ReadOnly;
            if (!ro)
                return Database.Start(p, msg);
            p.ReadOnly = false;
            var auto = p.AutoEnsure;
            p.AutoEnsure = false;
            var policy = p.SchemaPolicy;
            p.SchemaPolicy = DbSchemaPolicy.ReportOnly;   // never creates or alters anything (schema, tables, columns, indices): only reports
            try
            {
                return Database.Start(p, msg);
            }
            finally
            {
                p.ReadOnly = ro;
                p.AutoEnsure = auto;
                p.SchemaPolicy = policy;
            }
        }

        // MIGRATION: old InitTable/ValidateTable added missing columns and indices (it also altered / dropped columns: not done anymore)
        static readonly DbSchemaPolicy LegacyPolicy = DbSchemaPolicy.AddMissing;

        async Task Init(Database db, TranslatorDbCacheParams p)
        {
            await db.Ready.ConfigureAwait(false);
            //  InitTable / ValidateTable did nothing when ReadOnly
            if (p.ReadOnly)
                return;
            await db.EnsureAsync(LegacyPolicy, db.Table<DbTranslation>()).ConfigureAwait(false);
            await db.EnsureAsync(LegacyPolicy, db.Table<DbInput>()).ConfigureAwait(false);
            //  The old ValidateTable calls (the tables are already ensured with this policy: cached, nothing is read again)
            await db.EnsureAsync(LegacyPolicy, db.Table<DbTranslation>()).ConfigureAwait(false);
            await db.EnsureAsync(LegacyPolicy, db.Table<DbInput>()).ConfigureAwait(false);
        }

        readonly Database Db;

        readonly long[] DbCacheDurations = new long[3];

        readonly IInternalTranslator T;


        readonly FastMemCache<String, String>[] MemCaches = new FastMemCache<string, string>[3];

        /// <summary>
        /// One build / edit of a translation (by hash) at a time in this process: a waiter finds the fresh row instead of translating again
        /// </summary>
        readonly AsyncObjectLock<String> HashLocks = new AsyncObjectLock<String>(StringComparer.Ordinal);


        static String GetFrom(string from)
        {
            from = from?.Trim();
            return String.IsNullOrEmpty(from) ? "*" : from;
        }
        static String GetTo(string to)
            => to.Trim();


        /// <summary>
        /// Tos and from must be validated
        /// </summary>
        /// <param name="text"></param>
        /// <param name="tos"></param>
        /// <param name="from"></param>
        /// <param name="context"></param>
        /// <param name="effort"></param>
        /// <param name="retention"></param>
        /// <param name="contentType"></param>
        /// <returns></returns>
        async Task<string[]> InternalValidated(string text, string[] tos, string from, String context, TranslationEffort effort, TranslationCacheRetention retention, TranslationContentTypes contentType)
        {
            var count = tos.Length;
            if (String.IsNullOrEmpty(text))
                return ArrayExt.Create(count, text);
            var res = GC.AllocateUninitializedArray<String>(count);
            var cache = MemCaches[(int)effort];
            for (int i = 0; i < count; ++i)
            {
                var to = tos[i];
                Interlocked.Increment(ref TranslationCount);
                res[i] = await cache.GetOrUpdateAsync(DbTranslation.ComputeHash(text, to, from, context), hash => InternalTranslate(hash, from, to, text, context, effort, retention, contentType)).ConfigureAwait(false);
            }
            return res;
        }


        #region ITranslator

        /// <summary>
        /// Return a list of supported source languages
        /// </summary>
        /// <returns>A list of supported source languages</returns>
        public IReadOnlyList<string> SupportedSourceLanguages() => T.SupportedSourceLanguages();


        /// <summary>
        /// Return a list of supported target languages 
        /// </summary>
        /// <returns>A list of supported target languages</returns>
        public IReadOnlyList<String> SupportedTargetLanguages() => T.SupportedTargetLanguages();

        /// <summary>
        /// Translate some text to one or more languages
        /// </summary>
        /// <param name="request">Parameters</param>
        /// <returns>Translations in the same order as specified in the parameters</returns>
        public Task<string[]> Translate(TranslateRequest request)
            => Translate(request.Text, request.To, request.From, request.Context, request.Effort, request.Retention, request.ContentType);

        async Task<string[]> Translate(string text, string to, string from, String context, TranslationEffort effort, TranslationCacheRetention retention, TranslationContentTypes contentType)
        {
            if (text.FastStartsWith(TranslationTools.NoTranslatePrefix))
                return ArrayExt.Create(to.Split(',').Length, text.Substring(TranslationTools.NoTranslatePrefixLength));
            if (!text.AnyLetter())
                return ArrayExt.Create(to.Split(',').Length, text);
            var fromO = from;
            var translator = T;
            from = GetFrom(from);
            if (from != "*")
            {
                from = translator.CanTranslateFrom(from);
                if (from == null)
                    throw new Exception("Can't translate from \"" + fromO + "\"");
            }
            var tos = to.Split(',');
            var count = tos.Length;
            var res = GC.AllocateUninitializedArray<string>(count);
            var cache = MemCaches[(int)retention];
            for (int i = 0; i < count; ++i)
            {
                to = GetTo(tos[i]);
                Interlocked.Increment(ref TranslationCount);
                res[i] = await cache.GetOrUpdateAsync(DbTranslation.ComputeHash(text, to, from, context), hash => InternalTranslate(hash, from, to, text, context, effort, retention, contentType)).ConfigureAwait(false);
            }
            return res;
        }

        /// <summary>
        /// Translate multiple texts to one or more languages
        /// </summary>
        /// <param name="request">Parameters</param>
        /// <returns>Translations in the same order as specified in the parameters</returns>
        public Task<string[]> TranslateMultiple(TranslateMultipleRequest request)
            => TranslateMultiple(request.Texts, request.To, request.From, request.Context, request.Effort, request.Retention, request.ContentType);

        async Task<string[]> TranslateMultiple(string[] texts, string to, string from, String context, TranslationEffort effort, TranslationCacheRetention retention, TranslationContentTypes contentType)
        {
            var c = texts.Length;
            if (c <= 0)
                return null;
            if (c == 1)
                return await Translate(texts[0], to, from, context, effort, retention, contentType).ConfigureAwait(false);
            var fromO = from;
            var translator = T;
            from = GetFrom(from);
            if (from != "*")
            {
                from = translator.CanTranslateFrom(from);
                if (from == null)
                    throw new Exception("Can't translate from \"" + fromO + "\"");
            }
            var tos = to.Split(',');
            var count = tos.Length;
            for (int i = 0; i < count; ++ i)
            {
                to = GetTo(tos[i]);
                to = translator.CanTranslateTo(to);
                if (to == null)
                    throw new Exception("Can't translate to \"" + tos[i] + "\"");
                tos[i] = to;
            }
            var all = await texts.ConvertAsync(text =>
            {
                if (text.FastStartsWith(TranslationTools.NoTranslatePrefix))
                    return InternalValidated(text.Substring(TranslationTools.NoTranslatePrefixLength), tos, from, context, effort, retention, contentType);
                if (text.AnyLetter())
                    return InternalValidated(text, tos, from, context, effort, retention, contentType);
                return Task.FromResult(ArrayExt.Create(count, text));
            }).ConfigureAwait(false);
            String[] res = GC.AllocateUninitializedArray<string>(count * c);
            for (int i = 0, o = 0; i < c; ++i, o += count)
                Array.Copy(all[i], 0, res, o, count);
            return res;
        }

        /// <summary>
        /// Translate some text to a new language
        /// </summary>
        /// <param name="request">Parameters</param>
        /// <returns>Translated text</returns>
        public ValueTask<string> TranslateOne(TranslateRequest request)
            => TranslateOne(request.Text, request.To, request.From, request.Context, request.Effort, request.Retention, request.ContentType, request.ServiceName, request.UserName);

        ValueTask<string> TranslateOne(string text, string to, string from, String context, TranslationEffort effort, TranslationCacheRetention retention, TranslationContentTypes contentType, String serviceName, String userName)
        {
            if (text.FastStartsWith(TranslationTools.NoTranslatePrefix))
                return ValueTask.FromResult(text.Substring(TranslationTools.NoTranslatePrefixLength));
            if (!text.AnyLetter())
                return ValueTask.FromResult(text);
            var fo = from;
            var translator = T;
            from = GetFrom(from);
            if (from != "*")
            {
                from = translator.CanTranslateFrom(from);
                if (from == null)
                    throw new Exception("Can't translate from \"" + fo + "\"");
            }
            var too = to;
            to = GetTo(to);
            Interlocked.Increment(ref TranslationCount);
            return MemCaches[(int)retention].GetOrUpdateAsync(DbTranslation.ComputeHash(text, to, from, context), hash => InternalTranslate(hash, from, to, text, context, effort, retention, contentType, serviceName, userName));
        }

        /// <inheritdoc />
        public string CanTranslateFrom(string from) => T.CanTranslateFrom(from);

        /// <inheritdoc />
        public string CanTranslateTo(string to) => T.CanTranslateTo(to);

        /// <summary>
        /// Return a list of supported source languages
        /// </summary>
        /// <returns>A list of supported source languages</returns>
        public Task<IReadOnlyList<String>> GetSupportedSourceLanguages()
            => T.GetSupportedSourceLanguages();

        /// <summary>
        /// Return a list of supported target languages
        /// </summary>
        /// <returns>A list of supported target languages</returns>
        public Task<IReadOnlyList<String>> GetSupportedTargetLanguages()
            => T.GetSupportedTargetLanguages();

        /// <summary>
        /// Returns a formatted from language if it's valid, else null
        /// </summary>
        /// <param name="from">The language to check</param>
        /// <returns>The formatted language, or null if it isn't supported</returns>
        public Task<String> CanFrom(String from)
            => Task.FromResult(T.CanTranslateFrom(from));

        /// <summary>
        /// Returns a formatted to language if it's valid, else null
        /// </summary>
        /// <param name="to">The language to check</param>
        /// <returns>The formatted language, or null if it isn't supported</returns>
        public Task<String> CanTo(String to)
            => Task.FromResult(T.CanTranslateTo(to));

        #endregion//ITranslator


        long TranslationCount;
        long DbCacheCount;
        long CacheMissCount;

        readonly ExceptionTracker TranslateFails = new ExceptionTracker();
        readonly ExceptionTracker UpdateFails = new ExceptionTracker();

        readonly bool RebuildInputs = true;


        static readonly IReadOnlySet<String> RetryOn = ReadOnlyData.Set(
            [
                AiStopTexts.MaxTokens,
            ]);



        readonly long MaxRandom;
        readonly long MaxRandomMask;

        long GetRandomTicks()
        {
            //  RandomizeExpiration = 0 disables the randomization (GetInt64Max throws for a max of 0)
            if (MaxRandom <= 0)
                return 0;
            using var s = SecureRng.Get();
            return s.GetInt64Max(MaxRandom, MaxRandomMask);
        }

        async Task<String> InternalTranslate(String hash, String from, String to, String text, String context, TranslationEffort effort, TranslationCacheRetention retention, TranslationContentTypes contentType, String serviceName = null, String userName = null)
        {
            if (text.FastStartsWith(TranslationTools.NoTranslatePrefix))
                return text.Substring(TranslationTools.NoTranslatePrefixLength);
            serviceName = (serviceName ?? EnvInfo.AppName).LimitLength(Auth.AuhorizationLimits.MaxUserNameLength, "");
            //  The same translation isn't requested twice at once (3 retention mem caches, Translate / TranslateMultiple / TranslateOne): the
            //  second caller waits here and then reads the row the first one stored
            using var hashLock = await HashLocks.LockAsync(hash).ConfigureAwait(false);
            await using var c = await Db.OpenAsync().ConfigureAwait(false);
            var res = await c.FirstOrDefaultAsync<DbTranslation>(x => x.Hash == hash).ConfigureAwait(false);
            if (res != null)
            {
                if (DateTime.UtcNow.Ticks < res.Expiration)
                {
                    Interlocked.Increment(ref DbCacheCount);
                    var data = res.Translated;
                    if (RebuildInputs)
                        await c.UpsertAsync(new DbInput
                        {
                            Hash = hash,
                            From = from,
                            To = to,
                            Text = text.LimitLength(DbInput.MaxTextLen, ""),
                            Context = context.LimitLength(DbInput.MaxContextLen, ""),
                            Translated = data.LimitLength(DbInput.MaxTranslatedLen, ""),
                            Time = res.Time,
                            Expiration = res.Expiration,
                            ContentType = (Byte)contentType,
                            Service = serviceName,
                            User = userName.LimitLength(Auth.AuhorizationLimits.MaxUserNameLength, ""),
                        }).ConfigureAwait(false);
                    return data;
                }
            }
            else
            {
                res = new DbTranslation
                {
                    Hash = hash,
                };
            }
            String translated;
            try
            {
                var r = RetryOn;
                for (int i = 0; ; ++i)
                {
                    translated = await T.RequestOne(from, to, text, context, effort, retention, contentType).ConfigureAwait(false);
                    if (!r.Contains(translated))
                        break;
                    if (i >= 10)
                        throw new Exception("Got error " + translated.ToQuoted() + " more than " + i + " times!");
                    await Task.Delay(10 + (i * i * 20)).ConfigureAwait(false);
                }
            }
            catch (Exception tex)
            {
                TranslateFails.OnException(tex);
                throw;
            }
            Interlocked.Increment(ref CacheMissCount);
            var now = DateTime.UtcNow;
            var time = now.Ticks;
            res.Translated = translated;
            res.Time = time;
            var exp = now.AddTicks(DbCacheDurations[(int)retention] + GetRandomTicks()).Ticks;
            res.Expiration = exp;
            try
            {
                await c.UpsertAsync(res).ConfigureAwait(false);
                await c.UpsertAsync(new DbInput
                {
                    Hash = hash,
                    From = from,
                    To = to,
                    Text = text.LimitLength(DbInput.MaxTextLen, ""),
                    Context = context.LimitLength(DbInput.MaxContextLen, ""),
                    Translated = translated.LimitLength(DbInput.MaxTranslatedLen, ""),
                    Time = time,
                    Expiration = exp,
                    ContentType = (Byte)contentType,
                    Service = serviceName,
                    User = userName.LimitLength(Auth.AuhorizationLimits.MaxUserNameLength, ""),
                }).ConfigureAwait(false);
            }
            catch (Exception uex)
            {
                UpdateFails.OnException(uex);
            }
            return translated;
        }

        static readonly String StatName = nameof(TranslatorDbCacheService);

        /// <inheritdoc />
        public PerfMonitor PerfMon { get; private set; } = new PerfMonitor(StatName);

        /// <inheritdoc />
        public IEnumerable<Stats> GetStats()
        {
            var count = Interlocked.Read(ref TranslationCount);
            var db = Interlocked.Read(ref DbCacheCount);
            var miss = Interlocked.Read(ref CacheMissCount);
            var mem = count - db - miss;
            yield return new Stats(StatName, "MemSize", Interlocked.Read(ref MemCacheSize), "Approximate number of entries in the memory cache");
            yield return new Stats(StatName, "Count", count, "Total number of translations requested");
            if (count <= 0)
                count = 1;
            yield return new Stats(StatName, "MemCache", (double)(((Decimal)mem) * 100M / (Decimal)count), "The ratio of memory cache hits as a percentage", Data.TableDataNumberAttribute.Percentage);
            yield return new Stats(StatName, "DbCache", (double)(((Decimal)db) * 100M / (Decimal)count), "The ratio of database cache hits as a percentage", Data.TableDataNumberAttribute.Percentage);
            yield return new Stats(StatName, "Miss", (double)(((Decimal)miss) * 100M / (Decimal)count), "The ratio of cache misses as a percentage", Data.TableDataNumberAttribute.Percentage);
            foreach (var x in UpdateFails.GetStats(StatName, "Update."))
                yield return x;
            foreach (var x in TranslateFails.GetStats(StatName, "Translate."))
                yield return x;
        }

        /// <summary>
        /// Display all translations in the database
        /// </summary>
        /// <param name="r">Table request parameters</param>
        /// <returns>A table with the translation inputs stored in the database</returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        [WebMenuTable(null, "Data/Translator/{0}", "Cached translations", "Translations stored in the database cache", null, 3)]
        public async Task<TableData> TranslationsTable(TableDataRequest r)
        {
            //  MIGRATION: the computed IsManual column is served by DbTableData (ServeComputed). The text cells are not cut, Text / Translated take every filter
            //  ([DbAllowFilter]: Contains, EndsWith, NotEqual, NoneOf like before), the other columns seek only. Still new: a 10 s timeout, the EXPLAIN guard and the cap on
            //  the skip (MaxSkip), refused requests throw DbTableDataRefusedException (old GetAsTableData: none of these, bad filters were ignored)
            return await DbTableData.GetAsync(Db.Table<DbInput>(), r, o =>
            {
                o.Legacy();              // MIGRATION: the old DbData limits (DbTableDataOptions.Legacy)
                o.RefreshRate = 30000;
                o.MaxAllowedRows = 100000;
            }).ConfigureAwait(false);
        }


        /// <summary>
        /// Get the details of a translation
        /// </summary>
        /// <param name="key">The hash key of the specific translation</param>
        /// <returns>The translation details, or null if it isn't found</returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        public async Task<Translation> GetTranslation(String key)
        {
            DbInput inp;
            DbTranslation tr;
            await using (var db = await Db.OpenAsync().ConfigureAwait(false))
            {
                inp = await db.FirstOrDefaultAsync<DbInput>(x => x.Hash == key).ConfigureAwait(false);
                if (inp == null)
                    return null;
                tr = await db.FirstOrDefaultAsync<DbTranslation>(x => x.Hash == key).ConfigureAwait(false);
                if (tr == null)
                    return null;
            }
            var t = inp.Service?.Split("\n");

            return new Translation
            {
                Context = inp.Context,
                From = inp.From,
                FromName = IsoLanguage.TryGetName(inp.From)?.Name,
                Text = inp.Text,
                Time = new DateTime(inp.Time, DateTimeKind.Utc),
                To = inp.To,
                ToName = IsoLanguage.TryGetName(inp.To)?.Name,
                Translated = tr.Translated,
                ContentType = (TranslationContentTypes)inp.ContentType,
                ServiceName = inp.Service,
                UserName = inp.User,
                IsManual = inp.Expiration == DbInput.Max,
            };
        }



        /// <summary>
        /// Set a specific translation
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <param name="context">The current request (handled internally)</param>
        /// <returns>True when the translation was updated (never false: a translation that is not found is a 409 with the reason)</returns>
        /// <exception cref="HttpResponseException">409 with the reason: the translation was not found (it may have been deleted or expired)</exception>
        /// <exception cref="Exception">If the new text is empty, or the stored translation no longer matches the original translation</exception>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        [WebApiAudit("Translation")]
        public async Task<bool> SetTranslation(SetTranslationRequest r, HttpServerRequest context)
        {
            var key = r.Key;
            var text = r.NewTranslation?.Trim();
            if (String.IsNullOrEmpty(text))
                throw new Exception("Text may not be empty!");
            //  Concurrent edits of one translation: one at a time (the lock in this process, the locking read across processes); the next
            //  one sees the changed translation and fails with "The translation have changed" (was: a snapshot conflict on MariaDB, last
            //  writer wins on MySql)
            using var hashLock = await HashLocks.LockAsync(key ?? "").ConfigureAwait(false);
            await using var db = await Db.OpenAsync().ConfigureAwait(false);
            await using var dbt = await db.BeginAsync(DbTxMode.Default).ConfigureAwait(false);
            var inp = await db.FirstOrDefaultAsync<DbInput>(q =>
            {
                q.Where(x => x.Hash == key);
                q.Lock();
            }).ConfigureAwait(false);
            if (inp == null)
                throw HttpResponseException.Gone("Can't set the translation " + (key ?? "").ToQuoted() + ": it was not found (it may have been deleted or expired), refresh the table");
            var tr = await db.FirstOrDefaultAsync<DbTranslation>(x => x.Hash == key).ConfigureAwait(false);
            if (tr == null)
                throw HttpResponseException.Gone("Can't set the translation " + (key ?? "").ToQuoted() + ": its translated text was not found (it may have been deleted or expired), refresh the table");
            if (!r.OriginalTranslation.FastEquals(inp.Translated))
                throw new Exception("The translation have changed, validate that your new translation should be used!");
            inp.Translated = text;
            tr.Translated = text;
            var now = DateTime.UtcNow.Ticks;
            inp.Time = now;
            tr.Time = now;
            inp.Expiration = DbInput.Max;
            inp.User = context.Session.Auth?.Username ?? inp.User;
            tr.Expiration = DbInput.Max;
            await db.UpsertAsync(inp).ConfigureAwait(false);
            await db.UpsertAsync(tr).ConfigureAwait(false);
            await dbt.CommitAsync().ConfigureAwait(false);
            foreach (var x in MemCaches)
                x.Remove(key);
            context.Server.InvalidateCache(x =>
                x.FastStartsWith("Api/translator/"));
            return true;
        }


        /// <summary>
        /// Remove a specific translation
        /// </summary>
        /// <param name="key">The hash key of the translation to remove</param>
        /// <param name="context">The current request (handled internally)</param>
        /// <returns>Always true (also if the translation didn't exist)</returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        [WebApiAudit("Translation")]
        public async Task<bool> DeleteTranslation(String key, HttpServerRequest context)
        {
            await using var db = await Db.OpenAsync().ConfigureAwait(false);
            //  MIGRATION: isolation: was BeginTransactionAsync() = REPEATABLE READ (server default), DbTxMode.Snapshot keeps REPEATABLE READ
            await using var dbt = await db.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false);
            await db.DeleteAsync<DbInput>(x => x.Hash == key).ConfigureAwait(false);
            await db.DeleteAsync<DbTranslation>(x => x.Hash == key).ConfigureAwait(false);
            await dbt.CommitAsync().ConfigureAwait(false);
            foreach (var x in MemCaches)
                x.Remove(key);
            context.Server.InvalidateCache(x =>
                x.FastStartsWith("Api/translator/"));
            return true;
        }


    }




}
