using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace NTFSHardLinkDedup.Src
{
    internal static class FileAssociationHelper
    {
        private const string Extension = ".hlf";
        private const string ProgId = "NTFSHardLinkDedup.HashListFormat";
        private const string Description = "HashList Format";

        /// <summary>
        /// 仅当 .hlf 和本程序 ProgId 都完全未注册过时，才自动注册一次。
        /// </summary>
        internal static void RegisterOnStartupIfUnregistered()
        {
            try
            {
                string? exePath = GetExecutablePath();
                if (exePath is null)
                    return;

                using RegistryKey classesRoot = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
                if (classesRoot is null)
                    return;

                using RegistryKey? extKey = classesRoot.OpenSubKey(Extension);
                using RegistryKey? progIdKey = classesRoot.OpenSubKey(ProgId);
                string? currentProgId = extKey?.GetValue("")?.ToString();

                bool completelyUnregistered =
                    string.IsNullOrWhiteSpace(currentProgId) &&
                    progIdKey is null;

                if (!completelyUnregistered)
                    return;

                RegisterCore(classesRoot, exePath, forceRebuild: false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("File association auto-registration failed: " + ex);
            }
        }

        /// <summary>
        /// 手动注册/修复 .hlf 关联。返回 false 表示失败。
        /// </summary>
        internal static bool RegisterFileAssociation()
        {
            try
            {
                string? exePath = GetExecutablePath();
                if (exePath is null)
                    return false;

                using RegistryKey classesRoot = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
                if (classesRoot is null)
                    return false;

                RegisterCore(classesRoot, exePath, forceRebuild: true);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("File association registration failed: " + ex);
                return false;
            }
        }

        private static string? GetExecutablePath()
        {
            string? exePath = Environment.ProcessPath
                              ?? Process.GetCurrentProcess().MainModule?.FileName;

            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return null;

            return exePath;
        }

        private static void RegisterCore(RegistryKey classesRoot, string exePath, bool forceRebuild)
        {
            string expectedCommand = $"\"{exePath}\" \"%1\"";
            string expectedIcon = $"{exePath},0";

            bool changed = false;
            bool rebuild = forceRebuild;

            string? currentProgId;
            string? currentDescription;
            string? currentCommand;
            string? currentIcon;

            using (RegistryKey? extKey = classesRoot.OpenSubKey(Extension))
                currentProgId = extKey?.GetValue("")?.ToString();

            using (RegistryKey? progKey = classesRoot.OpenSubKey(ProgId))
                currentDescription = progKey?.GetValue("")?.ToString();

            using (RegistryKey? cmdKey = classesRoot.OpenSubKey($@"{ProgId}\shell\open\command"))
                currentCommand = cmdKey?.GetValue("")?.ToString();

            using (RegistryKey? iconKey = classesRoot.OpenSubKey($@"{ProgId}\DefaultIcon"))
                currentIcon = iconKey?.GetValue("")?.ToString();

            if (!string.Equals(currentProgId, ProgId, StringComparison.Ordinal))
            {
                rebuild = true;
            }
            else
            {
                string? oldExePath = ExtractExePath(currentCommand);
                if (string.IsNullOrWhiteSpace(oldExePath) ||
                    !File.Exists(oldExePath) ||
                    !string.Equals(Path.GetFullPath(oldExePath), Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase))
                {
                    rebuild = true;
                }
            }

            if (rebuild)
            {
                changed |= TryDelete(classesRoot, Extension);
                changed |= TryDelete(classesRoot, ProgId);

                using (RegistryKey? extKey = classesRoot.CreateSubKey(Extension))
                    extKey?.SetValue("", ProgId);

                using (RegistryKey? progKey = classesRoot.CreateSubKey(ProgId))
                {
                    progKey?.SetValue("", Description);

                    using (RegistryKey? iconKey = progKey?.CreateSubKey("DefaultIcon"))
                        iconKey?.SetValue("", expectedIcon);

                    using (RegistryKey? cmdKey = progKey?.CreateSubKey(@"shell\open\command"))
                        cmdKey?.SetValue("", expectedCommand);
                }

                changed = true;
            }
            else
            {
                if (!string.Equals(currentDescription, Description, StringComparison.Ordinal))
                {
                    using RegistryKey? progKey = classesRoot.CreateSubKey(ProgId);
                    progKey?.SetValue("", Description);
                    changed = true;
                }

                if (!string.Equals(currentIcon, expectedIcon, StringComparison.OrdinalIgnoreCase))
                {
                    using RegistryKey? iconKey = classesRoot.CreateSubKey($@"{ProgId}\DefaultIcon");
                    iconKey?.SetValue("", expectedIcon);
                    changed = true;
                }

                if (!string.Equals(currentCommand, expectedCommand, StringComparison.OrdinalIgnoreCase))
                {
                    using RegistryKey? cmdKey = classesRoot.CreateSubKey($@"{ProgId}\shell\open\command");
                    cmdKey?.SetValue("", expectedCommand);
                    changed = true;
                }
            }

            if (changed)
                NotifyShell();
        }

        private static bool TryDelete(RegistryKey parent, string subKey)
        {
            try
            {
                using (RegistryKey? key = parent.OpenSubKey(subKey))
                {
                    if (key is null)
                        return false;
                }

                parent.DeleteSubKeyTree(subKey, false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string? ExtractExePath(string? command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return null;

            command = command.Trim();

            if (command.StartsWith('"'))
            {
                int end = command.IndexOf('"', 1);
                if (end > 1)
                    return command[1..end];
            }

            int exeIndex = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIndex > 0)
                return command[..(exeIndex + 4)];

            return null;
        }

        private static void NotifyShell()
        {
            const uint SHCNE_ASSOCCHANGED = 0x08000000;
            SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
        }

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
    }
}
