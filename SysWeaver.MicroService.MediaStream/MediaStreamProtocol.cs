using System;
using System.Buffers.Binary;
using System.Text;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The format of the response of a "streams/[guid]" request: records of a 40 byte header (little endian) and a payload.
    /// Mirrored by srcWeb/mediaStream/stream_player.js.
    /// <code>
    /// 0   2  "SW"
    /// 2   1  Type (MediaStreamRecords)
    /// 3   1  Flags (1 = key frame, 2 = jump: doesn't follow the previous data, 4 = held: the next data may begin before this ends)
    /// 4   4  Payload size (uint)
    /// 8   8  Id (double)
    /// 16  8  Server time in ms (double): when the data was pushed, else when the record was sent
    /// 24  8  Media time in seconds (double)
    /// 32  8  Duration in seconds (double)
    /// </code>
    /// </summary>
    static class MediaStreamProtocol
    {
        public const int HeaderSize = 40;

        public const String Mime = "application/octet-stream";

        public const Byte FlagKey = 1;
        public const Byte FlagJump = 2;
        public const Byte FlagHeld = 4;

        public static void WriteHeader(Span<Byte> to, MediaStreamRecords type, Byte flags, int size, double id, double time, double mediaTime, double duration)
        {
            to[0] = (Byte)'S';
            to[1] = (Byte)'W';
            to[2] = (Byte)type;
            to[3] = flags;
            BinaryPrimitives.WriteUInt32LittleEndian(to.Slice(4), (uint)size);
            BinaryPrimitives.WriteDoubleLittleEndian(to.Slice(8), id);
            BinaryPrimitives.WriteDoubleLittleEndian(to.Slice(16), time);
            BinaryPrimitives.WriteDoubleLittleEndian(to.Slice(24), mediaTime);
            BinaryPrimitives.WriteDoubleLittleEndian(to.Slice(32), duration);
        }

        /// <summary>
        /// The payload of an init record: the size of the mime type (ushort), the mime type (UTF-8) and the initialization segment
        /// </summary>
        public static Byte[] GetInitPayload(MediaStreamInit init)
        {
            var mime = Encoding.UTF8.GetBytes(init.Mime);
            var d = new Byte[2 + mime.Length + init.Data.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)mime.Length);
            mime.CopyTo(d, 2);
            init.Data.Span.CopyTo(d.AsSpan(2 + mime.Length));
            return d;
        }
    }

    /// <summary>
    /// The records of a stream response
    /// </summary>
    enum MediaStreamRecords : byte
    {
        /// <summary>
        /// The first record: UTF-8 text with the epoch of the stream, a line feed and the name of the stream
        /// </summary>
        Hello = 1,
        /// <summary>
        /// A new media description (see <see cref="MediaStreamProtocol.GetInitPayload"/>), the id is the index of it
        /// </summary>
        Init = 2,
        /// <summary>
        /// Media data
        /// </summary>
        Media = 3,
        /// <summary>
        /// The state of the stream: the id is a <see cref="MediaStreamStates"/>, the payload is an optional UTF-8 text
        /// </summary>
        State = 4,
        /// <summary>
        /// Nothing new (sent regularly, so that a client can detect a dead connection)
        /// </summary>
        Ping = 5,
        /// <summary>
        /// The end of the response, the payload is the reason: "next" (make a new request), "closed" (the stream is gone), "auth" (not allowed any more) or "replaced" (the same viewer made another request)
        /// </summary>
        End = 6,
    }
}
