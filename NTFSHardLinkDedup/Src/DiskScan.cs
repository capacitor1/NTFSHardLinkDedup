using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace NTFSHardLinkDedup.Src
{
    /// <summary>
    /// 高性能磁盘扫描器。
    /// <para>单个实例只执行一次 <see cref="Scan"/>；扫描完成后可多次调用 <see cref="GetList"/>。</para>
    /// <para>返回的路径均为相对于构造时 rootpath 的相对路径。</para>
    /// </summary>
    public sealed class DiskScan : IDisposable
    {
        private const int StateIdle = 0;
        private const int StateScanning = 1;
        private const int StateCompleted = 2;
        private const int StatePaused = 3;
        private const int StateClosed = 4;
        private const int StateFaulted = 5;

        private readonly string _rootPath;
        private readonly int _rootPrefixLength;
        private readonly PooledEntryStore _store;

        private CancellationTokenSource? _cts;
        private TaskCompletionSource _completionSource = NewCompletionSource();
        private Task? _scanTask;

        private long _fileCount;
        private long _directoryCount;

        private int _scanStarted;
        private volatile int _state;

        public DiskScan(string rootpath)
        {
            string full = Path.GetFullPath(rootpath);
            if (!Path.EndsInDirectorySeparator(full))
                full += Path.DirectorySeparatorChar;

            _rootPath = full;
            _rootPrefixLength = full.Length;
            _store = new PooledEntryStore(initialEntryCapacity: 4096, initialCharCapacity: 256 * 1024);
        }

        public bool IsCompleted => _state == StateCompleted;
        public bool IsPaused => _state == StatePaused;
        public bool IsFaulted => _state == StateFaulted;

        public Task Completion => _completionSource.Task;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long FileCount() => Volatile.Read(ref _fileCount);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long DirectoryCount() => Volatile.Read(ref _directoryCount);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long Count() => Volatile.Read(ref _fileCount) + Volatile.Read(ref _directoryCount);

        public void Scan()
        {
            if (_state == StateClosed)
                throw new ObjectDisposedException(nameof(DiskScan));

            if (Interlocked.Exchange(ref _scanStarted, 1) != 0)
                throw new InvalidOperationException("This DiskScan instance can only scan once.");

            _cts = new CancellationTokenSource();
            _completionSource = NewCompletionSource();
            _state = StateScanning;
            _scanTask = Task.Run(() => ScanCore(_cts.Token), _cts.Token);
        }

        public async Task Pause()
        {
            if (_state != StateScanning)
                return;
            CancellationTokenSource? cts = _cts;
            Task? task = _scanTask;

            if (cts is null || task is null || task.IsCompleted)
            {
                if (_state == StateScanning)
                    _state = StatePaused;
                _completionSource.TrySetCanceled();
                return;
            }

            cts.Cancel();

            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            if (_state == StateScanning)
                _state = StatePaused;

            _completionSource.TrySetCanceled();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public DiskScanList GetList() => new(_store);

        public void Close()
        {
            _cts?.Cancel();

            try
            {
                _scanTask?.GetAwaiter().GetResult();
            }
            catch
            {
            }

            _completionSource.TrySetCanceled();

            _cts?.Dispose();
            _cts = null;
            _scanTask = null;
            _state = StateClosed;
            _store.Dispose();
        }

        public void Dispose() => Close();

        private void ScanCore(CancellationToken token)
        {
            try
            {
                var dirs = new Stack<string>(256);
                dirs.Push(_rootPath);

                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = false,
                    AttributesToSkip = 0,
                    ReturnSpecialDirectories = false
                };

                while (dirs.Count != 0)
                {
                    token.ThrowIfCancellationRequested();

                    string current = dirs.Pop();
                    var currentDir = new DirectoryInfo(current);

                    try
                    {
                        foreach (FileSystemInfo info in currentDir.EnumerateFileSystemInfos("*", options))
                        {
                            token.ThrowIfCancellationRequested();

                            FileAttributes attrs;
                            try
                            {
                                attrs = info.Attributes;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                continue;
                            }

                            if ((attrs & FileAttributes.ReparsePoint) != 0)
                                continue;

                            ReadOnlySpan<char> relative = info.FullName.AsSpan(_rootPrefixLength);
                            bool isDirectory = (attrs & FileAttributes.Directory) != 0;
                            if (isDirectory && relative.EndsWith('\\'))
                                relative = relative[..^1];

                            if (PathFilter.IsExcluded(relative))
                                continue;

                            _store.Add(relative, isDirectory);

                            if (isDirectory)
                            {
                                Interlocked.Increment(ref _directoryCount);
                                dirs.Push(info.FullName);
                            }
                            else
                            {
                                Interlocked.Increment(ref _fileCount);
                            }
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                    catch (DirectoryNotFoundException)
                    {
                    }
                    catch (IOException)
                    {
                    }
                }

                _state = StateCompleted;
                _completionSource.TrySetResult();
            }
            catch (OperationCanceledException)
            {
                if (_state == StateScanning)
                    _state = StatePaused;
                _completionSource.TrySetCanceled();
                throw;
            }
            catch (Exception ex)
            {
                _state = StateFaulted;
                _completionSource.TrySetException(ex);
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TaskCompletionSource NewCompletionSource()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// 扫描结果列表的只读视图。
    /// </summary>
    public sealed class DiskScanList : IScanResult
    {
        private readonly PooledEntryStore _store;

        internal DiskScanList(PooledEntryStore store)
        {
            _store = store;
        }

        public long Count => _store.Count;

        public IEnumerable<ScanEntry> EnumerateEntries()
        {
            int count = (int)_store.Count;

            for (int i = 0; i < count; i++)
            {
                EntryData entry = _store.GetEntry(i);
                yield return new ScanEntry(_store.GetPathSpan(i).ToString(), entry.IsDirectory);
            }
        }
    }

    internal struct EntryData
    {
        public int Start;
        public int Length;
        public bool IsDirectory;
    }

    internal sealed class PooledEntryStore : IDisposable
    {
        private readonly ArrayPool<char> _charPool = ArrayPool<char>.Shared;
        private readonly ArrayPool<EntryData> _entryPool = ArrayPool<EntryData>.Shared;

        private char[] _charBuffer;
        private EntryData[] _entries;
        private int _charUsed;
        private int _count;
        private bool _disposed;

        public PooledEntryStore(int initialEntryCapacity, int initialCharCapacity)
        {
            _entries = _entryPool.Rent(initialEntryCapacity);
            _charBuffer = _charPool.Rent(initialCharCapacity);
        }

        public long Count
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(ReadOnlySpan<char> path, bool isDirectory)
        {
            int neededCount = _count + 1;
            if (neededCount > _entries.Length)
                GrowEntries(neededCount);

            int neededChars = _charUsed + path.Length;
            if (neededChars > _charBuffer.Length)
                GrowChars(neededChars);

            path.CopyTo(_charBuffer.AsSpan(_charUsed));

            _entries[_count] = new EntryData
            {
                Start = _charUsed,
                Length = path.Length,
                IsDirectory = isDirectory
            };

            _charUsed += path.Length;
            _count++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public EntryData GetEntry(int index) => _entries[index];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<char> GetPathSpan(int index)
        {
            ref EntryData e = ref _entries[index];
            return _charBuffer.AsSpan(e.Start, e.Length);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            _entryPool.Return(_entries, clearArray: false);
            _charPool.Return(_charBuffer, clearArray: false);

            _entries = Array.Empty<EntryData>();
            _charBuffer = Array.Empty<char>();
            _charUsed = 0;
            _count = 0;
        }

        private void GrowEntries(int needed)
        {
            int newSize = _entries.Length * 2;
            if (newSize < needed)
                newSize = needed;

            EntryData[] newArr = _entryPool.Rent(newSize);
            Array.Copy(_entries, 0, newArr, 0, _count);
            _entryPool.Return(_entries, clearArray: false);
            _entries = newArr;
        }

        private void GrowChars(int needed)
        {
            int newSize = _charBuffer.Length * 2;
            if (newSize < needed)
                newSize = needed;

            char[] newArr = _charPool.Rent(newSize);
            _charBuffer.AsSpan(0, _charUsed).CopyTo(newArr);
            _charPool.Return(_charBuffer, clearArray: false);
            _charBuffer = newArr;
        }
    }
}
