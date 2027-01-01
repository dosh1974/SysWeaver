using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// Why an AI provider didn't answer a request that can be sent again
    /// </summary>
    public enum AiLimitKinds
    {
        /// <summary>
        /// A usage limit is reached (requests, tokens or money in a minute, a day ...): it goes away by itself
        /// </summary>
        Rate,
        /// <summary>
        /// The provider is overloaded or down for a while
        /// </summary>
        Busy,
        /// <summary>
        /// There is no credit left: it goes away when the account is filled up
        /// </summary>
        Credit,
        /// <summary>
        /// The provider can't be reached
        /// </summary>
        Offline,
        /// <summary>
        /// The provider failed with the request, or didn't answer in time: another try may work, or may not
        /// </summary>
        Failed,
    }

    /// <summary>
    /// A request that an AI provider didn't answer, and that can be sent again later
    /// </summary>
    public sealed partial class AiLimit
    {
        /// <summary>
        /// Why it wasn't answered
        /// </summary>
        public AiLimitKinds Kind { get; init; }

        /// <summary>
        /// When the provider says that it can be sent again, null if it didn't say
        /// </summary>
        public TimeSpan? RetryAfter { get; init; }

        /// <summary>
        /// What the provider said
        /// </summary>
        public String Message { get; init; }

        /// <summary>
        /// Read an error answer of a provider
        /// </summary>
        /// <param name="status">The http status code</param>
        /// <param name="message">The text of the error</param>
        /// <param name="retryAfter">When the provider says that it can be sent again, null to look for it in the text</param>
        /// <returns>Null if sending the request again doesn't help</returns>
        public static AiLimit FromStatus(int status, String message, TimeSpan? retryAfter = null)
        {
            message ??= "";
            AiLimitKinds kind;
            if (status == 402 || (status is 400 or 403 or 429) && NoCredit().IsMatch(message))
                kind = AiLimitKinds.Credit;
            else if (status == 429)
            {
                //  (a model that isn't a part of the plan at all)
                if (NoQuota().IsMatch(message))
                    return null;
                kind = AiLimitKinds.Rate;
            }
            else if (status is 502 or 503 or 529)
                kind = AiLimitKinds.Busy;
            else if (status is 408 or 500 or 504)
                kind = AiLimitKinds.Failed;
            else
                return null;
            return new AiLimit { Kind = kind, Message = message, RetryAfter = retryAfter ?? FindRetryAfter(message) };
        }

        /// <summary>
        /// Read an exception that has no answer of the provider: a broken connection or a time out
        /// </summary>
        /// <param name="ex">The exception (also its inner ones are read)</param>
        /// <returns>Null if it is something else</returns>
        public static AiLimit FromConnection(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is HttpRequestException or SocketException or IOException)
                    return new AiLimit { Kind = AiLimitKinds.Offline, Message = e.Message };
                if (e is OperationCanceledException or TimeoutException)
                    return new AiLimit { Kind = AiLimitKinds.Failed, Message = "No answer in time" };
            }
            return null;
        }

        static TimeSpan? FindRetryAfter(String message)
        {
            var m = RetryIn().Match(message);
            if (!m.Success)
                return null;
            double Get(String name) => m.Groups[name] is { Success: true } g && Double.TryParse(g.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
            var seconds = Get("h") * 3600 + Get("m") * 60 + Get("s") + Get("ms") * 0.001;
            return seconds > 0 && seconds < 1e6 ? TimeSpan.FromSeconds(seconds) : null;
        }

        [GeneratedRegex(@"credit balance is too low|insufficient_quota|no credits? (left|remaining)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex NoCredit();

        [GeneratedRegex(@"\blimit: 0(?![.\d])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex NoQuota();

        [GeneratedRegex(@"(retry|try again) in (?=\d)((?<h>\d+)h)?((?<m>\d+)m(?!s))?((?<ms>[\d.]+)ms|(?<s>[\d.]+)s)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex RetryIn();
    }

    /// <summary>
    /// A provider refused a request inside an answer that had begun
    /// </summary>
    /// <param name="limit">Why</param>
    public sealed class AiLimitException(AiLimit limit) : Exception(limit.Message)
    {
        /// <summary>
        /// Why
        /// </summary>
        public AiLimit Limit { get; } = limit;
    }

    /// <summary>
    /// A wait of <see cref="AiBackoff"/>
    /// </summary>
    /// <param name="Provider">The name of the AI service</param>
    /// <param name="Limit">Why it waits</param>
    /// <param name="Delay">The time to the next try</param>
    /// <param name="Waited">How long the request has waited so far</param>
    public sealed record AiLimitWait(String Provider, AiLimit Limit, TimeSpan Delay, TimeSpan Waited)
    {
        /// <summary>
        /// The wait as a text for the user
        /// </summary>
        public override String ToString()
        {
            var why = Limit.Kind switch
            {
                AiLimitKinds.Rate => "the usage limit of the account is reached",
                AiLimitKinds.Busy => "the service is overloaded",
                AiLimitKinds.Credit => "the account has no credit left, add some to go on",
                AiLimitKinds.Offline => "the service can't be reached",
                _ => "the service failed",
            };
            return String.Concat("⏳ ", Provider, ": ", why, ". The next try is in ", Text(Delay), Waited.TotalMinutes >= 1 ? ", waited " + Text(Waited) + " so far." : ".");
        }

        static String Text(TimeSpan t)
            => t.TotalSeconds < 90 ? Math.Max(1, Math.Ceiling(t.TotalSeconds)).ToString(CultureInfo.InvariantCulture) + " s"
             : t.TotalMinutes < 90 ? Math.Round(t.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " min"
             : t.TotalHours.ToString("0.#", CultureInfo.InvariantCulture) + " h";
    }

    /// <summary>
    /// Sends the requests of an AI service, and sends one again (after a longer and longer wait) that the provider refused for now: a usage limit, an
    /// overloaded service, no credit. The requests of a model wait together: one that is refused holds the others back too.
    /// <para>A request gives up after the patience of its chat (<see cref="AiChatSessionBase.LimitPatience"/>), else of the service
    /// (<see cref="AiServiceParams.LimitPatienceSeconds"/>). Only a chat with a patience of its own (work that nobody watches) also waits for credit, for
    /// a connection and for a service that fails: someone who waits for an answer is better off with the error.</para>
    /// </summary>
    public sealed class AiBackoff
    {
        /// <summary>
        /// The first wait after a request is refused, it doubles for every try
        /// </summary>
        public static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The longest wait between two tries (a refused request costs nothing)
        /// </summary>
        public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(10);

        /// <summary>
        /// The most times that a request is sent again when the provider fails with it (<see cref="AiLimitKinds.Failed"/>): it may be the request's fault,
        /// and a try that times out can cost
        /// </summary>
        public const int MaxFailedTries = 5;

        /// <summary>
        /// Create the backoff of an AI service
        /// </summary>
        /// <param name="name">The name of the service</param>
        /// <param name="patience">How long a request may wait when its chat doesn't say</param>
        /// <param name="getLimit">Reads an exception of the provider, null when sending the request again doesn't help</param>
        /// <param name="msg">Is told about the waits</param>
        /// <param name="delay">Waits (for tests), null for the real time</param>
        /// <param name="clock">The time (for tests), null for the real time</param>
        public AiBackoff(String name, TimeSpan patience, Func<Exception, AiLimit> getLimit, IMessageHost msg = null, Func<TimeSpan, CancellationToken, Task> delay = null, Func<DateTime> clock = null)
        {
            Name = name;
            Patience = patience;
            GetLimit = getLimit;
            Msg = msg;
            Delay = delay ?? Task.Delay;
            Now = clock ?? (() => DateTime.UtcNow);
        }

        readonly String Name;
        readonly TimeSpan Patience;
        readonly Func<Exception, AiLimit> GetLimit;
        readonly IMessageHost Msg;
        readonly Func<TimeSpan, CancellationToken, Task> Delay;
        readonly Func<DateTime> Now;

        /// <summary>
        /// What the requests of a model wait for
        /// </summary>
        sealed class Pause
        {
            public DateTime Until;
            public int Tries;
            public AiLimit Limit;
        }

        readonly ConcurrentDictionary<String, Pause> Pauses = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Send a request, again and again while the provider refuses it for now
        /// </summary>
        /// <param name="model">The model</param>
        /// <param name="chatLock">Limits the number of requests at the same time (not held while waiting), null for none</param>
        /// <param name="send">Sends the request and reads the answer</param>
        /// <param name="undo">Forgets what was read of an answer that broke off, null when nothing is kept</param>
        /// <param name="onWait">Is told about every wait, and gets null when the request is sent again</param>
        /// <param name="cancel">Stops the request, and the wait</param>
        /// <param name="chatPatience">How long it may wait, null for the patience of the chat that the request is made for (<see cref="AiUsageScope"/>), else of the service</param>
        public async Task Run(String model, AsyncLock chatLock, Func<Task> send, Action undo, Action<AiLimitWait> onWait, CancellationToken cancel, TimeSpan? chatPatience = null)
        {
            var own = chatPatience ?? AiUsageScope.CurrentChat?.EffectiveLimitPatience;
            var patience = own ?? Patience;
            var pause = Pauses.GetOrAdd(model ?? "", _ => new Pause());
            DateTime? since = null;
            int failed = 0;
            for (; ; )
            {
                //  (another request of the model was refused: this one would be too)
                for (; ; )
                {
                    DateTime until;
                    AiLimit why;
                    lock (pause)
                        (until, why) = (pause.Until, pause.Limit);
                    var now = Now();
                    if (until <= now || (since == null && until - now > patience))
                        break;
                    since ??= now;
                    await Wait(why, until - now, now - since.Value).ConfigureAwait(false);
                }
                var sent = Now();
                try
                {
                    using (var _ = await (chatLock?.Lock() ?? AsyncLock.NoLock).ConfigureAwait(false))
                    {
                        sent = Now();
                        await send().ConfigureAwait(false);
                    }
                    lock (pause)
                        if (pause.Until <= sent)
                            pause.Tries = 0;
                    return;
                }
                catch (Exception ex) when (!cancel.IsCancellationRequested && GetLimit(ex) is { } limit && (own != null || limit.Kind is AiLimitKinds.Rate or AiLimitKinds.Busy))
                {
                    var now = Now();
                    since ??= now;
                    if (limit.Kind == AiLimitKinds.Failed)
                    {
                        //  (it says nothing about the other requests)
                        var wait = DelayOf(limit, failed);
                        if (++failed > MaxFailedTries || now + wait - since.Value > patience)
                            throw;
                        Tell(model, limit, wait);
                        undo?.Invoke();
                        await Wait(limit, wait, now - since.Value).ConfigureAwait(false);
                        continue;
                    }
                    var isNew = false;
                    DateTime until;
                    lock (pause)
                    {
                        //  (requests that were on their way together are refused together: that is one try)
                        if (pause.Until <= sent)
                        {
                            pause.Until = now + DelayOf(limit, pause.Tries);
                            pause.Limit = limit;
                            ++pause.Tries;
                            isNew = true;
                        }
                        until = pause.Until;
                    }
                    if (until - since.Value > patience)
                        throw;
                    if (isNew)
                        Tell(model, limit, until - now);
                    undo?.Invoke();
                }
            }

            async Task Wait(AiLimit why, TimeSpan time, TimeSpan waited)
            {
                onWait?.Invoke(new AiLimitWait(Name, why, time, waited));
                try
                {
                    await Delay(time, cancel).ConfigureAwait(false);
                }
                finally
                {
                    onWait?.Invoke(null);
                }
            }
        }

        void Tell(String model, AiLimit limit, TimeSpan wait)
            => Msg?.AddMessage(String.Create(CultureInfo.InvariantCulture, $"[{Name}] {model}: {limit.Kind}, the next try is in {wait.TotalSeconds:0} s: {limit.Message}"), MessageLevels.Warning);

        /// <summary>
        /// The time to wait before the next try
        /// </summary>
        /// <param name="limit">Why the request was refused</param>
        /// <param name="tries">The number of tries that were refused before it</param>
        public static TimeSpan DelayOf(AiLimit limit, int tries)
        {
            var seconds = FirstDelay.TotalSeconds * Math.Pow(2, Math.Clamp(tries, 0, 20));
            //  (nobody fills up an account in seconds)
            if (limit.Kind == AiLimitKinds.Credit)
                seconds = Math.Max(seconds, 120);
            //  (a second more: the provider rounds it)
            if (limit.RetryAfter is { } after)
                seconds = Math.Max(seconds, after.TotalSeconds + 1);
            return TimeSpan.FromSeconds(Math.Min(seconds, MaxDelay.TotalSeconds));
        }
    }
}
