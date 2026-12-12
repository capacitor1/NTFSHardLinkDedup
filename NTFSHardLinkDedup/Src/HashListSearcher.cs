using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace NTFSHardLinkDedup.Src
{
    public sealed class HashListSearcher(
        string sourcePath,
        HashListSearcher.HashListInfo info,
        HashListSearcher.EntryRecord[] entries,
        HashListSearcher.PathRef[] paths,
        int[] pathEntryIds,
        FrozenDictionary<Hash256, int> hashToEntryId,
        byte[] fileBytes)
    {
        private readonly byte[] _fileBytes = fileBytes;/// <summary>Internal lightweight reference into _fileBytes for a UTF-16 path.</summary>
        public readonly struct PathRef(int byteOffset, int byteLength)
        {
            public readonly int ByteOffset = byteOffset;
            public readonly int ByteLength = byteLength;

            public ReadOnlySpan<char> GetSpan(byte[] fileBytes) =>
                MemoryMarshal.Cast<byte, char>(fileBytes.AsSpan(ByteOffset, ByteLength));
        }

        /// <summary>Zero-copy hash+path pair.</summary>
        public readonly struct HashPathPair(Hash256 hash, int pathByteOffset, int pathByteLength, ulong size, byte[] fileBytes)
        {
            public readonly Hash256 Hash = hash;
            public readonly ulong Size = size;
            private readonly int _pathByteOffset = pathByteOffset;
            private readonly int _pathByteLength = pathByteLength;
            private readonly byte[] _fileBytes = fileBytes;

            public ReadOnlySpan<char> Path =>
                _pathByteLength > 0
                    ? MemoryMarshal.Cast<byte, char>(_fileBytes.AsSpan(_pathByteOffset, _pathByteLength))
                    : default;
        }

        public readonly struct HashListInfo(int hashCount, int fileCount)
        {
            public readonly int HashCount = hashCount;
            public readonly int FileCount = fileCount;
        }

        public readonly struct EntryRecord(Hash256 hash, ulong size, int pathStartIndex, int pathCount)
        {
            public readonly Hash256 Hash = hash;
            public readonly ulong Size = size;
            public readonly int PathStartIndex = pathStartIndex;
            public readonly int PathCount = pathCount;
        }

        public int EntryCount => entries.Length;

        public static async Task<HashListSearcher> OpenAsync(string filePath, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Path is null or empty.", nameof(filePath));

            byte[] fileBytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
            return Parse(filePath, fileBytes, cancellationToken);
        }

        public HashListInfo GetCounts() => info;

        public string GetName() => sourcePath;

        public bool TryFindByHash(ReadOnlySpan<byte> hash, out List<HashPathPair>? items)
        {
            if (hash.Length != Hash256.Size)
                throw new ArgumentException("SHA256 hash must be exactly 32 bytes.", nameof(hash));

            var key = new Hash256(hash);
            if (!hashToEntryId.TryGetValue(key, out int entryId))
            {
                items = null;
                return false;
            }

            items = ExpandEntryToPairs(entryId);
            return true;
        }

        /// <summary>
        /// 完整返回所有匹配项，不设结果上限。
        /// </summary>
        public IEnumerable<HashPathPair> Search(SearchQuery query, CancellationToken cancellationToken = default)
        {
            if (query is null)
                throw new ArgumentNullException(nameof(query));

            byte[] fileBytes = _fileBytes;
            int checkCounter = 0;

            for (int pathId = 0; pathId < paths.Length; pathId++)
            {
                if ((++checkCounter & 0x0FFF) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                PathRef pathRef = paths[pathId];
                ReadOnlySpan<char> path = pathRef.GetSpan(fileBytes);
                EntryRecord entry = entries[pathEntryIds[pathId]];

                if (!query.Matches(path, entry.Size, entry.Hash))
                    continue;

                yield return new HashPathPair(entry.Hash, pathRef.ByteOffset, pathRef.ByteLength, entry.Size, fileBytes);
            }
        }

        public HashStorageBuilder RestoreToBuilder(int initialCapacity = 0, CancellationToken cancellationToken = default)
        {
            var builder = new HashStorageBuilder(initialCapacity > 0 ? initialCapacity : entries.Length);

            Span<byte> hashBytes = stackalloc byte[Hash256.Size];
            byte[] fileBytes = _fileBytes;

            for (int entryId = 0; entryId < entries.Length; entryId++)
            {
                if ((entryId & 0x0FFF) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                EntryRecord entry = entries[entryId];
                entry.Hash.CopyTo(hashBytes);

                if (entry.Hash == Hash256.DirectoryMarker)
                {
                    for (int i = 0; i < entry.PathCount; i++)
                    {
                        string path = new(paths[entry.PathStartIndex + i].GetSpan(fileBytes));
                        builder.AddDir(path);
                    }
                }
                else
                {
                    for (int i = 0; i < entry.PathCount; i++)
                    {
                        string path = new(paths[entry.PathStartIndex + i].GetSpan(fileBytes));
                        builder.AddFile(hashBytes, path, entry.Size);
                    }
                }
            }

            return builder;
        }

        private List<HashPathPair> ExpandEntryToPairs(int entryId)
        {
            EntryRecord entry = entries[entryId];
            var list = new List<HashPathPair>(entry.PathCount);
            byte[] fileBytes = _fileBytes;

            for (int i = 0; i < entry.PathCount; i++)
            {
                PathRef pathRef = paths[entry.PathStartIndex + i];
                list.Add(new HashPathPair(entry.Hash, pathRef.ByteOffset, pathRef.ByteLength, entry.Size, fileBytes));
            }

            return list;
        }

        private static HashListSearcher Parse(string sourcePath, byte[] fileBytes, CancellationToken cancellationToken)
        {
            ReadOnlySpan<byte> span = fileBytes;

            if (span.Length < 16)
                throw new InvalidDataException("File too small.");

            if (!span[..8].SequenceEqual(HlfFormat.Magic))
                throw new InvalidDataException("Invalid magic.");

            long dataLength = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(8, 8));
            if (dataLength < 0 || dataLength > int.MaxValue || 16L + dataLength > fileBytes.Length)
                throw new InvalidDataException("Invalid dataLength.");

            ReadOnlySpan<byte> payload = span.Slice(16, (int)dataLength);

            int? version = null;
            int hashCount = -1;
            int fileCount = -1;
            var hrecChunks = new List<(int Offset, int Length)>();

            int pos = 0;
            while (pos < payload.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (payload.Length - pos < 12)
                    throw new InvalidDataException("Broken top-level chunk.");

                ReadOnlySpan<byte> chunkId = payload.Slice(pos, 4);
                long chunkLen = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos + 4, 8));
                pos += 12;

                if (chunkLen < 0 || chunkLen > int.MaxValue || payload.Length - pos < chunkLen)
                    throw new InvalidDataException("Broken chunk length.");

                int length = (int)chunkLen;
                ReadOnlySpan<byte> chunkPayload = payload.Slice(pos, length);

                if (chunkId.SequenceEqual(HlfFormat.Hver))
                {
                    if (length != 4)
                        throw new InvalidDataException("Invalid HVER chunk.");
                    version = BinaryPrimitives.ReadInt32LittleEndian(chunkPayload);
                }
                else if (chunkId.SequenceEqual(HlfFormat.Hcnt))
                {
                    if (length != 8)
                        throw new InvalidDataException("Invalid HCNT chunk.");
                    hashCount = BinaryPrimitives.ReadInt32LittleEndian(chunkPayload[..4]);
                    fileCount = BinaryPrimitives.ReadInt32LittleEndian(chunkPayload.Slice(4, 4));
                    if (hashCount < 0 || fileCount < 0)
                        throw new InvalidDataException("Invalid HCNT values.");
                }
                else if (chunkId.SequenceEqual(HlfFormat.Hrec))
                {
                    hrecChunks.Add((pos, length));
                }

                pos += length;
            }

            if (version != HlfFormat.Version)
                throw new InvalidDataException($"Unsupported HLF version: {version}");
            if (hashCount < 0 || fileCount < 0)
                throw new InvalidDataException("Missing HCNT chunk.");
            if (hrecChunks.Count == 0)
                throw new InvalidDataException("Missing HREC chunk.");
            if (hashCount > fileBytes.Length / (Hash256.Size + 8) ||
                fileCount > fileBytes.Length / 2)
            {
                throw new InvalidDataException("HCNT counts are not plausible for this file size.");
            }

            var entries = new EntryRecord[hashCount];
            var paths = new PathRef[fileCount];
            var pathEntryIds = new int[fileCount];

            int entryIndex = 0;
            int pathIndex = 0;

            foreach (var chunk in hrecChunks)
            {
                ParseHrec(
                    payload.Slice(chunk.Offset, chunk.Length),
                    16 + chunk.Offset,
                    entries,
                    paths,
                    pathEntryIds,
                    ref entryIndex,
                    ref pathIndex,
                    fileBytes,
                    cancellationToken);
            }

            if (entryIndex == 0 && hashCount != 0)
                throw new InvalidDataException("No HASH entries in HREC.");
            if (pathIndex == 0 && fileCount != 0)
                throw new InvalidDataException("No paths in HREC.");

            if (entryIndex != entries.Length)
                Array.Resize(ref entries, entryIndex);
            if (pathIndex != paths.Length)
            {
                Array.Resize(ref paths, pathIndex);
                Array.Resize(ref pathEntryIds, pathIndex);
            }

            var hashDict = new Dictionary<Hash256, int>(entries.Length);
            for (int i = 0; i < entries.Length; i++)
                hashDict[entries[i].Hash] = i;

            return new HashListSearcher(
                sourcePath,
                new HashListInfo(entries.Length, paths.Length),
                entries,
                paths,
                pathEntryIds,
                hashDict.ToFrozenDictionary(),
                fileBytes);
        }

        private static void ParseHrec(
            ReadOnlySpan<byte> hrecPayload,
            int hrecPayloadAbsoluteOffset,
            EntryRecord[] entries,
            PathRef[] paths,
            int[] pathEntryIds,
            ref int entryIndex,
            ref int pathIndex,
            byte[] fileBytes,
            CancellationToken cancellationToken)
        {
            int pos = 0;

            while (pos < hrecPayload.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (hrecPayload.Length - pos < 12)
                    throw new InvalidDataException("Broken HASH chunk.");

                ReadOnlySpan<byte> chunkId = hrecPayload.Slice(pos, 4);
                long chunkLen = BinaryPrimitives.ReadInt64LittleEndian(hrecPayload.Slice(pos + 4, 8));
                pos += 12;

                if (!chunkId.SequenceEqual(HlfFormat.Hash))
                    throw new InvalidDataException("Non-HASH chunk found inside HREC.");

                if (chunkLen < Hash256.Size + 8 || chunkLen > int.MaxValue || hrecPayload.Length - pos < chunkLen)
                    throw new InvalidDataException("Broken HASH payload.");

                int length = (int)chunkLen;
                ReadOnlySpan<byte> payload = hrecPayload.Slice(pos, length);

                if (entryIndex >= entries.Length)
                    throw new InvalidDataException("HCNT hash count is smaller than actual data.");

                var hash = new Hash256(payload[..Hash256.Size]);
                ulong size = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(Hash256.Size, 8));

                int pathStartIndex = pathIndex;
                int pathCount = 0;
                int inner = Hash256.Size + 8;

                while (inner < payload.Length)
                {
                    if ((pathCount & 0x0FFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    if (payload.Length - inner < 2)
                        throw new InvalidDataException("Broken path LV.");

                    ushort pathByteLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(inner, 2));
                    inner += 2;

                    if ((pathByteLen & 1) != 0)
                        throw new InvalidDataException("Path byte length is not UTF-16 aligned.");
                    if (payload.Length - inner < pathByteLen)
                        throw new InvalidDataException("Broken path payload.");

                    long absoluteOffset = (long)hrecPayloadAbsoluteOffset + pos + inner;
                    if (absoluteOffset < 0 || absoluteOffset + pathByteLen > fileBytes.Length)
                        throw new InvalidDataException("Path offset outside file.");
                    if ((absoluteOffset & 1) != 0)
                        throw new InvalidDataException("Path offset is not UTF-16 aligned.");
                    if (pathIndex >= paths.Length || pathIndex >= pathEntryIds.Length)
                        throw new InvalidDataException("HCNT file count is smaller than actual data.");

                    paths[pathIndex] = new PathRef((int)absoluteOffset, pathByteLen);
                    pathEntryIds[pathIndex] = entryIndex;
                    pathIndex++;
                    pathCount++;

                    inner += pathByteLen;
                }

                entries[entryIndex] = new EntryRecord(hash, size, pathStartIndex, pathCount);
                entryIndex++;
                pos += length;
            }
        }
    }
}
