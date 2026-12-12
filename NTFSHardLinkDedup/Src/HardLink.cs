using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace NTFSHardLinkDedup.Src
{
    public readonly struct HardLinkBuilderSnapshot(
        int entryProcessedCount,
        int linkCreatedCount,
        int linkSkippedCount,
        int linkFailedCount,
        bool isRunning,
        bool isCompleted)
    {
        public readonly int EntryProcessedCount = entryProcessedCount;
        public readonly int LinkCreatedCount = linkCreatedCount;
        public readonly int LinkSkippedCount = linkSkippedCount;
        public readonly int LinkFailedCount = linkFailedCount;
        public readonly bool IsRunning = isRunning;
        public readonly bool IsCompleted = isCompleted;
    }

    public sealed class NtfsHardLinkBuilder(
        string basepath,
        HashStorageBuilder storage,
        HashSet<string> skip,
        Func<bool>? isCancel = null,
        bool protectSystemFiles = true)
    {
        private const int MaxLinksPerFile = 1024;

        private readonly HashStorageBuilder _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        private readonly string _basePath = NormalizeBasePath(basepath);
        private readonly Func<bool>? _isCancel = isCancel;
        private readonly Lock _errorLock = new();
        private readonly List<string> _errors = [];
        private readonly HashSet<string> _skip = NormalizeSkip(skip);
        private readonly bool _protectSystemFiles = protectSystemFiles;

        private int _entryProcessedCount;
        private int _linkCreatedCount;
        private int _linkSkippedCount;
        private int _linkFailedCount;

        private int _isRunning;
        private volatile bool _isCompleted;

        [DllImport("Kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLink(
            string lpFileName,
            string lpExistingFileName,
            IntPtr lpSecurityAttributes);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint LowDateTime;
            public uint HighDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public FILETIME CreationTime;
            public FILETIME LastAccessTime;
            public FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        private const uint FILE_READ_ATTRIBUTES = 0x0080;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

        public HardLinkBuilderSnapshot GetSnapshot()
        {
            return new HardLinkBuilderSnapshot(
                entryProcessedCount: Volatile.Read(ref _entryProcessedCount),
                linkCreatedCount: Volatile.Read(ref _linkCreatedCount),
                linkSkippedCount: Volatile.Read(ref _linkSkippedCount),
                linkFailedCount: Volatile.Read(ref _linkFailedCount),
                isRunning: Volatile.Read(ref _isRunning) != 0,
                isCompleted: _isCompleted);
        }

        public int EntryProcessedCount => Volatile.Read(ref _entryProcessedCount);
        public int LinkCreatedCount => Volatile.Read(ref _linkCreatedCount);
        public int LinkSkippedCount => Volatile.Read(ref _linkSkippedCount);
        public int LinkFailedCount => Volatile.Read(ref _linkFailedCount);

        public bool IsRunning => Volatile.Read(ref _isRunning) != 0;
        public bool IsCompleted => _isCompleted;

        public Task BuildAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                throw new InvalidOperationException("Build is already running.");

            _isCompleted = false;

            // 不把 token 直接传给 Task.Run：否则 token 已取消时任务体不会执行，finally 也不会恢复状态。
            return Task.Run(() =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    BuildCore(cancellationToken);
                }
                finally
                {
                    Volatile.Write(ref _isRunning, 0);
                    _isCompleted = true;
                }
            });
        }

        public List<string> DrainErrors()
        {
            lock (_errorLock)
            {
                if (_errors.Count == 0)
                    return [];

                var result = new List<string>(_errors);
                _errors.Clear();
                return result;
            }
        }

        private void BuildCore(CancellationToken cancellationToken)
        {
            foreach (KeyValuePair<Hash256, (ulong Size, IReadOnlyList<string> Paths)> kv in _storage.EnumerateEntries())
            {
                ThrowIfCanceled(cancellationToken);

                Hash256 hash = kv.Key;
                IReadOnlyList<string> paths = kv.Value.Paths;

                if (hash == Hash256.DirectoryMarker || kv.Value.Size == 0)
                    continue;

                if (paths.Count <= 1)
                    continue;

                Interlocked.Increment(ref _entryProcessedCount);
                ProcessOneHashGroup(paths, cancellationToken);
            }
        }

        private void ProcessOneHashGroup(IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            int cursor = 0;

            while (cursor < paths.Count)
            {
                ThrowIfCanceled(cancellationToken);

                int sourceIndex = cursor;
                string sourceRelative = paths[sourceIndex];
                string sourcePath = ToExtendedPath(sourceRelative);

                if (IsReparsePoint(sourcePath))
                {
                    cursor++;
                    continue;
                }

                long existingLinks = GetLinkCount(sourcePath);
                if (existingLinks < 1)
                    existingLinks = 1;

                if (existingLinks >= MaxLinksPerFile)
                {
                    // 该文件已经达到 NTFS 单文件硬链接上限，不能再作为 source。
                    cursor++;
                    continue;
                }

                long capacity = MaxLinksPerFile - existingLinks;
                long linkedThisSource = 0;
                int targetIndex = sourceIndex + 1;

                while (targetIndex < paths.Count && linkedThisSource < capacity)
                {
                    ThrowIfCanceled(cancellationToken);

                    string targetRelative = paths[targetIndex++];

                    if (string.Equals(sourceRelative, targetRelative, StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref _linkSkippedCount);
                        continue;
                    }

                    if (_skip.Contains(targetRelative))
                    {
                        Interlocked.Increment(ref _linkSkippedCount);
                        continue;
                    }

                    string targetPath = ToExtendedPath(targetRelative);

                    try
                    {
                        CreateOrReplaceHardLink(sourcePath, targetPath);
                        linkedThisSource++;
                        Interlocked.Increment(ref _linkCreatedCount);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _linkFailedCount);
                        AddError($"HardLink Failed: {ex.Message}\r\nSrc = {sourcePath}\r\nDst = {targetPath}");
                    }
                }

                cursor = targetIndex;
            }
        }

        private void CreateOrReplaceHardLink(string sourcePath, string targetPath)
        {
            if (!File.Exists(targetPath))
            {
                if (!CreateHardLink(targetPath, sourcePath, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, $"Win32Error: {err}");
                }

                return;
            }

            string tempPath = MakeTempLinkPath(targetPath);
            bool tempCreated = false;

            try
            {
                if (!CreateHardLink(tempPath, sourcePath, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, $"Win32Error: {err}");
                }

                tempCreated = true;

                Util.EnsureNormalForReplace(targetPath, _protectSystemFiles);
                File.Move(tempPath, targetPath, overwrite: true);
                tempCreated = false;
            }
            finally
            {
                if (tempCreated)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private long GetLinkCount(string path)
        {
            try
            {
                using SafeFileHandle handle = CreateFile(
                    path,
                    FILE_READ_ATTRIBUTES,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                    return 1;

                if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
                    return 1;

                return info.NumberOfLinks;
            }
            catch
            {
                return 1;
            }
        }

        private static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                // 文件不存在/无权限时不把它当作 reparse point；后续创建会给出明确失败。
                return false;
            }
        }

        private string ToExtendedPath(string relativePath)
        {
            return @"\\?\" + Path.Combine(_basePath, relativePath);
        }

        private static string MakeTempLinkPath(string targetPath)
        {
            string? directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(directory))
                directory = ".";

            return Path.Combine(directory, ".hldedup_" + Guid.NewGuid().ToString("N") + ".tmp");
        }

        private static string NormalizeBasePath(string basepath)
        {
            if (string.IsNullOrWhiteSpace(basepath))
                throw new ArgumentException("Base path cannot be empty.", nameof(basepath));

            return Path.GetFullPath(basepath);
        }

        private static HashSet<string> NormalizeSkip(HashSet<string>? skip)
        {
            if (skip is null)
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (Equals(skip.Comparer, StringComparer.OrdinalIgnoreCase))
                return skip;

            return new HashSet<string>(skip, StringComparer.OrdinalIgnoreCase);
        }

        private void ThrowIfCanceled(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_isCancel is not null && _isCancel())
                throw new TaskCanceledException("Build canceled by external flag.");
        }

        private void AddError(string message)
        {
            lock (_errorLock)
            {
                _errors.Add(message);
            }
        }
    }
}
