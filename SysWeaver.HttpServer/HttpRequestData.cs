using System;
using System.Collections.Generic;
using System.IO;

namespace SysWeaver.Net
{
    /// <summary>
    /// The response data produced by an <see cref="IHttpRequestHandler"/>, either a stream or a block of memory, plus the objects that must be disposed when the data has been sent.
    /// </summary>
    /// <remarks>
    /// The server may replace the data while processing (decompression, compression, templates), replaced streams are kept and disposed together with the original.
    /// Not thread safe, owned by a single request.
    /// </remarks>
    public sealed class HttpRequestData : IDisposable
    {

        /// <summary>
        /// Shared empty data (no stream, empty memory), disposing it does nothing.
        /// </summary>
        public static readonly HttpRequestData Empty = new ();

        /// <summary>
        /// Create empty data.
        /// </summary>
        public HttpRequestData()
        {
        }

        /// <summary>
        /// True if there is no stream and the memory is empty.
        /// </summary>
        public bool IsEmpty => Stream == null && Mem.IsEmpty;


        /// <summary>
        /// Create data from a stream, the stream is disposed together with this instance.
        /// </summary>
        /// <param name="stream">The stream to read the response from (from the current position)</param>
        public HttpRequestData(Stream stream)
        {
            Stream = stream;
            Mem = null;
            Disp0 = stream;
            HaveDisp0 = true;
        }

        /// <summary>
        /// Create data from memory.
        /// The memory may be stored in the server request cache, so it must not be modified or reused after this call (unless <paramref name="disposable"/> owns it, in which case caching it is unsafe).
        /// </summary>
        /// <param name="mem">The response data</param>
        /// <param name="disposable">Optional object that is disposed together with this instance</param>
        public HttpRequestData(ReadOnlyMemory<Byte> mem, IDisposable disposable = null)
        {
            Stream = null;
            Mem = mem;
            if (disposable == null)
                return;
            Disp0 = disposable;
            HaveDisp0 = true;
        }

        /// <summary>
        /// Create data from memory.
        /// </summary>
        /// <param name="mem">The response data</param>
        /// <param name="doNotCache">If true the memory is treated like mapped memory: it's never stored in the request cache (and copied if it must be kept), use for memory that is shared or reused</param>
        /// <param name="disposable">Optional object that is disposed together with this instance</param>
        public HttpRequestData(ReadOnlyMemory<Byte> mem, bool doNotCache, IDisposable disposable = null)
        {
            Stream = null;
            Mem = mem;
            IsMapped = doNotCache;
            if (disposable == null)
                return;
            Disp0 = disposable;
            HaveDisp0 = true;
        }

        /// <summary>
        /// Create data from memory in a buffer rented with <see cref="ArrayPoolStream.Rent(int)"/>: the buffer is owned by this instance,
        /// returned to the pool when it's disposed and never stored in the request cache (the same as mapped memory).
        /// </summary>
        /// <param name="mem">The response data (a part of the rented buffer)</param>
        /// <param name="rented">The rented buffer</param>
        internal HttpRequestData(ReadOnlyMemory<Byte> mem, Byte[] rented)
        {
            Stream = null;
            Mem = mem;
            IsMapped = true;
            Rented = rented;
        }

        /// <summary>
        /// A buffer rented with <see cref="ArrayPoolStream.Rent(int)"/> that is returned to the pool when this instance is disposed (null if none).
        /// </summary>
        Byte[] Rented;

        /// <summary>
        /// Create data from unmanaged memory, the memory is disposed together with this instance and is never stored in the request cache.
        /// </summary>
        /// <param name="mem">The response data</param>
        public HttpRequestData(IUnmanagedReadOnlyMemory<Byte> mem)
        {
            Stream = null;
            Mem = mem.Memory;
            Disp0 = mem;
            HaveDisp0 = true;
            IsMapped = true;
        }

        /// <summary>
        /// Get the memory (empty if the data is a stream).
        /// </summary>
        /// <returns>The memory</returns>
        public ReadOnlyMemory<Byte> GetMemory() => Mem;


        /// <summary>
        /// The stream to read the data from, null if the data is in <see cref="Mem"/>.
        /// </summary>
        internal Stream Stream;
        /// <summary>
        /// The data, only valid if <see cref="Stream"/> is null.
        /// </summary>
        internal ReadOnlyMemory<Byte> Mem;
        /// <summary>
        /// True if <see cref="Mem"/> must not be stored as is (shared, pooled or unmanaged memory).
        /// </summary>
        internal bool IsMapped;

        /// <summary>
        /// The first object to dispose (disposed last), only valid if <see cref="HaveDisp0"/> is true (a stream can be null).
        /// </summary>
        IDisposable Disp0;
        /// <summary>
        /// True if <see cref="Disp0"/> must be disposed.
        /// </summary>
        bool HaveDisp0;
        /// <summary>
        /// The objects to dispose that were added after <see cref="Disp0"/> (created for the second one only, disposed first in reverse order of addition).
        /// Only non empty if <see cref="HaveDisp0"/> is true.
        /// </summary>
        Stack<IDisposable> Disp;

        /// <summary>
        /// Replace the data with a stream (the stream is disposed together with this instance, the previous stream is still disposed).
        /// </summary>
        /// <param name="stream">The new stream, null to clear</param>
        internal void ChangeStream(Stream stream)
        {
            var old = Stream;
            Stream = stream;
            Mem = null;
            IsMapped = false;
            if (stream == null)
                return;
            if (!HaveDisp0)
            {
                Disp0 = stream;
                HaveDisp0 = true;
                return;
            }
            var d = Disp;
            if (d == null)
            {
                d = new Stack<IDisposable>();
                Disp = d;
            }
            d.Push(stream);
        }

        /// <summary>
        /// Replace the data with memory that the caller owns (not mapped, may be cached).
        /// </summary>
        /// <param name="mem">The new data</param>
        internal void ChangeMem(ReadOnlyMemory<Byte> mem)
        {
            Mem = mem;
            Stream = null;
            IsMapped = false;
        }

        /// <summary>
        /// True if a rented buffer can be given with <see cref="ChangeMemRented(ReadOnlyMemory{byte}, byte[])"/> (this instance doesn't own one already)
        /// </summary>
        internal bool CanTakeRented => Rented == null;

        /// <summary>
        /// Change the data to memory in a buffer rented with <see cref="ArrayPoolStream.Rent(int)"/>: the buffer is owned by this instance (returned when disposed)
        /// and the data is never stored in the request cache. Only call it if <see cref="CanTakeRented"/> is true.
        /// </summary>
        /// <param name="mem">The data (in <paramref name="rented"/>)</param>
        /// <param name="rented">The rented buffer</param>
        internal void ChangeMemRented(ReadOnlyMemory<Byte> mem, Byte[] rented)
        {
            Mem = mem;
            Stream = null;
            IsMapped = true;
            Rented = rented;
        }

        /// <summary>
        /// Dispose all owned objects (streams and disposables), in reverse order of addition.
        /// </summary>
        public void Dispose()
        {
            var rented = Rented;
            if (rented != null)
            {
                //  The data is no longer used (the response has been written)
                Rented = null;
                Mem = null;
                ArrayPoolStream.Return(rented);
            }
            //  Same order and exception behaviour as a single stack: an object is removed before it's disposed, an exception stops the disposing (a new call continues)
            if (!HaveDisp0)
                return;
            var d = Disp;
            if (d != null)
            {
                while (d.Count > 0)
                    d.Pop().Dispose();
            }
            var f = Disp0;
            Disp0 = null;
            HaveDisp0 = false;
            f.Dispose();
        }
    }
}
