#if NET11_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Net
{
    /// <summary>
    /// The response stream of a <see cref="NetHttpServerRequest"/>: async writes up to <see cref="MaxSize"/> bytes are made synchronously (http.sys copies the data,
    /// the write doesn't wait for the client), larger writes and everything else go to the HttpListener stream as is.
    /// </summary>
    /// <remarks>
    /// The same rule as <see cref="NetHttpServerRequest.SetResBodyAsync(ReadOnlyMemory{byte})"/>, for the code that writes to <see cref="HttpServerRequest.OutputStream"/> itself
    /// (the uncached and compressed responses of the server, stream copies): an async HttpListener write allocates and frees a native overlapped,
    /// and freeing it is contended on .NET 11 (2026-12-13: the uncached / compressed responses of the web test still used async writes).
    /// Nothing is buffered: a write reaches the HttpListener stream before the call returns, as with the HttpListener stream itself.
    /// </remarks>
    sealed class SmallSyncWriteStream : Stream
    {
        public SmallSyncWriteStream(Stream inner)
        {
            Inner = inner;
        }

        /// <summary>
        /// The HttpListener response stream
        /// </summary>
        readonly Stream Inner;

        /// <summary>
        /// Async writes up to this size are made synchronously (the same as <see cref="NetHttpServerRequest"/>.SyncWriteMaxSize)
        /// </summary>
        public const int MaxSize = 64 << 10;

        public override bool CanRead => Inner.CanRead;
        public override bool CanSeek => Inner.CanSeek;
        public override bool CanWrite => Inner.CanWrite;
        public override bool CanTimeout => Inner.CanTimeout;
        public override long Length => Inner.Length;
        public override long Position { get => Inner.Position; set => Inner.Position = value; }
        public override int WriteTimeout { get => Inner.WriteTimeout; set => Inner.WriteTimeout = value; }
        public override int ReadTimeout { get => Inner.ReadTimeout; set => Inner.ReadTimeout = value; }

        public override void Flush() => Inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => Inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => Inner.Seek(offset, origin);
        public override void SetLength(long value) => Inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => Inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => Inner.Write(buffer);
        public override void WriteByte(byte value) => Inner.WriteByte(value);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (count > MaxSize)
                return Inner.WriteAsync(buffer, offset, count, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);
            try
            {
                Inner.Write(buffer, offset, count);
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length > MaxSize)
                return Inner.WriteAsync(buffer, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled(cancellationToken);
            try
            {
                Inner.Write(buffer.Span);
                return default;
            }
            catch (Exception ex)
            {
                return ValueTask.FromException(ex);
            }
        }

        public override void Close()
        {
            Inner.Close();
            base.Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Inner.Dispose();
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            var t = Inner.DisposeAsync();
            GC.SuppressFinalize(this);
            return t;
        }
    }
}
#endif//NET11_0_OR_GREATER
