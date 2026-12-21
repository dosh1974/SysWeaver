using System;
using System.IO;
using System.Text;

namespace SysWeaver.Minifier.SvgPacking
{
    /// <summary>
    /// A growable byte buffer with variable length integer writers
    /// </summary>
    sealed class OutStream
    {
        Byte[] Data = new Byte[256];

        /// <summary>
        /// The number of bytes written
        /// </summary>
        public int Length { get; private set; }

        void Ensure(int extra)
        {
            if (Length + extra <= Data.Length)
                return;
            var n = new Byte[Math.Max(Data.Length * 2, Length + extra)];
            Buffer.BlockCopy(Data, 0, n, 0, Length);
            Data = n;
        }

        public void Byte(int b)
        {
            Ensure(1);
            Data[Length++] = (Byte)b;
        }

        public void Bytes(ReadOnlySpan<Byte> b)
        {
            Ensure(b.Length);
            b.CopyTo(Data.AsSpan(Length));
            Length += b.Length;
        }

        /// <summary>
        /// Unsigned LEB128
        /// </summary>
        public void VarU(ulong v)
        {
            Ensure(10);
            while (v >= 0x80)
            {
                Data[Length++] = (Byte)(v | 0x80);
                v >>= 7;
            }
            Data[Length++] = (Byte)v;
        }

        /// <summary>
        /// Zig zag signed LEB128
        /// </summary>
        public void VarS(long v) => VarU((ulong)((v << 1) ^ (v >> 63)));

        /// <summary>
        /// Zero terminated utf-8 (the text can't contain a zero char)
        /// </summary>
        public void Str(String s)
        {
            var n = Encoding.UTF8.GetByteCount(s);
            Ensure(n + 1);
            Encoding.UTF8.GetBytes(s, Data.AsSpan(Length));
            Length += n;
            Data[Length++] = 0;
        }

        public ReadOnlySpan<Byte> Span => Data.AsSpan(0, Length);
    }

    /// <summary>
    /// A reader of a part of a byte array, throws an <see cref="InvalidDataException"/> on a read past the end
    /// </summary>
    sealed class InStream
    {
        public InStream(Byte[] data, int offset, int length)
        {
            Data = data;
            Pos = offset;
            End = offset + length;
        }

        readonly Byte[] Data;
        int Pos;
        readonly int End;

        public bool AtEnd => Pos >= End;

        public int Byte()
        {
            if (Pos >= End)
                throw new InvalidDataException("Read past the end of a stream");
            return Data[Pos++];
        }

        public ulong VarU()
        {
            ulong v = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                var b = Byte();
                v |= (ulong)(b & 0x7f) << shift;
                if (b < 0x80)
                    return v;
            }
            throw new InvalidDataException("Invalid variable length integer");
        }

        public long VarS()
        {
            var u = VarU();
            return (long)(u >> 1) ^ -(long)(u & 1);
        }

        /// <summary>
        /// An unsigned value that must fit an int
        /// </summary>
        public int Int()
        {
            var v = VarU();
            if (v > int.MaxValue)
                throw new InvalidDataException("Value out of range");
            return (int)v;
        }

        public String Str()
        {
            var s = Pos;
            var e = Array.IndexOf(Data, (Byte)0, s, End - s);
            if (e < 0)
                throw new InvalidDataException("Unterminated string");
            Pos = e + 1;
            return Encoding.UTF8.GetString(Data, s, e - s);
        }
    }
}
