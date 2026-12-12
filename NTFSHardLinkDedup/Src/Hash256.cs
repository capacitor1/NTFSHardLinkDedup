using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace NTFSHardLinkDedup.Src
{
    /// <summary>
    /// 256 位哈希值，逻辑上按大端字节序解释为 4 个 UInt64。
    /// 注意：字段在内存中的布局取决于 CPU 字节序，不能直接按字节比较；
    /// 需要字节形式时请使用 <see cref="CopyTo"/>。
    /// </summary>
    public readonly struct Hash256 : IEquatable<Hash256>, IComparable<Hash256>
    {
        public const int Size = 32;

        private readonly ulong _a, _b, _c, _d;

        public static Hash256 DirectoryMarker { get; } =
            new(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Hash256(ReadOnlySpan<byte> src)
        {
            if (src.Length != Size)
                throw new ArgumentException("SHA256 hash must be exactly 32 bytes.", nameof(src));

            _a = BinaryPrimitives.ReadUInt64BigEndian(src);
            _b = BinaryPrimitives.ReadUInt64BigEndian(src[8..]);
            _c = BinaryPrimitives.ReadUInt64BigEndian(src[16..]);
            _d = BinaryPrimitives.ReadUInt64BigEndian(src[24..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Hash256(ulong a, ulong b, ulong c, ulong d) => (_a, _b, _c, _d) = (a, b, c, d);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void CopyTo(Span<byte> dst)
        {
            if (dst.Length < Size)
                throw new ArgumentException($"Destination must be at least {Size} bytes.", nameof(dst));

            BinaryPrimitives.WriteUInt64BigEndian(dst, _a);
            BinaryPrimitives.WriteUInt64BigEndian(dst[8..], _b);
            BinaryPrimitives.WriteUInt64BigEndian(dst[16..], _c);
            BinaryPrimitives.WriteUInt64BigEndian(dst[24..], _d);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(Hash256 other) =>
            _a == other._a && _b == other._b && _c == other._c && _d == other._d;

        public override bool Equals(object? obj) => obj is Hash256 other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            ulong h = _a;
            h ^= _b + 0x9E3779B97F4A7C15UL + (h << 6) + (h >> 2);
            h ^= _c + 0x9E3779B97F4A7C15UL + (h << 6) + (h >> 2);
            h ^= _d + 0x9E3779B97F4A7C15UL + (h << 6) + (h >> 2);
            return (int)(h ^ (h >> 32));
        }

        public static bool operator ==(Hash256 left, Hash256 right) => left.Equals(right);
        public static bool operator !=(Hash256 left, Hash256 right) => !left.Equals(right);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int CompareTo(Hash256 other)
        {
            int r = _a.CompareTo(other._a); if (r != 0) return r;
            r = _b.CompareTo(other._b); if (r != 0) return r;
            r = _c.CompareTo(other._c); if (r != 0) return r;
            return _d.CompareTo(other._d);
        }

        public static bool operator <(Hash256 left, Hash256 right) => left.CompareTo(right) < 0;
        public static bool operator >(Hash256 left, Hash256 right) => left.CompareTo(right) > 0;
        public static bool operator <=(Hash256 left, Hash256 right) => left.CompareTo(right) <= 0;
        public static bool operator >=(Hash256 left, Hash256 right) => left.CompareTo(right) >= 0;

        public override string ToString()
        {
            Span<byte> bytes = stackalloc byte[Size];
            CopyTo(bytes);
            return Convert.ToHexString(bytes);
        }
    }
}
