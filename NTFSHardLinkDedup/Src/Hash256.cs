using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace NTFSHardLinkDedup.Src
{
    /// <summary>
    /// 256-bit hash value stored as 4 big-endian UInt64.
    /// Bytes in memory are in big-endian (network) order, safe for direct memory read.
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
            // Read as big-endian: byte[0] becomes the most significant byte of _a
            _a = BinaryPrimitives.ReadUInt64BigEndian(src);
            _b = BinaryPrimitives.ReadUInt64BigEndian(src[8..]);
            _c = BinaryPrimitives.ReadUInt64BigEndian(src[16..]);
            _d = BinaryPrimitives.ReadUInt64BigEndian(src[24..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Hash256(ulong a, ulong b, ulong c, ulong d) => (_a, _b, _c, _d) = (a, b, c, d);

        /// <summary>Writes the 32 hash bytes in big-endian order to <paramref name="dst"/>.</summary>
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

        public override int GetHashCode() => HashCode.Combine(_a, _b, _c, _d);

        public static bool operator ==(Hash256 left, Hash256 right) => left.Equals(right);
        public static bool operator !=(Hash256 left, Hash256 right) => !left.Equals(right);

        /// <summary>
        /// Lexicographic comparison in big-endian byte order.
        /// Higher bytes dominate — matches the natural ordering of SHA256 hex strings.
        /// </summary>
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