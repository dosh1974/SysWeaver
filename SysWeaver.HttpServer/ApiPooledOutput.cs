using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using SysWeaver.Serialization;

namespace SysWeaver.Net
{
    /// <summary>
    /// Serializes api results into pooled buffers (<see cref="ArrayPoolStream.Rent(int)"/>) for responses that aren't stored in the request cache,
    /// so an uncached api call doesn't allocate an array for its response body (see <see cref="HttpServerRequest.ApiPooledEntry"/>).
    /// </summary>
    static class ApiPooledOutput
    {
        /// <summary>
        /// The serializers that implement <see cref="ISerializer.Serialize{T}(T, IBufferWriter{byte}, SerializerOptions)"/> themselves
        /// (the default interface method copies the array of the other overload, which would only add a copy)
        /// </summary>
        static readonly ConcurrentDictionary<Type, bool> BufferWriterSupport = new();

        /// <summary>
        /// True if the serializer writes to a buffer writer without allocating the result array
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CanUse(ISerializer ser)
        {
            var t = ser.GetType();
            return BufferWriterSupport.TryGetValue(t, out var v) ? v : AddSupport(t);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool AddSupport(Type t)
        {
            bool v = false;
            try
            {
                var map = t.GetInterfaceMap(typeof(ISerializer));
                var ms = map.InterfaceMethods;
                for (int i = 0; i < ms.Length; ++i)
                {
                    var m = ms[i];
                    if (m.Name != nameof(ISerializer.Serialize))
                        continue;
                    var ps = m.GetParameters();
                    if ((ps.Length != 3) || !ps[1].ParameterType.IsGenericType || (ps[1].ParameterType.GetGenericTypeDefinition() != typeof(IBufferWriter<>)))
                        continue;
                    //  Implemented by the class (not the default interface method)
                    v = map.TargetMethods[i].DeclaringType != typeof(ISerializer);
                    break;
                }
            }
            catch
            {
            }
            BufferWriterSupport.TryAdd(t, v);
            return v;
        }

        [ThreadStatic]
        static Writer Cached;

        /// <summary>
        /// Serialize a value into a pooled buffer.
        /// </summary>
        /// <param name="rented">The rented buffer (return it with <see cref="ArrayPoolStream.Return(byte[])"/> when the data is no longer used)</param>
        /// <param name="ser">The serializer</param>
        /// <param name="value">The value</param>
        /// <param name="sizeHint">The expected size</param>
        /// <returns>The serialized data, a part of the rented buffer</returns>
        public static ReadOnlyMemory<Byte> Serialize<T>(out Byte[] rented, ISerializer ser, T value, int sizeHint)
        {
            var w = Cached ?? new Writer();
            Cached = null;
            w.Buffer = ArrayPoolStream.Rent(sizeHint < 64 ? 64 : sizeHint);
            w.Pos = 0;
            try
            {
                ser.Serialize(value, w);
            }
            catch
            {
                ArrayPoolStream.Return(w.Buffer);
                w.Buffer = null;
                Cached = w;
                throw;
            }
            var b = w.Buffer;
            var len = w.Pos;
            w.Buffer = null;
            w.Pos = 0;
            Cached = w;
            rented = b;
            return new ReadOnlyMemory<Byte>(b, 0, len);
        }

        /// <summary>
        /// A buffer writer over a pooled buffer (one per thread, reused)
        /// </summary>
        sealed class Writer : IBufferWriter<Byte>
        {
            public Byte[] Buffer;
            public int Pos;

            public void Advance(int count)
            {
                if ((uint)count > (uint)(Buffer.Length - Pos))
                    throw new ArgumentOutOfRangeException(nameof(count));
                Pos += count;
            }

            public Memory<Byte> GetMemory(int sizeHint = 0)
            {
                Ensure(sizeHint);
                return Buffer.AsMemory(Pos);
            }

            public Span<Byte> GetSpan(int sizeHint = 0)
            {
                Ensure(sizeHint);
                return Buffer.AsSpan(Pos);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void Ensure(int sizeHint)
            {
                if (sizeHint <= 0)
                    sizeHint = 1;
                if (sizeHint > (Buffer.Length - Pos))
                    Grow(sizeHint);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            void Grow(int sizeHint)
            {
                var old = Buffer;
                var pos = Pos;
                var need = (long)pos + sizeHint;
                if (need > Array.MaxLength)
                    throw new OutOfMemoryException();
                var size = Math.Min(Math.Max((long)old.Length << 1, need), Array.MaxLength);
                var b = ArrayPoolStream.Rent((int)size);
                old.AsSpan(0, pos).CopyTo(b);
                Buffer = b;
                ArrayPoolStream.Return(old);
            }
        }
    }
}
