using System;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db
{
    /// <summary>
    /// Integer and enum values (and a Nullable of them) as a long, without boxing (the providers convert the ones their connector can't write)
    /// </summary>
    internal static class DbIntegral<T>
    {
        static readonly Type Value = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);

        static readonly TypeCode Code = CodeOf(Value);

        static TypeCode CodeOf(Type t)
        {
            var c = Type.GetTypeCode(t.IsEnum ? Enum.GetUnderlyingType(t) : t);
            return c is >= TypeCode.SByte and <= TypeCode.UInt64 ? c : TypeCode.Empty;
        }

        /// <summary>
        /// True for the integer types and enums (not char, not bool)
        /// </summary>
        public static readonly bool Is = Code != TypeCode.Empty;

        /// <summary>
        /// True for an enum type
        /// </summary>
        public static readonly bool IsEnum = Value.IsEnum;

        /// <summary>
        /// True for ulong (and enum : ulong): <see cref="ToInt64"/> throws above long.MaxValue
        /// </summary>
        public static readonly bool IsUInt64 = Code == TypeCode.UInt64;

        static readonly bool IsNullable = Value != typeof(T);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static TV Raw<TV>(ref T v) where TV : struct => IsNullable ? Unsafe.As<T, TV?>(ref v).GetValueOrDefault() : Unsafe.As<T, TV>(ref v);

        /// <summary>
        /// The value (0 for a Nullable without value), OverflowException for a ulong above long.MaxValue
        /// </summary>
        public static long ToInt64(ref T v) => Code switch
        {
            TypeCode.SByte => Raw<sbyte>(ref v),
            TypeCode.Byte => Raw<byte>(ref v),
            TypeCode.Int16 => Raw<short>(ref v),
            TypeCode.UInt16 => Raw<ushort>(ref v),
            TypeCode.Int32 => Raw<int>(ref v),
            TypeCode.UInt32 => Raw<uint>(ref v),
            TypeCode.Int64 => Raw<long>(ref v),
            TypeCode.UInt64 => checked((long)Raw<ulong>(ref v)),
            _ => throw new InvalidCastException(String.Concat(typeof(T).Name, " is no integer")),
        };
    }
}
