using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.MicroService
{
    public partial class ServiceManager
    {
        #region Validators, beautifiers and format converters

        /// <summary>
        /// The time a validation or a beautification may take when no time limit is given
        /// </summary>
        public static readonly TimeSpan DefaultTextFormatTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The validators of each extension (copy on write arrays, in the order they were added)
        /// </summary>
        readonly ConcurrentDictionary<String, IValidator[]> ValidatorsByExt = new(StringComparer.Ordinal);

        /// <summary>
        /// The beautifiers of each extension (copy on write arrays, the first one is used)
        /// </summary>
        readonly ConcurrentDictionary<String, IBeautifier[]> BeautifiersByExt = new(StringComparer.Ordinal);

        /// <summary>
        /// The format converters of each pair of extensions ("from>to", copy on write arrays, the first one is used)
        /// </summary>
        readonly ConcurrentDictionary<String, IFormatConverter[]> ConvertersByPair = new(StringComparer.Ordinal);

        readonly Object TextFormatLock = new Object();

        /// <summary>
        /// The key of an extension: lower case, without a leading dot
        /// </summary>
        static String ExtKey(String extension)
            => String.IsNullOrWhiteSpace(extension) ? null : extension.Trim().FastTrimStartToLower('.');

        static bool AddTo<T>(ConcurrentDictionary<String, T[]> d, String ext, T item) where T : class
        {
            var key = ExtKey(ext);
            if (key == null)
                return false;
            var have = d.TryGetValue(key, out var a) ? a : [];
            if (Array.IndexOf(have, item) >= 0)
                return false;
            d[key] = [.. have, item];
            return true;
        }

        static bool RemoveFrom<T>(ConcurrentDictionary<String, T[]> d, String ext, T item) where T : class
        {
            var key = ExtKey(ext);
            if ((key == null) || !d.TryGetValue(key, out var have) || (Array.IndexOf(have, item) < 0))
                return false;
            var left = have.Where(x => !ReferenceEquals(x, item)).ToArray();
            if (left.Length > 0)
                d[key] = left;
            else
                d.TryRemove(key, out _);
            return true;
        }

        /// <summary>
        /// Add a validator for its extensions (services that implement <see cref="IHaveValidators"/> are added when they are registered)
        /// </summary>
        /// <param name="validator">The validator</param>
        /// <returns>True if it was added for at least one extension</returns>
        public bool AddValidator(IValidator validator)
        {
            if (validator?.Extensions == null)
                return false;
            bool added = false;
            lock (TextFormatLock)
                foreach (var x in validator.Extensions)
                    added |= AddTo(ValidatorsByExt, x, validator);
            return added;
        }

        /// <summary>
        /// Remove a validator from all of its extensions
        /// </summary>
        /// <param name="validator">The validator</param>
        /// <returns>True if it was removed from at least one extension</returns>
        public bool RemoveValidator(IValidator validator)
        {
            if (validator?.Extensions == null)
                return false;
            bool removed = false;
            lock (TextFormatLock)
                foreach (var x in validator.Extensions)
                    removed |= RemoveFrom(ValidatorsByExt, x, validator);
            return removed;
        }

        /// <summary>
        /// Add a beautifier for its extensions (services that implement <see cref="IHaveBeautifiers"/> are added when they are registered)
        /// </summary>
        /// <param name="beautifier">The beautifier</param>
        /// <returns>True if it was added for at least one extension</returns>
        public bool AddBeautifier(IBeautifier beautifier)
        {
            if (beautifier?.Extensions == null)
                return false;
            bool added = false;
            lock (TextFormatLock)
                foreach (var x in beautifier.Extensions)
                    added |= AddTo(BeautifiersByExt, x, beautifier);
            return added;
        }

        /// <summary>
        /// Remove a beautifier from all of its extensions
        /// </summary>
        /// <param name="beautifier">The beautifier</param>
        /// <returns>True if it was removed from at least one extension</returns>
        public bool RemoveBeautifier(IBeautifier beautifier)
        {
            if (beautifier?.Extensions == null)
                return false;
            bool removed = false;
            lock (TextFormatLock)
                foreach (var x in beautifier.Extensions)
                    removed |= RemoveFrom(BeautifiersByExt, x, beautifier);
            return removed;
        }

        /// <summary>
        /// The key of a pair of extensions of a converter ("svg>png")
        /// </summary>
        static String PairKey(String from, String to)
        {
            var f = ExtKey(from);
            var t = ExtKey(to);
            return (f == null) || (t == null) ? null : String.Concat(f, ">", t);
        }

        /// <summary>
        /// Add a format converter for its pairs of extensions (a registered instance that is a converter, or that implements
        /// <see cref="IHaveFormatConverters"/>, is added when it's registered)
        /// </summary>
        /// <param name="converter">The converter</param>
        /// <returns>True if it was added for at least one pair</returns>
        public bool AddFormatConverter(IFormatConverter converter)
        {
            if ((converter?.From == null) || (converter.To == null))
                return false;
            bool added = false;
            lock (TextFormatLock)
                foreach (var f in converter.From)
                    foreach (var t in converter.To)
                        added |= AddTo(ConvertersByPair, PairKey(f, t), converter);
            return added;
        }

        /// <summary>
        /// Remove a format converter from all of its pairs of extensions
        /// </summary>
        /// <param name="converter">The converter</param>
        /// <returns>True if it was removed from at least one pair</returns>
        public bool RemoveFormatConverter(IFormatConverter converter)
        {
            if ((converter?.From == null) || (converter.To == null))
                return false;
            bool removed = false;
            lock (TextFormatLock)
                foreach (var f in converter.From)
                    foreach (var t in converter.To)
                        removed |= RemoveFrom(ConvertersByPair, PairKey(f, t), converter);
            return removed;
        }

        /// <summary>
        /// Get the format converter of a pair of file extensions (the first one registered)
        /// </summary>
        /// <param name="from">The extension of the source, with or without the dot, case is ignored (ex: "svg")</param>
        /// <param name="to">The extension to convert to, with or without the dot, case is ignored (ex: "png")</param>
        /// <returns>The converter, null if there is none</returns>
        public IFormatConverter GetFormatConverter(String from, String to)
        {
            var key = PairKey(from, to);
            return (key != null) && ConvertersByPair.TryGetValue(key, out var a) && (a.Length > 0) ? a[0] : null;
        }

        /// <summary>
        /// The conversions that the registered format converters can do, as "from>to" (ex: "svg>png"), sorted
        /// </summary>
        /// <returns>The pairs of extensions</returns>
        public IReadOnlyList<String> GetFormatConversions()
            => ConvertersByPair.Where(x => x.Value.Length > 0).Select(x => x.Key).Order(StringComparer.Ordinal).ToArray();

        /// <summary>
        /// Convert a file with the format converter of its pair of extensions (on a thread pool thread, with a time limit)
        /// </summary>
        /// <param name="data">The file's data (a text file in UTF-8)</param>
        /// <param name="from">The extension of the data, with or without the dot, case is ignored (ex: "svg")</param>
        /// <param name="to">The extension to convert to, with or without the dot, case is ignored (ex: "png")</param>
        /// <param name="options">The converter's options (an object of its options type, or the same as json), null for the defaults</param>
        /// <param name="timeout">The time the conversion may take, null for <see cref="DefaultTextFormatTimeout"/></param>
        /// <param name="cancel">Stop when cancelled</param>
        /// <returns>The converted data, null if there is no converter for the pair</returns>
        /// <exception cref="Exception">The converter failed (ex: the data isn't valid) or ran out of time</exception>
        public async Task<ReadOnlyMemory<Byte>?> Convert(ReadOnlyMemory<Byte> data, String from, String to, Object options = null, TimeSpan? timeout = null, CancellationToken cancel = default)
        {
            var c = GetFormatConverter(from, to);
            if (c == null)
                return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(timeout ?? DefaultTextFormatTimeout);
            var token = cts.Token;
            var f = ExtKey(from);
            var t = ExtKey(to);
            return await Task.Run(async () => await c.Convert(data, f, t, options, token).ConfigureAwait(false), token).WaitAsync(token).ConfigureAwait(false);
        }

        /// <summary>
        /// Get the validators of a file extension
        /// </summary>
        /// <param name="extension">The extension, with or without the dot, case is ignored</param>
        /// <returns>The validators (empty if none)</returns>
        public IReadOnlyList<IValidator> GetValidators(String extension)
        {
            var key = ExtKey(extension);
            return (key != null) && ValidatorsByExt.TryGetValue(key, out var a) ? a : [];
        }

        /// <summary>
        /// Get the beautifier of a file extension
        /// </summary>
        /// <param name="extension">The extension, with or without the dot, case is ignored</param>
        /// <returns>The beautifier, null if there is none</returns>
        public IBeautifier GetBeautifier(String extension)
        {
            var key = ExtKey(extension);
            return (key != null) && BeautifiersByExt.TryGetValue(key, out var a) && (a.Length > 0) ? a[0] : null;
        }

        /// <summary>
        /// Check a text with all validators of its file extension (concurrently), a validator that fails or runs out of time is reported as a warning
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="extension">The file extension of the text, with or without the dot, case is ignored</param>
        /// <param name="timeout">The time the validators may take, null for <see cref="DefaultTextFormatTimeout"/></param>
        /// <param name="cancel">Stop when cancelled</param>
        /// <returns>The problems of all validators (errors first, then by line), null if there is no validator for the extension</returns>
        public Task<IReadOnlyList<ValidationProblem>> Validate(String text, String extension, TimeSpan? timeout = null, CancellationToken cancel = default)
            => RunValidators(GetValidators(ExtKey(extension)), text, extension, timeout, cancel);

        /// <summary>
        /// Validate a text with some validators (ex: the validators of the service manager and of an AI chat): they run at the same time and their
        /// problems are merged, a validator that fails or runs out of time adds a warning
        /// </summary>
        /// <param name="validators">The validators</param>
        /// <param name="text">The text</param>
        /// <param name="extension">The file extension of the text, with or without the dot, case is ignored</param>
        /// <param name="timeout">The time the validators may take, null for <see cref="DefaultTextFormatTimeout"/></param>
        /// <param name="cancel">Stop when cancelled</param>
        /// <returns>The problems of all validators (errors first, then by line), null if there are no validators</returns>
        public static async Task<IReadOnlyList<ValidationProblem>> RunValidators(IReadOnlyList<IValidator> validators, String text, String extension, TimeSpan? timeout = null, CancellationToken cancel = default)
        {
            var vs = validators?.Where(x => x != null).ToArray() ?? [];
            if (vs.Length <= 0)
                return null;
            var key = ExtKey(extension);
            text ??= "";
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(timeout ?? DefaultTextFormatTimeout);
            var token = cts.Token;
            var tasks = vs.Select(v => Task.Run<IReadOnlyList<ValidationProblem>>(async () =>
            {
                var name = v.Name ?? v.GetType().Name;
                try
                {
                    var r = await v.Validate(text, key, token).ConfigureAwait(false);
                    if (r == null)
                        return [];
                    foreach (var p in r)
                        p.Source ??= name;
                    return r;
                }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                {
                    return [ValidationProblem.Warning(name, "The " + name + " validator ran out of time, the text wasn't fully checked")];
                }
                catch (Exception ex) when (!cancel.IsCancellationRequested)
                {
                    return [ValidationProblem.Warning(name, "The " + name + " validator failed: " + ex.Message)];
                }
            }, token)).ToArray();
            var all = await Task.WhenAll(tasks).ConfigureAwait(false);
            return all.SelectMany(x => x).OrderBy(x => x.Severity).ThenBy(x => x.Line).ThenBy(x => x.Column).ToArray();
        }

        /// <summary>
        /// Format a text with the beautifier of its file extension
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="extension">The file extension of the text, with or without the dot, case is ignored</param>
        /// <param name="timeout">The time the beautifier may take, null for <see cref="DefaultTextFormatTimeout"/></param>
        /// <param name="cancel">Stop when cancelled</param>
        /// <returns>The formatted text, null if there is no beautifier for the extension</returns>
        /// <exception cref="Exception">The beautifier failed (ex: the text isn't valid) or ran out of time</exception>
        public async Task<String> Beautify(String text, String extension, TimeSpan? timeout = null, CancellationToken cancel = default)
        {
            var key = ExtKey(extension);
            var b = GetBeautifier(key);
            if (b == null)
                return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(timeout ?? DefaultTextFormatTimeout);
            var token = cts.Token;
            return await Task.Run(async () => await b.Beautify(text ?? "", key, token).ConfigureAwait(false), token).ConfigureAwait(false);
        }

        /// <summary>
        /// Add the validators, beautifiers and format converters of an instance that is registered (it may be one itself)
        /// </summary>
        void AddTextFormats(Object instance)
        {
            if (instance is IValidator v)
                AddValidator(v);
            if (instance is IBeautifier b)
                AddBeautifier(b);
            if (instance is IFormatConverter c)
                AddFormatConverter(c);
            if (instance is IHaveFormatConverters hc)
                foreach (var x in hc.FormatConverters ?? [])
                    AddFormatConverter(x);
            if (instance is IHaveValidators hv)
                foreach (var x in hv.Validators ?? [])
                    AddValidator(x);
            if (instance is IHaveBeautifiers hb)
                foreach (var x in hb.Beautifiers ?? [])
                    AddBeautifier(x);
        }

        /// <summary>
        /// Remove the validators, beautifiers and format converters of an instance that is unregistered
        /// </summary>
        void RemoveTextFormats(Object instance)
        {
            if (instance is IValidator v)
                RemoveValidator(v);
            if (instance is IBeautifier b)
                RemoveBeautifier(b);
            if (instance is IFormatConverter c)
                RemoveFormatConverter(c);
            if (instance is IHaveFormatConverters hc)
                foreach (var x in hc.FormatConverters ?? [])
                    RemoveFormatConverter(x);
            if (instance is IHaveValidators hv)
                foreach (var x in hv.Validators ?? [])
                    RemoveValidator(x);
            if (instance is IHaveBeautifiers hb)
                foreach (var x in hb.Beautifiers ?? [])
                    RemoveBeautifier(x);
        }

        #endregion//Validators, beautifiers and format converters
    }
}
