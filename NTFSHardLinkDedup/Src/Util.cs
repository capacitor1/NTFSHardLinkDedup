using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;

namespace NTFSHardLinkDedup.Src
{
    internal static class Util
    {
        private static readonly string[] SiSuffixes = ["B", "KB", "MB", "GB", "TB", "PB", "EB", "ZB"];
        private static readonly string[] IecSuffixes = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB", "ZiB"];

        public static bool IsRunAsAdministrator()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>
        /// 以管理员身份重启当前程序。返回 false 表示启动失败（例如用户取消 UAC）。
        /// </summary>
        /// <param name="rootPath">可选的根路径，重启后自动填入，避免用户重新输入。</param>
        public static bool RestartAsAdministrator(string? rootPath = null)
        {
            try
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                    return false;

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    UseShellExecute = true,
                    Verb = "runas"
                };

                foreach (string arg in Environment.GetCommandLineArgs().Skip(1))
                    psi.ArgumentList.Add(arg);

                if (!string.IsNullOrWhiteSpace(rootPath))
                {
                    psi.ArgumentList.Add("--root");
                    psi.ArgumentList.Add(rootPath);
                }

                Process.Start(psi);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryParseSha256(string? input, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();

            if (input is null || input.Length != 64)
                return false;

            try
            {
                bytes = Convert.FromHexString(input);
                return bytes.Length == 32;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        /// <summary>
        /// 将字节/秒转换为固定单位 MiB/s 的字符串。
        /// </summary>
        public static string ToMBpsString(long bytesPerSecond)
        {
            double mibps = bytesPerSecond / 1024d / 1024d;
            return $"{mibps:F2} MiB/s";
        }

        public static string FormatBytes(decimal bytes, bool isIEC = false)
        {
            string[] suffixes = isIEC ? IecSuffixes : SiSuffixes;
            decimal unit = isIEC ? 1024m : 1000m;
            int i = 0;

            while (i < suffixes.Length - 1 && bytes >= unit)
            {
                bytes /= unit;
                i++;
            }

            return $"{bytes:F3} {suffixes[i]}";
        }

        public static string FormatBytesKB(ulong bytes)
        {
            if (bytes == 0)
                return "0 KB";

            ulong kb = (bytes + 1023) / 1024;
            return $"{kb:N0} KB";
        }

        /// <summary>
        /// 清除会阻止删除/替换的属性。protectSystem 为 true 时拒绝处理 SYSTEM 属性文件。
        /// </summary>
        public static void EnsureNormalForReplace(string path, bool protectSystem = true)
        {
            FileAttributes attrs = File.GetAttributes(path);

            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing to modify a reparse point (symbolic link/junction).");

            if (protectSystem && (attrs & FileAttributes.System) != 0)
                throw new IOException("Refusing to modify a file with the SYSTEM attribute.");

            FileAttributes newAttrs = attrs;

            newAttrs &= ~FileAttributes.ReadOnly;
            newAttrs &= ~FileAttributes.Hidden;

            if (!protectSystem)
                newAttrs &= ~FileAttributes.System;

            if (newAttrs != attrs)
                File.SetAttributes(path, newAttrs);
        }
    }
}
