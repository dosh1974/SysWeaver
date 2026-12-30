using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver
{

    /// <summary>
    /// Message handler that appends messages to a text (UTF-8) log file.
    /// When the file grows above the max size, the oldest lines are removed so that the file is about 75% of the max size.
    /// </summary>
    /// <remarks>
    /// The file is opened, appended and closed for every message (no handle is kept open), so other processes may read the log while it's written,
    /// and if the file is deleted (or moved) by someone else, the next message creates a new file.
    /// The size is tracked in memory (the file is only checked when the estimate exceeds the max, on the first write and every 256 writes).
    /// Write failures are not thrown, they are recorded and exposed through <see cref="GetStats"/>.
    /// Since file I/O can be slow, prefer <see cref="MessageHandler.Modes.Async"/> or <see cref="MessageHandler.Modes.ForceSync"/>
    /// (<see cref="MessageHandler.Modes.NativeSync"/> writes on the thread that adds the message).
    /// </remarks>
    public sealed class FileLogMessageHandler : TextMessageHandler, IHaveStats, IPerfMonitored
    {
        /// <summary>
        /// Create a file log handler, a "== File log started .. ==" line is appended to the file.
        /// </summary>
        /// <param name="filename">The log file name (the folder must exist).</param>
        /// <param name="style">The amount of detail to include in the text.</param>
        /// <param name="mode">How messages are delivered, see <see cref="MessageHandler.Modes"/>.</param>
        /// <param name="maxSize">The approximate max size of the log file in bytes (default 2 MiB, minimum 1 KiB).</param>
        public FileLogMessageHandler(String filename, Message.TextStyles style, Modes mode, long maxSize = 2 << 20) : base(style, mode)
        {
            Filename = filename;
            DownloadName = Path.GetFileName(filename);
            MaxSize = Math.Max(1 << 10, maxSize);
            WriteText("== File log started " + DateTime.UtcNow.ToLocalTime().ToString("yy-MM-dd HH:mm:ss") + " ==\n").RunAsync();
        }

        /// <summary>
        /// The file name (without folder) of the log file, suitable as a download name.
        /// </summary>
        public readonly String DownloadName;
        /// <summary>
        /// The file name of the log file, as supplied to the constructor.
        /// </summary>
        public readonly String Filename;
        readonly long MaxSize;

        /// <summary>
        /// The quoted file name, mode and text style.
        /// </summary>
        /// <returns>A short text for debugging.</returns>
        public override string ToString()
        {
            return String.Concat(Filename.ToQuoted(), " ", Mode, " ", Style);
        }

        volatile bool IsTruncating;





        /// <summary>
        /// Appends the text to the log file (when the file exceeds the maximum size, the oldest lines are removed so that about 75% of the maximum size remains).
        /// </summary>
        /// <param name="text">The formatted message text.</param>
        /// <returns>A task that completes when the text is written.</returns>
        protected override async Task WriteText(string text)
        {
            var fn = Filename;
            var l = MaxSize;
            for (; ; )
            {
                try
                {
                    //  If we're updating, wait until we're not (uncommon)
                    while (IsTruncating)
                        await Task.Delay(1).ConfigureAwait(false);
                    //  Write the file, this can fail in rare cases due to an update being in process
                    //  Not async: a short append completes at once, and the async version (overlapped I/O) is 40% slower and allocates 6 times more
                    File.AppendAllText(fn, text);
                    Interlocked.Add(ref WrittenChars, text.Length);
                    //  The size is tracked in memory, the file is only checked when the estimate exceeds the max, on the first write and every 256 writes
                    //  (the file may have been deleted, truncated or appended to by someone else)
                    var est = Interlocked.Add(ref EstimatedSize, Encoding.UTF8.GetByteCount(text));
                    if ((est <= l) && ((Interlocked.Increment(ref WritesSinceCheck) & 255) != 0))
                        return;
                    var size = new FileInfo(fn).Length;
                    Interlocked.Exchange(ref EstimatedSize, size);
                    if (size <= l)
                        return;
                    //  We need to truncate, get exclusive
                    lock (Exceptions)
                    {
                        // Check again to make sure that some other thread haven't trunctaed already
                        if (new FileInfo(fn).Length <= l)
                            return;
                        // Tell others that we're updating
                        IsTruncating = true;
                        using (PerfMon.Track("Truncate"))
                        {
                            try
                            {
                                using (var fs = new FileStream(fn, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                                {
                                    //  Make the new size approx 75% of max
                                    long s = fs.Length - ((l * 3) >> 2);
                                    if (s < 0)
                                        s = 0;
                                //  Buffer size 16kb max
                                    var bs = (int)Math.Min(s, 16 << 10);
                                    var searchSize = Math.Min(bs, 1 << 10);
                                    var buf = GC.AllocateUninitializedArray<Byte>(bs);
                                    int found = 0;
                                    long dest = 0;
                                    for (; ; )
                                    {
                                        //  Read 1kb at the target position
                                        fs.Position = s;
                                        var bl = fs.Read(buf, 0, searchSize);
                                        //  EOF reached without finding the start of a new line, truncate everything (dest = 0)
                                        if (bl <= 0)
                                            break;
                                        //  Find a new line
                                        for (int i = 0; i < bl; ++i)
                                        {
                                            var b = buf[i];
                                            bool ok = false;
                                            //  First find a new line (10), then find the next "valid" char (not 10 or 13)
                                            if (found == 0)
                                                ok = b == 10;
                                            else
                                                ok = (b != 10) && (b != 13);
                                            if (ok)
                                            {
                                                ++found;
                                                if (found == 2)
                                                {
                                                    //  First char in a new line is found
                                                    s += i;
                                                    break;
                                                }
                                            }
                                        }
                                        //  If we've found the start of a new line
                                        if (found == 2)
                                        {
                                            //  Copy from [S, L - S] to [0, L - S]
                                            var copySize = fs.Length - s;
                                            while (copySize > 0)
                                            {
                                                var copy = copySize;
                                                if (copy > bs)
                                                    copy = bs;
                                                copySize -= copy;
                                                fs.Position = s;
                                                fs.ReadExactly(buf, 0, (int)copy);
                                                fs.Position = dest;
                                                fs.Write(buf, 0, (int)copy);
                                                s += copy;
                                                dest += copy;
                                            }
                                            break;
                                        }
                                        // Need to search more
                                        s += bl;
                                    }
                                    //  Truncate the file
                                    fs.SetLength(dest);
                                    Interlocked.Exchange(ref EstimatedSize, dest);
                                }
                            }
                            catch (Exception ex)
                            {
                                Exceptions.OnException(ex);
                            }
                            finally
                            {
                                //  Truncation completed, continue
                                IsTruncating = false;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (IsTruncating)
                        continue;
                    Exceptions.OnException(ex);
                }
                break;
            }
        }


        long WrittenChars;

        /// <summary>
        /// The estimated size of the log file in bytes, starts above any max so that the first write reads the real size
        /// </summary>
        long EstimatedSize = long.MaxValue >> 1;

        /// <summary>
        /// Writes since the size was read from the file (only the low 8 bits are used)
        /// </summary>
        int WritesSinceCheck;

        readonly ExceptionTracker Exceptions = new ExceptionTracker();

        const String System = "FileLog";

        /// <summary>
        /// Performance monitor, tracks the time spent truncating the log file.
        /// </summary>
        public PerfMonitor PerfMon { get; private set; } = new PerfMonitor(System);

        /// <summary>
        /// Get statistics: the number of chars written and any exceptions that occurred while writing or truncating.
        /// </summary>
        /// <returns>The statistics.</returns>
        public IEnumerable<Stats> GetStats()
        {
            yield return new Stats(System, "Written chars", Interlocked.Read(ref WrittenChars), "The total number of chars written to the log file (not bytes since UTF8 is used)");
            foreach (var x in Exceptions.GetStats(System, "Log."))
                yield return x;
        }

    }

}
