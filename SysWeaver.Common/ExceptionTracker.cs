using System;
using System.Collections.Generic;
using System.Threading;
using SysWeaver.Data;

namespace SysWeaver
{
    /// <summary>
    /// Tracks failures: the number of exceptions, the time of the last one and the last exception
    /// </summary>
    /// <remarks>Thread safe, the count, time and exception are updated individually (not as an atomic unit)</remarks>
    public sealed class ExceptionTracker
    {
        /// <summary>
        /// Returns a summary of the failures
        /// </summary>
        /// <returns>"No fails!" or the count, time of the last fail and the last exception</returns>
        public override string ToString()
        {
            var c = Interlocked.Read(ref InternalCount);
            if (c <= 0)
                return "No fails!";
            var t = Interlocked.Read(ref InternalTime);
            var ex = InternalException;
            return String.Concat(c, c == 1 ? " fail at " : " fails at ", new DateTime(t, DateTimeKind.Utc), ", exception: ", ex);
        }

        /// <summary>
        /// Register an exception (call once per failure)
        /// </summary>
        /// <param name="ex">The exception that caused the failure, null is ignored</param>
        public void OnException(Exception ex)
        {
            if (ex == null)
                return;
            InternalException = ex;
            Interlocked.Exchange(ref InternalTime, DateTime.UtcNow.Ticks);
            Interlocked.Increment(ref InternalCount);
        }

        /// <summary>
        /// The time stamp (in ticks) when the last fail happened, use new DateTime(ticks, DateTimeKind.Utc) to get a DateTime time
        /// </summary>
        public long LastTime => Interlocked.Read(ref InternalTime);

        /// <summary>
        /// Number of times an exception have been registered
        /// </summary>
        public long Count => Interlocked.Read(ref InternalCount);

        /// <summary>
        /// The last exception registered
        /// </summary>
        public Exception LastException => InternalException;

       

        Exception InternalException;
        long InternalCount;
        long InternalTime;


        /// <summary>
        /// Get the failure statistics (count, time and last exception text), nothing is returned if no exception have been registered
        /// </summary>
        /// <param name="system">The system name to use for the statistics</param>
        /// <param name="prefix">A prefix for the statistics names (null is treated as empty)</param>
        /// <returns>The statistics</returns>
        public IEnumerable<Stats> GetStats(String system, String prefix)
        {
            var l = Interlocked.Read(ref InternalCount);
            if (l > 0)
            {
                var lastTime = Interlocked.Read(ref InternalTime);
                var lastException = InternalException;
                yield return new Stats(system, prefix + "Count", l, StatsCountDesc);
                yield return new Stats(system, prefix + "Time", new DateTime(lastTime, DateTimeKind.Utc), StatsTimeDesc);
                if (lastException is MarkdownReportException)
                    yield return new Stats(system, prefix + "Exception", lastException.ToString(), StatsExceptionDesc, ExMarkdown);
                else
                    yield return new Stats(system, prefix + "Exception", lastException.ToString(), StatsExceptionDesc, ExMessageText);
            }
        }

        /// <summary>
        /// True if a statistics value is the "Exception" of an exception tracker whose text is markdown (the last exception is a <see cref="MarkdownReportException"/>)
        /// </summary>
        /// <param name="s">The statistics value</param>
        /// <returns>True if the text is markdown</returns>
        public static bool IsMarkdown(Stats s) => (s != null) && String.Equals(s.TF, ExMarkdownTF, StringComparison.Ordinal);

        /// <summary>
        /// The description of the "Count" statistics returned by <see cref="GetStats(string, string)"/> (used to find the statistics of exception trackers, ex: a problems table)
        /// </summary>
        public const String StatsCountDesc = "Total number of exceptions registered";

        /// <summary>
        /// The description of the "Time" statistics returned by <see cref="GetStats(string, string)"/>
        /// </summary>
        public const String StatsTimeDesc = "The last time an exception was registered";

        /// <summary>
        /// The description of the "Exception" statistics returned by <see cref="GetStats(string, string)"/>
        /// </summary>
        public const String StatsExceptionDesc = "The message of the last exception";

        static readonly TableDataTextAttribute ExMessageText = new (64);

        static readonly TableDataMdAttribute ExMarkdown = new (64);

        static readonly String ExMarkdownTF = String.Join('|', typeof(String).CleanTypename(), ExMarkdown.Value);


    }

    /// <summary>
    /// A report that is tracked as a problem (with an <see cref="ExceptionTracker"/>) but isn't a failure of the code, ex: an intruder alert.
    /// The message is markdown: the first line is a short summary (used in the log, keep it readable as plain text), the rest the details.
    /// It has no call stack, <see cref="ToString"/> is the message (no type name).
    /// </summary>
    /// <remarks>Never thrown. Override <see cref="Exception.Message"/> for a text that changes (ex: counts), one instance can then be reported many times.</remarks>
    public class MarkdownReportException : Exception
    {
        /// <summary>
        /// Create a report
        /// </summary>
        /// <param name="markdown">The message (markdown, the first line a plain summary)</param>
        public MarkdownReportException(String markdown) : base(markdown)
        {
        }

        /// <summary>
        /// Create a report whose <see cref="Exception.Message"/> is overridden
        /// </summary>
        protected MarkdownReportException()
        {
        }

        /// <summary>
        /// The message (markdown)
        /// </summary>
        /// <returns>The message</returns>
        public override String ToString() => Message;

        /// <summary>
        /// Escape the markdown characters of a text (ex: an url or a user agent in a report)
        /// </summary>
        /// <param name="text">The text, null is treated as empty</param>
        /// <returns>The text with every markdown character escaped (line breaks become spaces)</returns>
        public static String Escape(String text)
        {
            if (String.IsNullOrEmpty(text))
                return "";
            var sb = new System.Text.StringBuilder(text.Length + 8);
            foreach (var c in text)
            {
                switch (c)
                {
                    case '\\':
                    case '`':
                    case '*':
                    case '_':
                    case '{':
                    case '}':
                    case '[':
                    case ']':
                    case '(':
                    case ')':
                    case '<':
                    case '>':
                    case '#':
                    case '+':
                    case '-':
                    case '!':
                    case '|':
                    case '~':
                        sb.Append('\\').Append(c);
                        break;
                    case '\r':
                    case '\n':
                    case '\t':
                        sb.Append(' ');
                        break;
                    default:
                        sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// A markdown code span of a text (ex: an url), the text is shown as is
        /// </summary>
        /// <param name="text">The text, null is treated as empty</param>
        /// <returns>The code span</returns>
        public static String Code(String text)
        {
            text = (text ?? "").Replace('\r', ' ').Replace('\n', ' ');
            if (text.Length == 0)
                return "` `";
            //  A fence longer than any run of back ticks in the text, padded when the text starts or ends with one
            int run = 0, max = 0;
            foreach (var c in text)
            {
                run = c == '`' ? run + 1 : 0;
                if (run > max)
                    max = run;
            }
            var fence = new String('`', max + 1);
            var pad = (text[0] == '`') || (text[^1] == '`') ? " " : "";
            return String.Concat(fence, pad, text, pad, fence);
        }
    }
}
