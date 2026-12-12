using System;

namespace NTFSHardLinkDedup.Src
{
    /// <summary>
    /// 根目录级系统文件过滤。只比较相对路径的第一段，避免误伤普通用户目录。
    /// </summary>
    internal static class PathFilter
    {
        private static readonly string[] ExcludedRootNames =
        [
            "System Volume Information",
            "$RECYCLE.BIN",
            "$Extend",
            "$RmMetadata",
            "$ObjId",
            "$Quota",
            "$Reparse",
            "$UsnJrnl",
            "$Txf",
            "$Tops",
            "$Secure",
            "$UpCase",
            "$BadClus",
            "$Bitmap",
            "$Boot",
            "$LogFile",
            "$MFT",
            "$MFTMirr",
            "$Volume",
            "$AttrDef"
        ];

        /// <summary>
        /// 判断相对路径的第一段是否是需要跳过的 NTFS 系统目录/文件。
        /// </summary>
        public static bool IsExcluded(ReadOnlySpan<char> relativePath)
        {
            if (relativePath.IsEmpty)
                return false;

            int separator = relativePath.IndexOf('\\');
            ReadOnlySpan<char> first = separator >= 0
                ? relativePath[..separator]
                : relativePath;

            foreach (string name in ExcludedRootNames)
            {
                if (first.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
