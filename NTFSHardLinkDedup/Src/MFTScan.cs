using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace NTFSHardLinkDedup.Src
{

    public sealed class MFTScan : IDisposable
    {
        private const ulong RootFrn = 5;
        private const ulong FrnMask = 0x0000FFFFFFFFFFFFUL;

        private const uint AttributeStandardInformation = 0x10;
        private const uint AttributeAttributeList = 0x20;
        private const uint AttributeFileName = 0x30;
        private const uint AttributeData = 0x80;
        private const uint AttributeReparsePoint = 0xC0;

        private const uint FileAttributeReparsePoint = 0x00000400;

        private readonly char _driveLetter;
        private readonly string _driveRoot;
        private readonly StatsState _stats = new();

        private int _scanStarted;
        private int _scanFinished;
        private int _disposed;

        public MFTScan(char drvletter)
        {
            drvletter = char.ToUpperInvariant(drvletter);

            if (drvletter is < 'A' or > 'Z')
                throw new ArgumentOutOfRangeException(nameof(drvletter), "Drive letter must be A-Z.");

            string root = drvletter + @":\";
            if (!Directory.Exists(root))
                throw new DriveNotFoundException($"Drive '{drvletter}:' does not exist or is not ready.");

            _driveLetter = drvletter;
            _driveRoot = root;
        }

        public event Action<ScanStats>? StatsUpdated;

        public async Task<ScanResult> Scan(Func<bool>? isCancel = null, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            if (Interlocked.Exchange(ref _scanStarted, 1) != 0)
                throw new InvalidOperationException("This MFTScan instance can only scan once.");

            using SafeFileHandle volumeHandle = OpenVolume(_driveLetter);
            VolumeInfo volumeInfo = GetVolumeInfo(volumeHandle, _driveRoot);

            List<Extent> mftExtents = GetMftExtentsFromVolume(volumeHandle, volumeInfo, isCancel, cancellationToken);

            using var statsPumpCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stopwatch = Stopwatch.StartNew();

            Task statsPumpTask = RunStatsPump(
                elapsedProvider: () => stopwatch.Elapsed,
                isCancel: isCancel,
                cancellationToken: statsPumpCts.Token);

            try
            {
                Dictionary<ulong, FileNode> nodes = await Task.Run(
                    () => ReadAndParseMft(volumeHandle, volumeInfo, mftExtents, isCancel, cancellationToken),
                    cancellationToken).ConfigureAwait(false);

                List<ScanEntry> entries = await Task.Run(
                    () => BuildEntries(nodes, isCancel, cancellationToken),
                    cancellationToken).ConfigureAwait(false);

                stopwatch.Stop();
                Interlocked.Exchange(ref _scanFinished, 1);

                ScanStats finalStats = SnapshotStats(
                    elapsed: stopwatch.Elapsed,
                    completed: true,
                    canceled: false);

                InvokeStats(finalStats);
                return new ScanResult(entries, finalStats);
            }
            catch (OperationCanceledException)
            {
                stopwatch.Stop();
                Interlocked.Exchange(ref _scanFinished, 1);

                ScanStats finalStats = SnapshotStats(
                    elapsed: stopwatch.Elapsed,
                    completed: false,
                    canceled: true);

                InvokeStats(finalStats);
                throw;
            }
            finally
            {
                statsPumpCts.Cancel();

                try
                {
                    await statsPumpTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch
                {
                    // 统计回调不应覆盖扫描结果。
                }

                Interlocked.Exchange(ref _scanFinished, 1);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            StatsUpdated = null;
        }

        private void InvokeStats(ScanStats stats)
        {
            try
            {
                StatsUpdated?.Invoke(stats);
            }
            catch
            {
                // 外部 UI 回调异常不影响扫描主流程。
            }
        }

        private Task RunStatsPump(
            Func<TimeSpan> elapsedProvider,
            Func<bool>? isCancel,
            CancellationToken cancellationToken)
        {
            return Task.Run(async () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    InvokeStats(SnapshotStats(
                        elapsed: elapsedProvider(),
                        completed: Volatile.Read(ref _scanFinished) != 0,
                        canceled: IsCanceled(isCancel)));

                    try
                    {
                        await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (Volatile.Read(ref _scanFinished) != 0)
                        break;
                }
            }, CancellationToken.None);
        }

        private Dictionary<ulong, FileNode> ReadAndParseMft(
            SafeFileHandle volumeHandle,
            VolumeInfo volumeInfo,
            List<Extent> mftExtents,
            Func<bool>? isCancel,
            CancellationToken cancellationToken)
        {
            ThrowIfCanceled(isCancel, cancellationToken);

            int recordSize = checked((int)volumeInfo.BytesPerFileRecordSegment);
            int bytesPerCluster = checked((int)volumeInfo.BytesPerCluster);
            int bytesPerSector = checked((int)volumeInfo.BytesPerSector);

            if (recordSize <= 0 || bytesPerCluster <= 0 || bytesPerSector <= 0)
                throw new InvalidOperationException("Invalid NTFS geometry.");

            long mftBytesRemaining = volumeInfo.MftValidDataLength;
            long mftStreamOffset = 0;

            int chunkSize = Math.Max(4 * 1024 * 1024, recordSize * 1024);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize + recordSize);
            int carryBytes = 0;

            try
            {
                int estimatedNodes = (int)Math.Clamp(
                    volumeInfo.MftValidDataLength / recordSize,
                    1024L,
                    8_000_000L);
                var nodes = new Dictionary<ulong, FileNode>(estimatedNodes);

                foreach (Extent extent in mftExtents)
                {
                    ThrowIfCanceled(isCancel, cancellationToken);

                    if (mftBytesRemaining <= 0)
                        break;

                    long clusters = extent.NextVcn - extent.StartVcn;
                    if (clusters <= 0)
                        continue;

                    long extentBytes = clusters * volumeInfo.BytesPerCluster;
                    if (extentBytes > mftBytesRemaining)
                        extentBytes = mftBytesRemaining;

                    if (extent.Lcn < 0)
                    {
                        mftStreamOffset += extentBytes;
                        mftBytesRemaining -= extentBytes;
                        carryBytes = 0;
                        continue;
                    }

                    long extentVolumeOffset = extent.Lcn * volumeInfo.BytesPerCluster;
                    long extentRead = 0;

                    while (extentRead < extentBytes)
                    {
                        ThrowIfCanceled(isCancel, cancellationToken);

                        int desired = (int)Math.Min(chunkSize, extentBytes - extentRead);
                        int read = RandomAccess.Read(
                            volumeHandle,
                            buffer.AsSpan(carryBytes, desired),
                            extentVolumeOffset + extentRead);

                        if (read <= 0)
                            throw new IOException("Unexpected EOF while reading raw $MFT extents.");

                        int totalBytes = carryBytes + read;
                        int parseableBytes = (totalBytes / recordSize) * recordSize;

                        for (int recordOffset = 0; recordOffset < parseableBytes; recordOffset += recordSize)
                        {
                            ulong frn = (ulong)((mftStreamOffset + recordOffset) / recordSize);

                            try
                            {
                                if (TryParseFileRecord(
                                    buffer.AsSpan(recordOffset, recordSize),
                                    bytesPerSector,
                                    frn,
                                    out ParsedRecord parsed))
                                {
                                    if (!nodes.TryGetValue(parsed.BaseFrn, out FileNode? fileNode))
                                    {
                                        fileNode = new FileNode(parsed.BaseFrn, parsed.IsDirectory, parsed.IsReparse);
                                        nodes.Add(parsed.BaseFrn, fileNode);

                                        Interlocked.Increment(ref _stats.RawNodeCount);
                                        if (parsed.IsDirectory)
                                            Interlocked.Increment(ref _stats.DirectoryCount);
                                        else
                                            Interlocked.Increment(ref _stats.FileCount);
                                    }
                                    else
                                    {
                                        if (parsed.IsDirectory)
                                            fileNode.IsDirectory = true;
                                        if (parsed.IsReparse)
                                            fileNode.IsReparse = true;
                                    }

                                    for (int i = 0; i < parsed.Links.Count; i++)
                                    {
                                        LinkName link = parsed.Links.Get(i);
                                        fileNode.AddLinkIfNotExists(link.ParentFrn, link.Name);
                                    }
                                }
                            }
                            catch
                            {
                                // 单条损坏记录不应中止整盘扫描。
                            }
                        }

                        carryBytes = totalBytes - parseableBytes;
                        if (carryBytes > 0)
                            Buffer.BlockCopy(buffer, parseableBytes, buffer, 0, carryBytes);

                        mftStreamOffset += parseableBytes;
                        extentRead += read;
                    }

                    mftBytesRemaining -= extentBytes;
                }

                long parentMissing = 0;
                foreach (FileNode n in nodes.Values)
                {
                    bool hasAnyReachableParent = false;

                    for (int i = 0; i < n.LinkCount; i++)
                    {
                        LinkName link = n.GetLink(i);

                        if (link.ParentFrn == 0 || link.ParentFrn == RootFrn || nodes.ContainsKey(link.ParentFrn))
                        {
                            hasAnyReachableParent = true;
                            break;
                        }
                    }

                    if (!hasAnyReachableParent && n.LinkCount > 0 && n.Frn != RootFrn)
                        parentMissing++;
                }

                Interlocked.Exchange(ref _stats.ParentMissingCount, parentMissing);
                return nodes;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static bool TryParseFileRecord(
            Span<byte> record,
            int bytesPerSector,
            ulong frn,
            out ParsedRecord parsed)
        {
            parsed = default;

            if (record.Length < 64)
                return false;

            if (!ApplyFixup(record, bytesPerSector))
                return false;

            if (ReadUInt32(record, 0) != 0x454C4946) // "FILE"
                return false;

            ushort flags = ReadUInt16(record, 22);
            if ((flags & 0x0001) == 0)
                return false;

            ushort firstAttrOffset = ReadUInt16(record, 20);
            uint bytesInUse = ReadUInt32(record, 24);
            ulong baseFileRef = NormalizeFrn(ReadUInt64(record, 32));

            if (bytesInUse == 0 || bytesInUse > record.Length)
                bytesInUse = (uint)record.Length;

            if (firstAttrOffset >= bytesInUse || firstAttrOffset < 24)
                return false;

            bool isDirectory = (flags & 0x0002) != 0;
            bool isReparse = false;
            ulong baseFrn = baseFileRef == 0 ? frn : baseFileRef;

            ParsedLinks links = default;
            int offset = firstAttrOffset;
            int limit = (int)bytesInUse;

            while (offset < limit)
            {
                if (!TryReadAttributeHeader(record, offset, limit, out AttributeHeader header))
                    break;

                if (header.Type == AttributeStandardInformation && !header.NonResident &&
                    header.ValueLength >= 48)
                {
                    uint fileAttributes = ReadUInt32(record, header.ValuePosition + 32);
                    if ((fileAttributes & FileAttributeReparsePoint) != 0)
                        isReparse = true;
                }
                else if (header.Type == AttributeReparsePoint)
                {
                    isReparse = true;
                }
                else if (header.Type == AttributeFileName && !header.NonResident)
                {
                    if (header.ValueLength >= 66)
                    {
                        int valuePos = header.ValuePosition;
                        ulong parentRef = NormalizeFrn(ReadUInt64(record, valuePos));
                        byte nameLengthChars = record[valuePos + 64];
                        byte nameNamespace = record[valuePos + 65];

                        if (nameNamespace != 2)
                        {
                            int nameBytes = nameLengthChars * 2;
                            int namePos = valuePos + 66;

                            if (namePos + nameBytes <= valuePos + header.ValueLength &&
                                namePos + nameBytes <= record.Length)
                            {
                                string name = Encoding.Unicode.GetString(record.Slice(namePos, nameBytes));

                                if (!string.IsNullOrEmpty(name))
                                    links.AddIfNotExists(parentRef, name);
                            }
                        }
                    }
                }

                offset += header.Length;
            }

            if (links.Count == 0)
                return false;

            parsed = new ParsedRecord(baseFrn, isDirectory, isReparse, links);
            return true;
        }

        private readonly record struct AttributeHeader(
            uint Type,
            int Offset,
            int Length,
            bool NonResident,
            byte NameLength,
            int ValueLength,
            int ValuePosition,
            long StartingVcn,
            int RunListOffset,
            int RunListLength,
            long DataSize);

        private static bool TryReadAttributeHeader(
            ReadOnlySpan<byte> record,
            int offset,
            int limit,
            out AttributeHeader header)
        {
            header = default;

            if (offset < 0 || limit > record.Length || offset + 24 > limit)
                return false;

            uint type = ReadUInt32(record, offset);
            if (type == 0xFFFFFFFF)
                return false;

            uint lengthRaw = ReadUInt32(record, offset + 4);
            if (lengthRaw > int.MaxValue)
                return false;

            int length = (int)lengthRaw;
            if (length < 24 || offset + length > limit)
                return false;

            byte nonResident = record[offset + 8];
            byte nameLength = record[offset + 9];

            if (nonResident == 0)
            {
                uint valueLengthRaw = ReadUInt32(record, offset + 16);
                if (valueLengthRaw > int.MaxValue)
                    return false;

                int valueLength = (int)valueLengthRaw;
                ushort valueOffset = ReadUInt16(record, offset + 20);
                if (valueOffset < 24 || valueOffset + valueLength > length)
                    return false;

                header = new AttributeHeader(
                    Type: type,
                    Offset: offset,
                    Length: length,
                    NonResident: false,
                    NameLength: nameLength,
                    ValueLength: valueLength,
                    ValuePosition: offset + valueOffset,
                    StartingVcn: 0,
                    RunListOffset: 0,
                    RunListLength: 0,
                    DataSize: valueLength);
                return true;
            }

            if (length < 64)
                return false;

            long startingVcn = ReadInt64(record, offset + 16);
            ushort runOffset = ReadUInt16(record, offset + 32);
            long dataSize = ReadInt64(record, offset + 48);

            if (runOffset < 64 || runOffset >= length)
                return false;

            header = new AttributeHeader(
                Type: type,
                Offset: offset,
                Length: length,
                NonResident: true,
                NameLength: nameLength,
                ValueLength: 0,
                ValuePosition: 0,
                StartingVcn: startingVcn,
                RunListOffset: offset + runOffset,
                RunListLength: length - runOffset,
                DataSize: dataSize);
            return true;
        }

        private static bool ApplyFixup(Span<byte> record, int bytesPerSector)
        {
            if (record.Length < 8)
                return false;

            ushort usaOffset = ReadUInt16(record, 4);
            ushort usaCount = ReadUInt16(record, 6);

            if (usaCount == 0 || usaOffset < 8 || usaOffset + usaCount * 2 > record.Length)
                return false;

            ushort sequenceNumber = ReadUInt16(record, usaOffset);

            for (int i = 1; i < usaCount; i++)
            {
                int sectorEnd = i * bytesPerSector - 2;
                if (sectorEnd < 0 || sectorEnd + 2 > record.Length)
                    return false;

                ushort current = ReadUInt16(record, sectorEnd);
                if (current != sequenceNumber)
                    return false;

                ushort replacement = ReadUInt16(record, usaOffset + i * 2);
                WriteUInt16(record, sectorEnd, replacement);
            }

            return true;
        }

        private struct ParsedLinks
        {
            private bool _hasFirst;
            private LinkName _first;
            private List<LinkName>? _more;

            public readonly int Count => !_hasFirst ? 0 : (_more is null ? 1 : 1 + _more.Count);

            public readonly LinkName Get(int index)
            {
                if (!_hasFirst || index < 0)
                    throw new ArgumentOutOfRangeException(nameof(index));

                if (index == 0)
                    return _first;

                if (_more is null)
                    throw new ArgumentOutOfRangeException(nameof(index));

                return CollectionsMarshal.AsSpan(_more)[index - 1];
            }

            public void AddIfNotExists(ulong parentFrn, string name)
            {
                if (!_hasFirst)
                {
                    _first = new LinkName(parentFrn, name);
                    _hasFirst = true;
                    return;
                }

                if (_first.ParentFrn == parentFrn &&
                    string.Equals(_first.Name, name, StringComparison.Ordinal))
                {
                    return;
                }

                if (_more is null)
                {
                    _more = [new LinkName(parentFrn, name)];
                    return;
                }

                for (int i = 0; i < _more.Count; i++)
                {
                    LinkName existing = _more[i];
                    if (existing.ParentFrn == parentFrn &&
                        string.Equals(existing.Name, name, StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                _more.Add(new LinkName(parentFrn, name));
            }
        }

        private List<ScanEntry> BuildEntries(
            Dictionary<ulong, FileNode> nodes,
            Func<bool>? isCancel,
            CancellationToken cancellationToken)
        {
            ThrowIfCanceled(isCancel, cancellationToken);

            var pathBuilder = new PathBuilder(nodes);
            var results = new List<ScanEntry>(nodes.Count);

            foreach (FileNode node in nodes.Values)
            {
                ThrowIfCanceled(isCancel, cancellationToken);

                if (node.Frn == RootFrn || node.IsReparse)
                    continue;

                for (int i = 0; i < node.LinkCount; i++)
                {
                    ThrowIfCanceled(isCancel, cancellationToken);

                    string path = pathBuilder.GetRelativePath(node.Frn, i);
                    if (path.Length == 0)
                    {
                        Interlocked.Increment(ref _stats.NoPathCount);
                        continue;
                    }

                    if (PathFilter.IsExcluded(path))
                    {
                        Interlocked.Increment(ref _stats.FilteredCount);
                        continue;
                    }

                    results.Add(new ScanEntry(path, node.IsDirectory));
                    Interlocked.Increment(ref _stats.ReturnedCount);

                    if (node.IsDirectory)
                        Interlocked.Increment(ref _stats.ReturnedDirectoryCount);
                    else
                        Interlocked.Increment(ref _stats.ReturnedFileCount);
                }
            }

            return results;
        }

        private ScanStats SnapshotStats(TimeSpan elapsed, bool completed, bool canceled)
        {
            return new ScanStats(
                RawNodeCount: Volatile.Read(ref _stats.RawNodeCount),
                FileCount: Volatile.Read(ref _stats.FileCount),
                DirectoryCount: Volatile.Read(ref _stats.DirectoryCount),
                ParentMissingCount: Volatile.Read(ref _stats.ParentMissingCount),
                ReturnedCount: Volatile.Read(ref _stats.ReturnedCount),
                ReturnedFileCount: Volatile.Read(ref _stats.ReturnedFileCount),
                ReturnedDirectoryCount: Volatile.Read(ref _stats.ReturnedDirectoryCount),
                FilteredCount: Volatile.Read(ref _stats.FilteredCount),
                NoPathCount: Volatile.Read(ref _stats.NoPathCount),
                Canceled: canceled,
                Completed: completed,
                Elapsed: elapsed);
        }

        private static VolumeInfo GetVolumeInfo(SafeFileHandle volumeHandle, string driveRoot)
        {
            int outSize = Marshal.SizeOf<NTFS_VOLUME_DATA_BUFFER>();
            IntPtr outPtr = Marshal.AllocHGlobal(outSize);

            try
            {
                bool ok = NativeMethods.DeviceIoControl(
                    volumeHandle,
                    NativeMethods.FSCTL_GET_NTFS_VOLUME_DATA,
                    IntPtr.Zero,
                    0,
                    outPtr,
                    outSize,
                    out _,
                    IntPtr.Zero);

                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException(
                        $"Drive '{driveRoot}' is not accessible as NTFS volume, or FSCTL_GET_NTFS_VOLUME_DATA failed. Win32={err}");
                }

                NTFS_VOLUME_DATA_BUFFER d = Marshal.PtrToStructure<NTFS_VOLUME_DATA_BUFFER>(outPtr);
                return new VolumeInfo(
                    BytesPerSector: d.BytesPerSector,
                    BytesPerCluster: d.BytesPerCluster,
                    BytesPerFileRecordSegment: d.BytesPerFileRecordSegment,
                    MftValidDataLength: d.MftValidDataLength,
                    MftStartLcn: d.MftStartLcn);
            }
            finally
            {
                Marshal.FreeHGlobal(outPtr);
            }
        }

        private static List<Extent> GetMftExtentsFromVolume(
            SafeFileHandle volumeHandle,
            VolumeInfo volumeInfo,
            Func<bool>? isCancel,
            CancellationToken cancellationToken)
        {
            ThrowIfCanceled(isCancel, cancellationToken);

            int bytesPerSector = checked((int)volumeInfo.BytesPerSector);
            int bytesPerCluster = checked((int)volumeInfo.BytesPerCluster);
            int recordSize = checked((int)volumeInfo.BytesPerFileRecordSegment);
            long firstRecordOffset = volumeInfo.MftStartLcn * volumeInfo.BytesPerCluster;

            byte[] baseRecord = new byte[recordSize];
            int read = RandomAccess.Read(volumeHandle, baseRecord, firstRecordOffset);
            if (read != recordSize)
                throw new IOException("Failed to read first $MFT record from volume.");

            if (!ApplyFixup(baseRecord, bytesPerSector))
                throw new InvalidOperationException("Failed to apply fixup to $MFT record.");
            if (ReadUInt32(baseRecord, 0) != 0x454C4946)
                throw new InvalidOperationException("Invalid $MFT file record signature.");

            var fragments = new Dictionary<long, List<Extent>>();
            AttributeHeader? attributeListHeader = null;

            ushort firstAttrOffset = ReadUInt16(baseRecord, 20);
            uint bytesInUse = ReadUInt32(baseRecord, 24);
            if (bytesInUse == 0 || bytesInUse > baseRecord.Length)
                bytesInUse = (uint)baseRecord.Length;

            int offset = firstAttrOffset;
            int limit = (int)bytesInUse;

            while (offset < limit)
            {
                if (!TryReadAttributeHeader(baseRecord, offset, limit, out AttributeHeader header))
                    break;

                if (header.Type == AttributeData && header.NameLength == 0 && header.NonResident)
                {
                    List<Extent> extents = ParseRunlist(
                        baseRecord.AsSpan(header.RunListOffset, header.RunListLength),
                        header.StartingVcn);

                    if (!fragments.ContainsKey(header.StartingVcn))
                        fragments.Add(header.StartingVcn, extents);
                }
                else if (header.Type == AttributeAttributeList && attributeListHeader is null)
                {
                    attributeListHeader = header;
                }

                offset += header.Length;
            }

            if (attributeListHeader is not null)
            {
                byte[] attributeList = ReadAttributeList(
                    volumeHandle,
                    baseRecord,
                    attributeListHeader.Value,
                    bytesPerCluster,
                    isCancel,
                    cancellationToken);

                foreach (var entry in ParseAttributeListEntries(attributeList))
                {
                    ThrowIfCanceled(isCancel, cancellationToken);

                    ulong fileReference = entry.FileReference;
                    long lowestVcn = entry.LowestVcn;

                    if (lowestVcn < 0)
                        continue;

                    byte[] extensionRecord = ReadFileRecordByFrn(volumeHandle, fileReference, recordSize);
                    if (!ApplyFixup(extensionRecord, bytesPerSector))
                        continue;
                    if (ReadUInt32(extensionRecord, 0) != 0x454C4946)
                        continue;

                    ushort extFirstAttr = ReadUInt16(extensionRecord, 20);
                    uint extBytesInUse = ReadUInt32(extensionRecord, 24);
                    if (extBytesInUse == 0 || extBytesInUse > extensionRecord.Length)
                        extBytesInUse = (uint)extensionRecord.Length;

                    int extOffset = extFirstAttr;
                    int extLimit = (int)extBytesInUse;

                    while (extOffset < extLimit)
                    {
                        if (!TryReadAttributeHeader(extensionRecord, extOffset, extLimit, out AttributeHeader header))
                            break;

                        if (header.Type == AttributeData && header.NameLength == 0 && header.NonResident)
                        {
                            List<Extent> extents = ParseRunlist(
                                extensionRecord.AsSpan(header.RunListOffset, header.RunListLength),
                                header.StartingVcn);

                            if (!fragments.ContainsKey(header.StartingVcn))
                                fragments.Add(header.StartingVcn, extents);
                        }

                        extOffset += header.Length;
                    }
                }
            }

            if (fragments.Count == 0)
                throw new InvalidOperationException("Failed to find unnamed non-resident DATA attribute for $MFT.");

            var allExtents = fragments
                .OrderBy(static pair => pair.Key)
                .SelectMany(static pair => pair.Value)
                .OrderBy(static extent => extent.StartVcn)
                .ToList();

            var merged = new List<Extent>(allExtents.Count);
            long expectedVcn = 0;

            foreach (Extent extent in allExtents)
            {
                if (extent.NextVcn <= expectedVcn)
                    continue;

                if (extent.StartVcn < expectedVcn)
                    continue;

                if (extent.StartVcn > expectedVcn)
                    throw new InvalidOperationException("Found a gap in the $MFT extent list.");

                merged.Add(extent);
                expectedVcn = extent.NextVcn;
            }

            if (merged.Count == 0)
                throw new InvalidOperationException("Failed to build a usable $MFT extent list.");

            if (merged[0].StartVcn != 0)
                throw new InvalidOperationException("$MFT extent list does not start at VCN 0.");

            return merged;
        }

        private static byte[] ReadAttributeList(
            SafeFileHandle volumeHandle,
            byte[] baseRecord,
            AttributeHeader header,
            int bytesPerCluster,
            Func<bool>? isCancel,
            CancellationToken cancellationToken)
        {
            if (!header.NonResident)
            {
                if (header.ValueLength <= 0 || header.ValueLength > 16 * 1024 * 1024)
                    throw new InvalidDataException("Invalid resident ATTRIBUTE_LIST length.");

                return baseRecord.AsSpan(header.ValuePosition, header.ValueLength).ToArray();
            }

            if (header.DataSize <= 0 || header.DataSize > 16 * 1024 * 1024)
                throw new InvalidDataException("Invalid non-resident ATTRIBUTE_LIST length.");

            List<Extent> extents = ParseRunlist(
                baseRecord.AsSpan(header.RunListOffset, header.RunListLength),
                header.StartingVcn);

            return ReadExtentData(
                volumeHandle,
                extents,
                bytesPerCluster,
                header.DataSize,
                isCancel,
                cancellationToken);
        }

        private static byte[] ReadExtentData(
            SafeFileHandle volumeHandle,
            List<Extent> extents,
            int bytesPerCluster,
            long dataSize,
            Func<bool>? isCancel,
            CancellationToken cancellationToken)
        {
            if (dataSize <= 0 || dataSize > int.MaxValue)
                throw new InvalidDataException("Invalid attribute data length.");

            byte[] data = new byte[(int)dataSize];
            long filled = 0;

            foreach (Extent extent in extents.OrderBy(static extent => extent.StartVcn))
            {
                ThrowIfCanceled(isCancel, cancellationToken);

                long logicalStart = extent.StartVcn * bytesPerCluster;
                long extentBytes = (extent.NextVcn - extent.StartVcn) * bytesPerCluster;
                long logicalEnd = logicalStart + extentBytes;

                if (logicalStart >= dataSize)
                    break;
                if (logicalEnd <= filled)
                    continue;

                long copyStart = Math.Max(filled, logicalStart);
                long copyEnd = Math.Min(dataSize, logicalEnd);
                int length = checked((int)(copyEnd - copyStart));

                if (extent.Lcn < 0)
                {
                    data.AsSpan((int)copyStart, length).Clear();
                }
                else
                {
                    long physicalOffset = extent.Lcn * bytesPerCluster + (copyStart - logicalStart);
                    int totalRead = 0;

                    while (totalRead < length)
                    {
                        int read = RandomAccess.Read(
                            volumeHandle,
                            data.AsSpan((int)copyStart + totalRead, length - totalRead),
                            physicalOffset + totalRead);

                        if (read <= 0)
                            throw new IOException("Unexpected EOF while reading attribute data.");

                        totalRead += read;
                    }
                }

                filled = copyEnd;
                if (filled >= dataSize)
                    break;
            }

            if (filled < dataSize)
                throw new InvalidDataException("Attribute data is shorter than declared size.");

            return data;
        }

        private static IEnumerable<(ulong FileReference, long LowestVcn)> ParseAttributeListEntries(ReadOnlySpan<byte> data)
        {
            var result = new List<(ulong FileReference, long LowestVcn)>();
            int pos = 0;

            while (pos + 24 <= data.Length)
            {
                uint type = ReadUInt32(data, pos);
                if (type == 0xFFFFFFFF)
                    break;

                ushort length = ReadUInt16(data, pos + 4);
                if (length < 26 || pos + length > data.Length)
                    break;

                byte nameLength = data[pos + 6];
                long lowestVcn = ReadInt64(data, pos + 8);
                ulong fileReference = ReadUInt64(data, pos + 16);

                if (type == AttributeData && nameLength == 0 && NormalizeFrn(fileReference) != 0)
                    result.Add((fileReference, lowestVcn));

                pos += length;
            }

            return result;
        }

        private static byte[] ReadFileRecordByFrn(SafeFileHandle volumeHandle, ulong frn, int recordSize)
        {
            int outSize = 12 + recordSize;
            IntPtr inputPtr = Marshal.AllocHGlobal(8);
            IntPtr outputPtr = Marshal.AllocHGlobal(outSize);

            try
            {
                Marshal.WriteInt64(inputPtr, 0, (long)frn);

                bool ok = NativeMethods.DeviceIoControl(
                    volumeHandle,
                    NativeMethods.FSCTL_GET_NTFS_FILE_RECORD,
                    inputPtr,
                    8,
                    outputPtr,
                    outSize,
                    out _,
                    IntPtr.Zero);

                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, $"FSCTL_GET_NTFS_FILE_RECORD failed for FRN {frn}. Win32={err}");
                }

                int actualLength = Marshal.ReadInt32(outputPtr, 8);
                if (actualLength < recordSize)
                    throw new InvalidDataException($"File record for FRN {frn} is too short.");

                byte[] record = new byte[recordSize];
                Marshal.Copy(IntPtr.Add(outputPtr, 12), record, 0, recordSize);
                return record;
            }
            finally
            {
                Marshal.FreeHGlobal(inputPtr);
                Marshal.FreeHGlobal(outputPtr);
            }
        }

        private static List<Extent> ParseRunlist(ReadOnlySpan<byte> runlist, long startVcn = 0)
        {
            var extents = new List<Extent>(128);

            long currentLcn = 0;
            long currentVcn = startVcn;
            int pos = 0;

            while (pos < runlist.Length)
            {
                byte header = runlist[pos++];
                if (header == 0)
                    break;

                int lenSize = header & 0x0F;
                int offSize = (header >> 4) & 0x0F;

                if (lenSize == 0 || pos + lenSize + offSize > runlist.Length)
                    throw new InvalidOperationException("Invalid runlist.");

                long runLength = 0;
                for (int i = 0; i < lenSize; i++)
                    runLength |= (long)runlist[pos + i] << (8 * i);
                pos += lenSize;

                long runOffset = 0;
                if (offSize > 0)
                {
                    long temp = 0;
                    for (int i = 0; i < offSize; i++)
                        temp |= (long)runlist[pos + i] << (8 * i);

                    if (offSize < 8)
                    {
                        long signBit = 1L << (offSize * 8 - 1);
                        if ((temp & signBit) != 0)
                            temp |= -1L << (offSize * 8);
                    }

                    runOffset = temp;
                }
                pos += offSize;

                long nextVcn = currentVcn + runLength;

                if (runLength == 0)
                {
                    currentVcn = nextVcn;
                    continue;
                }

                if (offSize == 0)
                {
                    extents.Add(new Extent(currentVcn, nextVcn, -1));
                }
                else
                {
                    currentLcn += runOffset;
                    extents.Add(new Extent(currentVcn, nextVcn, currentLcn));
                }

                currentVcn = nextVcn;
            }

            return extents;
        }

        private static SafeFileHandle OpenVolume(char driveLetter)
        {
            string volumePath = @"\\.\" + driveLetter + ":";

            SafeFileHandle handle = NativeMethods.CreateFile(
                volumePath,
                NativeMethods.GENERIC_READ,
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE | NativeMethods.FILE_SHARE_DELETE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to open volume {volumePath}");

            return handle;
        }

        private sealed class PathBuilder
        {
            private readonly Dictionary<ulong, FileNode> _nodes;
            private readonly Dictionary<ulong, string> _dirPathCache = new();
            private readonly HashSet<ulong> _visiting = new();

            public PathBuilder(Dictionary<ulong, FileNode> nodes)
            {
                _nodes = nodes;
                _dirPathCache[RootFrn] = string.Empty;
            }

            public string GetRelativePath(ulong frn, int linkIndex)
            {
                frn = NormalizeFrn(frn);

                if (frn == RootFrn)
                    return string.Empty;

                if (!_nodes.TryGetValue(frn, out FileNode? node))
                    return string.Empty;
                if (node.IsReparse)
                    return string.Empty;

                LinkName link = node.GetLink(linkIndex);
                string parentPath = GetDirectoryRelativePath(link.ParentFrn, 0);

                if (parentPath.Length == 0)
                    return link.ParentFrn == RootFrn ? link.Name : string.Empty;

                return string.Concat(parentPath, "\\", link.Name);
            }

            private string GetDirectoryRelativePath(ulong dirFrn, int depth)
            {
                if (depth > 2048)
                    return string.Empty;

                dirFrn = NormalizeFrn(dirFrn);

                if (dirFrn == 0 || dirFrn == RootFrn)
                    return string.Empty;

                if (_dirPathCache.TryGetValue(dirFrn, out string? cached))
                    return cached;

                if (!_nodes.TryGetValue(dirFrn, out FileNode? dirNode))
                    return string.Empty;
                if (!dirNode.IsDirectory || dirNode.IsReparse)
                    return string.Empty;

                if (!_visiting.Add(dirFrn))
                    return string.Empty;

                try
                {
                    for (int i = 0; i < dirNode.LinkCount; i++)
                    {
                        LinkName dirLink = dirNode.GetLink(i);

                        if (dirLink.ParentFrn == dirFrn)
                            continue;

                        string result;
                        if (dirLink.ParentFrn == RootFrn)
                        {
                            result = dirLink.Name;
                        }
                        else
                        {
                            string parent = GetDirectoryRelativePath(dirLink.ParentFrn, depth + 1);
                            if (parent.Length == 0)
                                continue;

                            result = string.Concat(parent, "\\", dirLink.Name);
                        }

                        _dirPathCache[dirFrn] = result;
                        return result;
                    }

                    _dirPathCache[dirFrn] = string.Empty;
                    return string.Empty;
                }
                finally
                {
                    _visiting.Remove(dirFrn);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(MFTScan));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong NormalizeFrn(ulong frn) => frn & FrnMask;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsCanceled(Func<bool>? isCancel)
        {
            return isCancel != null && isCancel();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ThrowIfCanceled(Func<bool>? isCancel, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (isCancel != null && isCancel())
                throw new OperationCanceledException("Scan canceled by external bool callback.");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ushort ReadUInt16(ReadOnlySpan<byte> span, int offset)
            => (ushort)(span[offset] | (span[offset + 1] << 8));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ReadUInt32(ReadOnlySpan<byte> span, int offset)
            => (uint)(span[offset]
                | (span[offset + 1] << 8)
                | (span[offset + 2] << 16)
                | (span[offset + 3] << 24));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long ReadInt64(ReadOnlySpan<byte> span, int offset)
            => (long)ReadUInt64(span, offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong ReadUInt64(ReadOnlySpan<byte> span, int offset)
            => (ulong)ReadUInt32(span, offset) | ((ulong)ReadUInt32(span, offset + 4) << 32);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteUInt16(Span<byte> span, int offset, ushort value)
        {
            span[offset] = (byte)value;
            span[offset + 1] = (byte)(value >> 8);
        }

        private sealed class StatsState
        {
            public long RawNodeCount;
            public long FileCount;
            public long DirectoryCount;
            public long ParentMissingCount;
            public long ReturnedCount;
            public long ReturnedFileCount;
            public long ReturnedDirectoryCount;
            public long FilteredCount;
            public long NoPathCount;
        }

        private readonly record struct VolumeInfo(
            uint BytesPerSector,
            uint BytesPerCluster,
            uint BytesPerFileRecordSegment,
            long MftValidDataLength,
            long MftStartLcn);

        private readonly record struct Extent(long StartVcn, long NextVcn, long Lcn);

        private readonly record struct ParsedRecord(
            ulong BaseFrn,
            bool IsDirectory,
            bool IsReparse,
            ParsedLinks Links);

        private readonly record struct LinkName(ulong ParentFrn, string Name);

        private sealed class FileNode(ulong frn, bool isDirectory, bool isReparse)
        {
            public ulong Frn { get; } = frn;
            public bool IsDirectory { get; set; } = isDirectory;
            public bool IsReparse { get; set; } = isReparse;

            private bool _hasFirst;
            private LinkName _first;
            private List<LinkName>? _more;

            public int LinkCount => !_hasFirst ? 0 : (_more is null ? 1 : 1 + _more.Count);

            public LinkName GetLink(int index)
            {
                if (!_hasFirst)
                    throw new ArgumentOutOfRangeException(nameof(index));

                if (index == 0)
                    return _first;

                if (_more is null)
                    throw new ArgumentOutOfRangeException(nameof(index));

                return CollectionsMarshal.AsSpan(_more)[index - 1];
            }

            public void AddLinkIfNotExists(ulong parentFrn, string name)
            {
                if (!_hasFirst)
                {
                    _first = new LinkName(parentFrn, name);
                    _hasFirst = true;
                    return;
                }

                if (_first.ParentFrn == parentFrn &&
                    string.Equals(_first.Name, name, StringComparison.Ordinal))
                {
                    return;
                }

                if (_more is null)
                {
                    _more = [new LinkName(parentFrn, name)];
                    return;
                }

                for (int i = 0; i < _more.Count; i++)
                {
                    LinkName existing = _more[i];
                    if (existing.ParentFrn == parentFrn &&
                        string.Equals(existing.Name, name, StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                _more.Add(new LinkName(parentFrn, name));
            }
        }

        private static class NativeMethods
        {
            public const uint GENERIC_READ = 0x80000000;
            public const uint FILE_SHARE_READ = 0x00000001;
            public const uint FILE_SHARE_WRITE = 0x00000002;
            public const uint FILE_SHARE_DELETE = 0x00000004;
            public const uint OPEN_EXISTING = 3;

            public const uint FSCTL_GET_NTFS_VOLUME_DATA = 0x00090064;
            public const uint FSCTL_GET_NTFS_FILE_RECORD = 0x00090068;

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern SafeFileHandle CreateFile(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool DeviceIoControl(
                SafeFileHandle hDevice,
                uint dwIoControlCode,
                IntPtr lpInBuffer,
                int nInBufferSize,
                IntPtr lpOutBuffer,
                int nOutBufferSize,
                out int lpBytesReturned,
                IntPtr lpOverlapped);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NTFS_VOLUME_DATA_BUFFER
        {
            public long VolumeSerialNumber;
            public long NumberSectors;
            public long TotalClusters;
            public long FreeClusters;
            public long TotalReserved;
            public uint BytesPerSector;
            public uint BytesPerCluster;
            public uint BytesPerFileRecordSegment;
            public uint ClustersPerFileRecordSegment;
            public long MftValidDataLength;
            public long MftStartLcn;
            public long Mft2StartLcn;
            public long MftZoneStart;
            public long MftZoneEnd;
        }
    }

    public sealed record ScanStats(
        long RawNodeCount,
        long FileCount,
        long DirectoryCount,
        long ParentMissingCount,
        long ReturnedCount,
        long ReturnedFileCount,
        long ReturnedDirectoryCount,
        long FilteredCount,
        long NoPathCount,
        bool Canceled,
        bool Completed,
        TimeSpan Elapsed);

    public sealed class ScanResult(List<ScanEntry> entries, ScanStats stats) : IScanResult
    {
        public List<ScanEntry> Entries { get; } = entries;
        public ScanStats Stats { get; } = stats;
        public long Count => Entries.Count;
        public IEnumerable<ScanEntry> EnumerateEntries() => Entries;
    }
}
