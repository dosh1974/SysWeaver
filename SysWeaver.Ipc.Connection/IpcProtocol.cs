using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Ipc
{
    /*
        One pipe connection handles one call at a time (as http/1.1 with keep alive), the client opens more connections for concurrent calls.
        All integers are little endian.

        Message:    int32 size, [size] bytes
        String:     uint16 size, [size] bytes of utf-8
        Data:       int32 size, [size] bytes
        Request:    String name, String serializer, byte argument count, Data for each argument
        Response:   byte status (IpcStatus), if Ok: the serialized return value (empty for void), else: String exception type, the rest is the message as utf-8
    */

    /// <summary>
    /// The result of an IPC call.
    /// </summary>
    public enum IpcStatus : byte
    {
        /// <summary>
        /// The call was successful
        /// </summary>
        Ok = 0,
        /// <summary>
        /// The method threw an exception
        /// </summary>
        Exception = 1,
        /// <summary>
        /// There is no method with the name, ex: the service isn't loaded
        /// </summary>
        NotFound = 2,
        /// <summary>
        /// The request is invalid, ex: another number of arguments or an unknown serializer
        /// </summary>
        BadRequest = 3,
        /// <summary>
        /// The connection was lost, it's unknown if the method was executed (never sent, only used by the client)
        /// </summary>
        Disconnected = 4,
    }

    /// <summary>
    /// Builds a message, see IpcProtocol.cs for the format.
    /// </summary>
    public sealed class IpcMessageWriter
    {
        readonly ArrayBufferWriter<Byte> Buffer = new(256);

        /// <summary>
        /// The size of the message so far
        /// </summary>
        public int Size => Buffer.WrittenCount;

        /// <summary>
        /// Write a byte
        /// </summary>
        public void WriteByte(Byte value)
        {
            Buffer.GetSpan(1)[0] = value;
            Buffer.Advance(1);
        }

        /// <summary>
        /// Write a string (null is written as empty), max 65535 bytes
        /// </summary>
        public void WriteString(String value)
        {
            var data = Encoding.UTF8.GetBytes(value ?? "");
            BinaryPrimitives.WriteUInt16LittleEndian(Buffer.GetSpan(2), checked((ushort)data.Length));
            Buffer.Advance(2);
            Buffer.Write(data);
        }

        /// <summary>
        /// Write data with the size
        /// </summary>
        public void WriteData(ReadOnlySpan<Byte> data)
        {
            BinaryPrimitives.WriteInt32LittleEndian(Buffer.GetSpan(4), data.Length);
            Buffer.Advance(4);
            Buffer.Write(data);
        }

        /// <summary>
        /// Write data without the size (the last item of a message)
        /// </summary>
        public void WriteRaw(ReadOnlySpan<Byte> data) => Buffer.Write(data);

        /// <summary>
        /// Send the message
        /// </summary>
        public async Task Send(Stream s, CancellationToken cancel)
        {
            var size = new Byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, Buffer.WrittenCount);
            await s.WriteAsync(size, cancel).ConfigureAwait(false);
            await s.WriteAsync(Buffer.WrittenMemory, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads the content of a message, throws an <see cref="InvalidDataException"/> if the message is too short.
    /// </summary>
    public struct IpcMessageReader
    {
        /// <summary>
        /// Read a message
        /// </summary>
        public IpcMessageReader(ReadOnlyMemory<Byte> data)
        {
            Remaining = data;
        }

        /// <summary>
        /// The part that isn't read yet
        /// </summary>
        public ReadOnlyMemory<Byte> Remaining { get; private set; }

        ReadOnlyMemory<Byte> Take(int size)
        {
            var r = Remaining;
            if ((size < 0) || (size > r.Length))
                throw new InvalidDataException("Invalid IPC message");
            Remaining = r.Slice(size);
            return r.Slice(0, size);
        }

        /// <summary>
        /// Read a byte
        /// </summary>
        public Byte ReadByte() => Take(1).Span[0];

        /// <summary>
        /// Read a string
        /// </summary>
        public String ReadString() => Encoding.UTF8.GetString(Take(BinaryPrimitives.ReadUInt16LittleEndian(Take(2).Span)).Span);

        /// <summary>
        /// Read data (a part of the message, not copied)
        /// </summary>
        public ReadOnlyMemory<Byte> ReadData() => Take(BinaryPrimitives.ReadInt32LittleEndian(Take(4).Span));
    }

    /// <summary>
    /// Receives messages from a stream. A read is pending between the messages, that way a disconnect is detected at once.
    /// Only one message can be received at a time.
    /// </summary>
    public sealed class IpcReceiver
    {
        /// <summary>
        /// Receive messages from a stream
        /// </summary>
        /// <param name="s">The stream</param>
        /// <param name="maxSize">The maximum size of a message</param>
        public IpcReceiver(Stream s, int maxSize)
        {
            S = s;
            MaxSize = maxSize;
        }

        readonly Stream S;
        readonly int MaxSize;
        readonly Byte[] Header = new Byte[4];
        Task<int> Pending;

        /// <summary>
        /// Start waiting for the next message (if not already waiting).
        /// </summary>
        /// <returns>Completes when some data is available or the other side has disconnected, never throws</returns>
        public Task<int> Wait() => Pending ??= ReadFirst();

        async Task<int> ReadFirst()
        {
            try
            {
                return await S.ReadAsync(Header).ConfigureAwait(false);
            }
            catch
            {
                //  Disconnected or disposed
                return 0;
            }
        }

        /// <summary>
        /// Receive the next message.
        /// </summary>
        /// <param name="cancel">If cancelled the stream can't be used anymore</param>
        /// <returns>The message or null if the other side has disconnected</returns>
        /// <exception cref="InvalidDataException">The message is too big</exception>
        /// <exception cref="EndOfStreamException">Disconnected in the middle of a message</exception>
        public async Task<Byte[]> Receive(CancellationToken cancel)
        {
            var got = await Wait().WaitAsync(cancel).ConfigureAwait(false);
            if (got <= 0)
                return null;
            Pending = null;
            await S.ReadExactlyAsync(Header.AsMemory(got), cancel).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadInt32LittleEndian(Header);
            if ((size < 0) || (size > MaxSize))
                throw new InvalidDataException("The size of the IPC message is " + size + " bytes, the maximum is " + MaxSize + " bytes");
            var data = GC.AllocateUninitializedArray<Byte>(size);
            await S.ReadExactlyAsync(data, cancel).ConfigureAwait(false);
            return data;
        }
    }

    /// <summary>
    /// Thrown when an IPC call failed.
    /// </summary>
    public sealed class IpcException : Exception
    {
        /// <summary>
        /// Create an exception
        /// </summary>
        /// <param name="status">Why it failed</param>
        /// <param name="message">The message</param>
        /// <param name="remoteType">The type name of the exception in the other process</param>
        /// <param name="inner">The exception that happened in this process</param>
        public IpcException(IpcStatus status, String message, String remoteType = null, Exception inner = null) : base(message, inner)
        {
            Status = status;
            RemoteType = remoteType;
        }

        /// <summary>
        /// Why the call failed
        /// </summary>
        public readonly IpcStatus Status;

        /// <summary>
        /// The full type name of the exception that was thrown by the method in the other process, null if it's not from the method
        /// </summary>
        public readonly String RemoteType;
    }
}
