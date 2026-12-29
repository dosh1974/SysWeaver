using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SysWeaver
{
    /// <summary>
    /// Read and write files (whole file operations).
    /// </summary>
    /// <remarks>
    /// Writes are not atomic, the file is truncated first, so a failed write leaves a partial file (write to a temp file and move it if atomicity is required).
    /// Reads uses <see cref="FileReadOnlyMemory"/> (memory mapped io on Windows, read into pooled memory on other platforms).
    /// The <see cref="FileShare"/> modes ("others can read the file while it's written", "fails while another process has the file open for writing") are only enforced by Windows.
    /// On Linux (and other Unix platforms) .NET emulates them with advisory locks (flock): <see cref="FileShare.None"/> takes an exclusive lock and every other mode a shared lock,
    /// so an open only fails if another .NET handle (in any process) has the file open with <see cref="FileShare.None"/> (or if this one uses <see cref="FileShare.None"/> and the file is open by another .NET handle),
    /// ex: a write succeeds while someone else reads the file with <see cref="FileShare.Read"/>, and processes that don't use flock are never blocked.
    /// </remarks>
    public static class FileExt
    {

        /// <summary>
        /// Save all memory to a file (any existing file is overwritten), others can read the file while it's written
        /// </summary>
        /// <param name="filename">The file to write to (overwrites existing)</param>
        /// <param name="memory">The memory to save</param>
        /// <param name="ensureWriteTo">If true, the function doesn't return until the data have been physically written to disc (or at least it tries to)</param>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: the file is read only, hidden or a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred (ex: the file is open by someone else).</exception>
        public static void WriteMemory(String filename, ReadOnlyMemory<Byte> memory, bool ensureWriteTo = false)
            => WriteSpan(filename, memory.Span, ensureWriteTo);

        /// <summary>
        /// Open a file for writing (create or truncate), allowing others to read it while it's open
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static SafeFileHandle OpenWrite(String filename)
            => File.OpenHandle(filename, FileMode.Create, FileAccess.Write, FileShare.Read);

        /// <summary>
        /// Flush data to the physical disc (ignoring any errors)
        /// </summary>
        static void FlushToDisc(SafeFileHandle h)
        {
            try
            {
                RandomAccess.FlushToDisk(h);
                PlatformTools.Current.FlushToDisc(h);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Save all memory to a file (any existing file is overwritten), others can read the file while it's written
        /// </summary>
        /// <param name="memory">The memory to save</param>
        /// <param name="filename">The file to write to (overwrites existing)</param>
        /// <param name="ensureWriteTo">If true, the function doesn't return until the data have been physically written to disc (or at least it tries to)</param>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: the file is read only, hidden or a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred (ex: the file is open by someone else).</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteToFile(this ReadOnlyMemory<Byte> memory, String filename, bool ensureWriteTo = false)
            => WriteMemory(filename, memory, ensureWriteTo);

        /// <summary>
        /// Save all memory to a file (any existing file is overwritten), others can read the file while it's written
        /// </summary>
        /// <param name="filename">The file to write to (overwrites existing)</param>
        /// <param name="memory">The memory to save</param>
        /// <param name="ensureWriteTo">If true, the function doesn't return until the data have been physically written to disc (or at least it tries to)</param>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: the file is read only, hidden or a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred (ex: the file is open by someone else).</exception>
        public static async Task WriteMemoryAsync(String filename, ReadOnlyMemory<Byte> memory, bool ensureWriteTo = false)
        {
            using var h = OpenWrite(filename);
            if (memory.Length > 0)
                await RandomAccess.WriteAsync(h, memory, 0).ConfigureAwait(false);
            if (ensureWriteTo)
                FlushToDisc(h);
        }

        /// <summary>
        /// Save all memory to a file (any existing file is overwritten), others can read the file while it's written
        /// </summary>
        /// <param name="memory">The memory to save</param>
        /// <param name="filename">The file to write to (overwrites existing)</param>
        /// <param name="ensureWriteTo">If true, the function doesn't return until the data have been physically written to disc (or at least it tries to)</param>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: the file is read only, hidden or a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred (ex: the file is open by someone else).</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Task WriteToFileAsync(this ReadOnlyMemory<Byte> memory, String filename, bool ensureWriteTo = false)
            => WriteMemoryAsync(filename, memory, ensureWriteTo);

        /// <summary>
        /// Save all memory to a file (any existing file is overwritten), others can read the file while it's written
        /// </summary>
        /// <param name="memory">The memory to save</param>
        /// <param name="filename">The file to write to (overwrites existing)</param>
        /// <param name="ensureWriteTo">If true, the function doesn't return until the data have been physically written to disc (or at least it tries to)</param>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: the file is read only, hidden or a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred (ex: the file is open by someone else).</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Task WriteToFileAsync(this Memory<Byte> memory, String filename, bool ensureWriteTo = false)
            => WriteMemoryAsync(filename, memory, ensureWriteTo);

        /// <summary>
        /// Save all span to a file (any existing file is overwritten), others can read the file while it's written
        /// </summary>
        /// <param name="filename">The file to write to (overwrites existing)</param>
        /// <param name="span">The span to save</param>
        /// <param name="ensureWriteTo">If true, the function doesn't return until the data have been physically written to disc (or at least it tries to)</param>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: the file is read only, hidden or a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred (ex: the file is open by someone else).</exception>
        public static void WriteSpan(String filename, ReadOnlySpan<Byte> span, bool ensureWriteTo = false)
        {
            using var h = OpenWrite(filename);
            if (span.Length > 0)
                RandomAccess.Write(h, span, 0);
            if (ensureWriteTo)
                FlushToDisc(h);
        }

        /// <summary>
        /// Save all span to a file (any existing file is overwritten), others can read the file while it's written
        /// </summary>
        /// <param name="span">The span to save</param>
        /// <param name="filename">The file to write to (overwrites existing)</param>
        /// <param name="ensureWriteTo">If true, the function doesn't return until the data have been physically written to disc (or at least it tries to)</param>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: the file is read only, hidden or a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred (ex: the file is open by someone else).</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteToFile(this ReadOnlySpan<Byte> span, String filename, bool ensureWriteTo = false)
            => WriteSpan(filename, span, ensureWriteTo);


        /// <summary>
        /// Read byte content of a file.
        /// The file is opened with shared read only (FileShare.Read), so this fails while another process has the file open for writing (Windows only, see the remarks of <see cref="FileExt"/>).
        /// </summary>
        /// <param name="filename">Name of the file to read</param>
        /// <returns>The content of the file</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Task<Byte[]> ReadBytesAsync(String filename)
            => FileReadOnlyMemory.ReadAllBytesAsync(filename);

        /// <summary>
        /// Read byte content of a file.
        /// The file is opened with shared read only (FileShare.Read), so this fails while another process has the file open for writing (Windows only, see the remarks of <see cref="FileExt"/>).
        /// </summary>
        /// <param name="filename">Name of the file to read</param>
        /// <returns>The content of the file</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Byte[] ReadBytes(String filename)
            => FileReadOnlyMemory.ReadAllBytes(filename);

        /// <summary>
        /// Read all text from a file.
        /// The file is opened with FileShare.ReadWrite, so it can be read while someone else is writing to it.
        /// </summary>
        /// <param name="filename">Name of the file to read</param>
        /// <param name="encoding">The text encoding to use, default (null) is UTF8</param>
        /// <returns>The text content of the file (any byte order mark is removed)</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Task<String> ReadTextAsync(String filename, Encoding encoding = null)
            => new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite).ReadAllTextAsync(encoding);

        /// <summary>
        /// Read all text from a file.
        /// The file is opened with FileShare.ReadWrite, so it can be read while someone else is writing to it.
        /// </summary>
        /// <param name="filename">Name of the file to read</param>
        /// <param name="encoding">The text encoding to use, default (null) is UTF8</param>
        /// <returns>The text content of the file (any byte order mark is removed)</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static String ReadText(String filename, Encoding encoding = null)
            => new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite).ReadAllText(encoding);



        /// <summary>
        /// Read all lines of text from a file (lines are separated by "\n" or "\r\n").
        /// The file is opened with FileShare.ReadWrite, so it can be read while someone else is writing to it.
        /// </summary>
        /// <param name="filename">Name of the file to read</param>
        /// <param name="encoding">The text encoding to use, default (null) is UTF8</param>
        /// <param name="trim">True to trim whitespaces from every line</param>
        /// <param name="removeEmpty">True to remove empty lines</param>
        /// <returns>The lines of the file (an empty array for an empty file)</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Task<String[]> ReadLinesAsync(String filename, Encoding encoding = null, bool trim = false, bool removeEmpty = false)
            => new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite).ReadAllLinesAsync(encoding, false, trim, removeEmpty);

        /// <summary>
        /// Read all lines of text from a file (lines are separated by "\n" or "\r\n").
        /// The file is opened with FileShare.ReadWrite, so it can be read while someone else is writing to it.
        /// </summary>
        /// <param name="filename">Name of the file to read</param>
        /// <param name="encoding">The text encoding to use, default (null) is UTF8</param>
        /// <param name="trim">True to trim whitespaces from every line</param>
        /// <param name="removeEmpty">True to remove empty lines</param>
        /// <returns>The lines of the file (an empty array for an empty file)</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred.</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static String[] ReadLines(String filename, Encoding encoding = null, bool trim = false, bool removeEmpty = false)
            => new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite).ReadAllLines(encoding, false, trim, removeEmpty);


        /// <summary>
        /// Check if a line is blank or starts with a comment (the first non-white space char is a '#')
        /// </summary>
        /// <param name="t">The line of text, if <paramref name="trimComment"/> is true and the line isn't a comment or blank, it's set to the text before the first '#' (with trailing white spaces removed), else it's unchanged</param>
        /// <param name="trimComment">If true, support # in the middle of a line to indicate a comment until end of line</param>
        /// <returns>True if the line is a comment or is empty (or white space only)</returns>
        /// <exception cref="NullReferenceException"><paramref name="t"/> is null.</exception>
        public static bool IsCommentOrBlank(ref String t, bool trimComment)
        {
            //  Tested on a trimmed span (no allocation), t.Length throws the NullReferenceException for a null line
            var tt = t.AsSpan(0, t.Length).Trim();
            if (tt.Length <= 0)
                return true;
            var ci = tt.IndexOf('#');
            if (ci < 0)
                return false;
            if (ci <= 0)
                return true;
            if (trimComment)
                t = new String(t.AsSpan(0, t.IndexOf('#')).TrimEnd());
            return false;
        }

        /// <summary>
        /// Return the first non-empty, non-comment line of text (comments are lines that start with a '#').
        /// </summary>
        /// <param name="filename">Name of the file to read (UTF-8 encoded)</param>
        /// <param name="trimComment">If true, everything on a line after a '#' will be trimmed</param>
        /// <returns>The first line that isn't blank or a comment (white spaces are trimmed), null if no such line exists</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred.</exception>
        [SkipLocalsInit]
        public static String ReadNonCommentString(String filename, bool trimComment = false)
        {
            using var h = OpenShared(filename);
            Span<Byte> stack = stackalloc Byte[StackFileBytes];
            var n = ReadAll(h, stack, out var rented);
            try
            {
                ReadOnlySpan<Byte> data = rented != null ? rented.AsSpan(0, n) : stack.Slice(0, n);
                SkipPreamble(ref data);
                return NextNonComment(ref data, trimComment);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<Byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Files up to this size are read to a buffer on the stack (a key or credentials file is a line or two)
        /// </summary>
        const int StackFileBytes = 2048;

        /// <summary>
        /// Lines up to this number of bytes are decoded to a buffer on the stack
        /// </summary>
        const int StackLineChars = 512;

        /// <summary>
        /// Open a file for reading, others may have it open for writing (the same way as <see cref="ReadLines"/> opens it, same exceptions), without making a stream for it
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static SafeFileHandle OpenShared(String filename)
            => File.OpenHandle(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        /// <summary>
        /// Read a whole file: one read call for a file of a known size (mapping a small file into the process cost more than reading it).
        /// As when a file is mapped, what is read is the file as long as it was when the read started.
        /// </summary>
        /// <param name="h">The file</param>
        /// <param name="buffer">A buffer (on the stack) that is used if the file fits</param>
        /// <param name="rented">The buffer that the file is in if it didn't fit in <paramref name="buffer"/> (return it to the shared pool), else null</param>
        /// <returns>The number of bytes read</returns>
        /// <exception cref="IOException">An I/O error occurred, or the file is too large to be read into memory</exception>
        internal static int ReadAll(SafeFileHandle h, Span<Byte> buffer, out Byte[] rented)
        {
            rented = null;
            long len;
            try
            {
                len = RandomAccess.GetLength(h);
            }
            catch
            {
                //  Not a file with a length: read until the end
                len = 0;
            }
            if (len > Array.MaxLength)
                throw new IOException("The file is too large to be read into memory");
            var pool = ArrayPool<Byte>.Shared;
            Byte[] buf = null;
            if (len > buffer.Length)
                buf = pool.Rent((int)len);
            try
            {
                int n = 0;
                for (; ; )
                {
                    var dest = buf != null ? buf.AsSpan(n) : buffer.Slice(n);
                    if (dest.IsEmpty)
                    {
                        //  A file without a known length (it reports 0, ex: /proc files) that is larger than the buffer
                        var size = buf != null ? buf.Length : buffer.Length;
                        if (size >= Array.MaxLength)
                            throw new IOException("The file is too large to be read into memory");
                        var bigger = pool.Rent((int)Math.Min((long)size * 2, Array.MaxLength));
                        (buf != null ? buf.AsSpan(0, n) : buffer.Slice(0, n)).CopyTo(bigger);
                        if (buf != null)
                            pool.Return(buf);
                        buf = bigger;
                        dest = buf.AsSpan(n);
                    }
                    var r = RandomAccess.Read(h, dest, n);
                    if (r <= 0)
                        break;
                    n += r;
                    if (n == len)
                        break;
                }
                rented = buf;
                return n;
            }
            catch
            {
                if (buf != null)
                    pool.Return(buf);
                throw;
            }
        }

        /// <summary>
        /// Read the content of a file and the time it was last written, with one open of the file (no stream, no mapping; the time is the one of the file that is read).
        /// The file is opened with shared read only (FileShare.Read), as <see cref="ReadBytes(String)"/>: this fails while another process has the file open for writing (Windows only).
        /// </summary>
        /// <param name="filename">Name of the file to read</param>
        /// <param name="lastWriteTimeUtc">When the file was last written (UTC)</param>
        /// <returns>The content of the file</returns>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred, or the file is too large for an array.</exception>
        [SkipLocalsInit]
        internal static Byte[] ReadBytes(String filename, out DateTime lastWriteTimeUtc)
        {
            using var h = File.OpenHandle(filename, FileMode.Open, FileAccess.Read, FileShare.Read);
            lastWriteTimeUtc = File.GetLastWriteTimeUtc(h);
            long len;
            try
            {
                len = RandomAccess.GetLength(h);
            }
            catch
            {
                len = 0;
            }
            if (len > Array.MaxLength)
                throw new IOException("The file is too large to be read into an array");
            if (len <= 0)
            {
                //  An empty file, or one without a length (read to the end)
                Span<Byte> stack = stackalloc Byte[512];
                var n0 = ReadAll(h, stack, out var rented);
                try
                {
                    if (n0 <= 0)
                        return Array.Empty<Byte>();
                    return (rented != null ? rented.AsSpan(0, n0) : stack.Slice(0, n0)).ToArray();
                }
                finally
                {
                    if (rented != null)
                        ArrayPool<Byte>.Shared.Return(rented);
                }
            }
            //  Read straight into the array
            var res = GC.AllocateUninitializedArray<Byte>((int)len);
            int n = 0;
            while (n < res.Length)
            {
                var r = RandomAccess.Read(h, res.AsSpan(n), n);
                if (r <= 0)
                    break;
                n += r;
            }
            //  (made shorter while it was read)
            return n == res.Length ? res : res.AsSpan(0, n).ToArray();
        }

        /// <summary>
        /// Skip the UTF-8 byte order mark at the start of a file
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void SkipPreamble(ref ReadOnlySpan<Byte> data)
        {
            var preamble = Encoding.UTF8.Preamble;
            if (data.StartsWith(preamble))
                data = data.Slice(preamble.Length);
        }

        /// <summary>
        /// Get the next line that isn't blank or a comment from UTF-8 text.
        /// The same lines as decoding all the text, splitting it into trimmed non-empty lines and testing each with <see cref="IsCommentOrBlank"/>, but only the line that is returned is created:
        /// the text is split at the '\n' bytes (a '\n' is never a part of another char in UTF-8) and a line is only decoded if it can be the one.
        /// </summary>
        /// <param name="data">The remaining text (without a byte order mark), set to what remains after the line</param>
        /// <param name="trimComment">If true, everything on a line after a '#' is removed</param>
        /// <returns>The line (white spaces are trimmed), null if there are no more lines</returns>
        [SkipLocalsInit]
        static String NextNonComment(ref ReadOnlySpan<Byte> data, bool trimComment)
        {
            Span<Char> stack = stackalloc Char[StackLineChars];
            var encoding = Encoding.UTF8;
            while (!data.IsEmpty)
            {
                ReadOnlySpan<Byte> line;
                var i = data.IndexOf((Byte)'\n');
                if (i < 0)
                {
                    line = data;
                    data = default;
                }
                else
                {
                    line = data.Slice(0, i);
                    data = data.Slice(i + 1);
                }
                //  Skip the leading white space that is ASCII: a line of only that is blank, and a '#' after it makes the line a comment (most lines of a file with comments)
                int p = 0;
                var ll = line.Length;
                while (p < ll)
                {
                    var b = line[p];
                    if ((b != (Byte)' ') && ((b < 9) || (b > 13)))
                        break;
                    ++p;
                }
                if ((p >= ll) || (line[p] == (Byte)'#'))
                    continue;
                line = line.Slice(p);
                //  Decode the line (invalid bytes become replacement chars, the same ones as when the whole text is decoded)
                var max = encoding.GetMaxCharCount(line.Length);
                Char[] rented = null;
                var buffer = max <= StackLineChars ? stack : (rented = ArrayPool<Char>.Shared.Rent(max));
                try
                {
                    ReadOnlySpan<Char> t = buffer.Slice(0, encoding.GetChars(line, buffer)).Trim();
                    if (t.IsEmpty)
                        continue;
                    var ci = t.IndexOf('#');
                    if (ci == 0)
                        continue;
                    if ((ci > 0) && trimComment)
                        t = t.Slice(0, ci).TrimEnd();
                    return new String(t);
                }
                finally
                {
                    if (rented != null)
                        ArrayPool<Char>.Shared.Return(rented);
                }
            }
            return null;
        }

        /// <summary>
        /// All the lines that aren't blank or comments of UTF-8 text, see <see cref="NextNonComment"/>
        /// </summary>
        static String[] AllNonComment(ReadOnlySpan<Byte> data, bool trimComment)
        {
            SkipPreamble(ref data);
            var first = NextNonComment(ref data, trimComment);
            if (first == null)
                return Array.Empty<String>();
            var second = NextNonComment(ref data, trimComment);
            if (second == null)
                return [first];
            var pool = ArrayPool<String>.Shared;
            var lines = pool.Rent(16);
            int n = 2;
            try
            {
                lines[0] = first;
                lines[1] = second;
                for (; ; )
                {
                    var t = NextNonComment(ref data, trimComment);
                    if (t == null)
                        break;
                    if (n == lines.Length)
                    {
                        var bigger = pool.Rent(n * 2);
                        Array.Copy(lines, bigger, n);
                        pool.Return(lines, true);
                        lines = bigger;
                    }
                    lines[n++] = t;
                }
                return lines.AsSpan(0, n).ToArray();
            }
            finally
            {
                pool.Return(lines, true);
            }
        }

        /// <summary>
        /// Return the non-empty, non-comment lines of text (comments are lines that start with a '#').
        /// </summary>
        /// <param name="filename">Name of the file to read (UTF-8 encoded)</param>
        /// <param name="trimComment">If true, everything on a line after a '#' will be trimmed</param>
        /// <returns>All lines that aren't blank or a comment (white spaces are trimmed), an empty array if no such line exists</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred.</exception>
        [SkipLocalsInit]
        public static String[] ReadNonCommentLines(String filename, bool trimComment = false)
        {
            using var h = OpenShared(filename);
            Span<Byte> stack = stackalloc Byte[StackFileBytes];
            var n = ReadAll(h, stack, out var rented);
            try
            {
                return AllNonComment(rented != null ? rented.AsSpan(0, n) : stack.Slice(0, n), trimComment);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<Byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Return the first non-empty, non-comment line of text (comments are lines that start with a '#').
        /// </summary>
        /// <param name="filename">Name of the file to read (UTF-8 encoded)</param>
        /// <param name="trimComment">If true, everything on a line after a '#' will be trimmed</param>
        /// <returns>The first line that isn't blank or a comment (white spaces are trimmed), null if no such line exists</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred.</exception>
        public static Task<String> ReadNonCommentStringAsync(String filename, bool trimComment = false)
        {
            //  The file was never read asynchronously (it was mapped, or read with a synchronous handle): the task is complete when it's returned, as before.
            //  An error is in the task (thrown when it's awaited), as before.
            try
            {
                return Task.FromResult(ReadNonCommentString(filename, trimComment));
            }
            catch (Exception ex)
            {
                return Task.FromException<String>(ex);
            }
        }

        /// <summary>
        /// Return the non-empty, non-comment lines of text (comments are lines that start with a '#').
        /// </summary>
        /// <param name="filename">Name of the file to read (UTF-8 encoded)</param>
        /// <param name="trimComment">If true, everything on a line after a '#' will be trimmed</param>
        /// <returns>All lines that aren't blank or a comment (white spaces are trimmed), an empty array if no such line exists</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is empty or invalid.</exception>
        /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The folder of the file doesn't exist.</exception>
        /// <exception cref="UnauthorizedAccessException">Access denied (ex: it's a directory).</exception>
        /// <exception cref="IOException">An I/O error occurred.</exception>
        public static Task<String[]> ReadNonCommentLinesAsync(String filename, bool trimComment = false)
        {
            //  See ReadNonCommentStringAsync
            try
            {
                return Task.FromResult(ReadNonCommentLines(filename, trimComment));
            }
            catch (Exception ex)
            {
                return Task.FromException<String[]>(ex);
            }
        }





        /// <summary>
        /// Read byte content of a file, with retrying.
        /// The file is opened with shared read only (FileShare.Read), so a read fails (and is retried) while another process has the file open for writing.
        /// </summary>
        /// <param name="filename">Name of the file to read</param>
        /// <param name="retryCount">The max number of attempts (at least one attempt is always made)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries (on error)</param>
        /// <param name="delayInMsNoExisting">Number of milli seconds to wait between any retries when the file doesn't exist, negative (default) to not retry a missing file (return at once)</param>
        /// <returns>The content of the file, empty if the file couldn't be read (never throws).
        /// Note that an empty file also returns empty</returns>
        /// <remarks>By default a missing file returns at once, pass a non-negative <paramref name="delayInMsNoExisting"/> to wait for it (ex: a file that is replaced by delete and rename)</remarks>
        public static async Task<Memory<Byte>> TryReadBytesAsync(String filename, int retryCount = 10, int delayInMs = 100, int delayInMsNoExisting = -1)
        {
            for (; ; )
            {
                try
                {
                    if (File.Exists(filename))
                        return await ReadBytesAsync(filename).ConfigureAwait(false);
                    --retryCount;
                    if ((retryCount <= 0) || (delayInMsNoExisting < 0))
                        return null;
                    await Task.Delay(delayInMsNoExisting).ConfigureAwait(false);
                }
                catch
                {
                    --retryCount;
                    if (retryCount <= 0)
                        return null;
                    await Task.Delay(delayInMs).ConfigureAwait(false);
                }
            }

        }


        /// <summary>
        /// Read byte content of a file, with retrying.
        /// The file is opened with shared read only (FileShare.Read), so a read fails (and is retried) while another process has the file open for writing.
        /// </summary>
        /// <param name="filename">Name of the file to read</param>
        /// <param name="retryCount">The max number of attempts (at least one attempt is always made)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries (on error)</param>
        /// <param name="delayInMsNoExisting">Number of milli seconds to wait between any retries when the file doesn't exist, negative (default) to not retry a missing file (return at once)</param>
        /// <returns>The content of the file, empty if the file couldn't be read (never throws).
        /// Note that an empty file also returns empty</returns>
        /// <remarks>By default a missing file returns at once, pass a non-negative <paramref name="delayInMsNoExisting"/> to wait for it (ex: a file that is replaced by delete and rename)</remarks>
        public static async Task<ReadOnlyMemory<Byte>> TryReadMemoryAsync(String filename, int retryCount = 10, int delayInMs = 100, int delayInMsNoExisting = -1)
        {
            for (; ; )
            {
                try
                {
                    if (File.Exists(filename))
                        return await ReadBytesAsync(filename).ConfigureAwait(false);
                    --retryCount;
                    if ((retryCount <= 0) || (delayInMsNoExisting < 0))
                        return null;
                    await Task.Delay(delayInMsNoExisting).ConfigureAwait(false);
                }
                catch
                {
                    --retryCount;
                    if (retryCount <= 0)
                        return null;
                    await Task.Delay(delayInMs).ConfigureAwait(false);
                }
            }

        }

    }

}
