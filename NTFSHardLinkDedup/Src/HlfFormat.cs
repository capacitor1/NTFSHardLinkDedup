using System;

namespace NTFSHardLinkDedup.Src
{
    internal static class HlfFormat
    {
        public static ReadOnlySpan<byte> Magic => "HashList"u8;

        public const int Version = 2;

        public static ReadOnlySpan<byte> Hver => "HVER"u8;
        public static ReadOnlySpan<byte> Hcnt => "HCNT"u8;
        public static ReadOnlySpan<byte> Hrec => "HREC"u8;
        public static ReadOnlySpan<byte> Hash => "HASH"u8;
    }
}
