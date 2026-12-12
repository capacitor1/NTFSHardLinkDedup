using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace NTFSHardLinkDedup.Src
{
    public sealed class HashStorageBuilder(int capacity = 0)
    {
        private readonly Dictionary<Hash256, EntryBucket> _map = capacity > 0
            ? new Dictionary<Hash256, EntryBucket>(capacity)
            : new Dictionary<Hash256, EntryBucket>();

        private readonly HashSet<string> _pathSet = capacity > 0
            ? new HashSet<string>(capacity, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private sealed class EntryBucket(ulong size, int capacity)
        {
            public ulong Size = size;
            public readonly List<string> Paths = new(capacity);
        }public int EntryCount => _map.Count;

        public bool ContainsPath(string path)
        {
            return !string.IsNullOrEmpty(path) && _pathSet.Contains(path);
        }

        public bool TryAddFile(ReadOnlySpan<byte> hash, string path, ulong size)
        {
            if (hash.Length != Hash256.Size)
                throw new ArgumentException("SHA256 hash must be exactly 32 bytes.", nameof(hash));
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("Path cannot be empty.", nameof(path));

            if (!_pathSet.Add(path))
                return false;

            var key = new Hash256(hash);

            if (!_map.TryGetValue(key, out EntryBucket? bucket))
            {
                bucket = new EntryBucket(size, 4);
                _map.Add(key, bucket);
            }
            else if (bucket.Size != size)
            {
                _pathSet.Remove(path);
                throw new InvalidDataException("Files with the same hash must have the same size.");
            }

            bucket.Paths.Add(path);
            return true;
        }

        public void AddFile(ReadOnlySpan<byte> hash, string path, ulong size)
            => TryAddFile(hash, path, size);

        public bool TryAddDir(string path)
        {
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("Path cannot be empty.", nameof(path));

            if (!_pathSet.Add(path))
                return false;

            if (!_map.TryGetValue(Hash256.DirectoryMarker, out EntryBucket? bucket))
            {
                bucket = new EntryBucket(0UL, 16);
                _map.Add(Hash256.DirectoryMarker, bucket);
            }

            bucket.Paths.Add(path);
            return true;
        }

        public void AddDir(string path)
            => TryAddDir(path);

        internal IEnumerable<KeyValuePair<Hash256, (ulong Size, IReadOnlyList<string> Paths)>> EnumerateEntries()
        {
            foreach (KeyValuePair<Hash256, EntryBucket> kv in _map)
                yield return new KeyValuePair<Hash256, (ulong Size, IReadOnlyList<string> Paths)>(
                    kv.Key,
                    (kv.Value.Size, kv.Value.Paths));
        }

        public void WriteToFile(string filePath, int bufferSize = 1 << 20)
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize,
                FileOptions.SequentialScan);

            WriteTo(fs);
        }

        /// <summary>
        /// 先写同目录临时文件，再原子替换目标文件；用于最终 HashList 写入。
        /// </summary>
        public void WriteToFileAtomic(string filePath, int bufferSize = 1 << 20)
        {
            string tempPath = filePath + ".new";

            try
            {
                WriteToFile(tempPath, bufferSize);

                if (File.Exists(filePath))
                {
                    try
                    {
                        File.Replace(tempPath, filePath, null, ignoreMetadataErrors: true);
                    }
                    catch (FileNotFoundException)
                    {
                        File.Move(tempPath, filePath, overwrite: true);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        File.Move(tempPath, filePath, overwrite: true);
                    }
                }
                else
                {
                    File.Move(tempPath, filePath);
                }
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        public void WriteTo(Stream stream)
        {
            if (stream is null) throw new ArgumentNullException(nameof(stream));

            int hashCount = 0;
            int fileCount = 0;
            long hrecPayloadLength = 0;

            foreach (KeyValuePair<Hash256, EntryBucket> kv in _map)
            {
                EntryBucket bucket = kv.Value;
                hashCount++;
                fileCount += bucket.Paths.Count;

                long hashPayloadLen = Hash256.Size + 8;
                for (int i = 0; i < bucket.Paths.Count; i++)
                {
                    int byteCount = bucket.Paths[i].Length * sizeof(char);
                    if ((uint)byteCount > ushort.MaxValue)
                        throw new InvalidDataException("Path UTF-16 byte length exceeds ushort.MaxValue.");

                    hashPayloadLen += 2 + byteCount;
                }

                hrecPayloadLength += 12 + hashPayloadLen;
            }

            long hverChunkLen = 12 + 4;
            long hcntChunkLen = 12 + 8;
            long hrecChunkLen = 12 + hrecPayloadLength;
            long dataLength = hverChunkLen + hcntChunkLen + hrecChunkLen;

            Span<byte> i32 = stackalloc byte[4];
            Span<byte> i64 = stackalloc byte[8];
            Span<byte> hashBuf = stackalloc byte[Hash256.Size];

            stream.Write(HlfFormat.Magic);
            BinaryPrimitives.WriteInt64LittleEndian(i64, dataLength);
            stream.Write(i64);

            WriteChunkHeader(stream, HlfFormat.Hver, 4);
            BinaryPrimitives.WriteInt32LittleEndian(i32, HlfFormat.Version);
            stream.Write(i32);

            WriteChunkHeader(stream, HlfFormat.Hcnt, 8);
            BinaryPrimitives.WriteInt32LittleEndian(i32, hashCount);
            stream.Write(i32);
            BinaryPrimitives.WriteInt32LittleEndian(i32, fileCount);
            stream.Write(i32);

            WriteChunkHeader(stream, HlfFormat.Hrec, hrecPayloadLength);

            byte[] rented = ArrayPool<byte>.Shared.Rent(4096);

            try
            {
                foreach (KeyValuePair<Hash256, EntryBucket> kv in _map)
                {
                    Hash256 hash = kv.Key;
                    EntryBucket bucket = kv.Value;

                    long hashPayloadLen = Hash256.Size + 8;
                    for (int i = 0; i < bucket.Paths.Count; i++)
                        hashPayloadLen += 2 + bucket.Paths[i].Length * sizeof(char);

                    WriteChunkHeader(stream, HlfFormat.Hash, hashPayloadLen);

                    hash.CopyTo(hashBuf);
                    stream.Write(hashBuf);

                    BinaryPrimitives.WriteUInt64LittleEndian(i64, bucket.Size);
                    stream.Write(i64);

                    for (int i = 0; i < bucket.Paths.Count; i++)
                    {
                        string path = bucket.Paths[i];
                        ReadOnlySpan<byte> pathBytes = MemoryMarshal.AsBytes(path.AsSpan());
                        int needed = 2 + pathBytes.Length;

                        if (rented.Length < needed)
                        {
                            ArrayPool<byte>.Shared.Return(rented);
                            rented = ArrayPool<byte>.Shared.Rent(needed);
                        }

                        BinaryPrimitives.WriteUInt16LittleEndian(rented.AsSpan(0, 2), (ushort)pathBytes.Length);
                        pathBytes.CopyTo(rented.AsSpan(2));
                        stream.Write(rented, 0, needed);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public static async Task<HashStorageBuilder> RestoreFromFile(
            string filePath,
            int initialCapacity = 0,
            CancellationToken cancellationToken = default)
        {
            HashListSearcher searcher = await HashListSearcher
                .OpenAsync(filePath, cancellationToken)
                .ConfigureAwait(false);

            return searcher.RestoreToBuilder(initialCapacity, cancellationToken);
        }

        private static void WriteChunkHeader(Stream stream, ReadOnlySpan<byte> chunkId, long payloadLength)
        {
            if (chunkId.Length != 4)
                throw new ArgumentException("Chunk id must be 4 bytes.", nameof(chunkId));

            Span<byte> i64 = stackalloc byte[8];
            stream.Write(chunkId);
            BinaryPrimitives.WriteInt64LittleEndian(i64, payloadLength);
            stream.Write(i64);
        }
    }
}
