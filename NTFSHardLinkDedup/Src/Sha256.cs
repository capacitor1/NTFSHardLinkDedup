using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;

namespace NTFSHardLinkDedup.Src
{
    public sealed class SHA256Calc : IDisposable
    {
        private readonly Func<bool> _isCanceled;
        private readonly int _bufferSize;
        private readonly ulong _fileLength;

        private FileStream? _fileStream;
        private byte[]? _result;
        private bool _disposed;
        private bool _calculated;

        public SHA256Calc(string root, string path, Func<bool> isCanceled, int bufferSize = 1024 * 1024)
        {
            string fullPath = Path.Combine(root, path);
            _isCanceled = isCanceled ?? throw new ArgumentNullException(nameof(isCanceled));
            _bufferSize = bufferSize > 0 ? bufferSize : throw new ArgumentOutOfRangeException(nameof(bufferSize));

            // FileStream 自身不再分配缓冲区；调用方使用池化大缓冲区顺序读取。
            _fileStream = new FileStream(
                path: fullPath,
                mode: FileMode.Open,
                access: FileAccess.Read,
                share: FileShare.Read,
                bufferSize: 0,
                options: FileOptions.SequentialScan);

            _fileLength = (ulong)_fileStream.Length;
        }

        public ulong GetFileLen()
        {
            ThrowIfDisposed();
            return _fileLength;
        }

        /// <summary>
        /// 同步计算 SHA-256。调用方应把整个批量哈希循环放在后台线程执行。
        /// </summary>
        public ReadOnlyMemory<byte> CalcSha256()
        {
            ThrowIfDisposed();

            if (_calculated)
                return _result!;

            byte[] rentedBuffer = ArrayPool<byte>.Shared.Rent(_bufferSize);

            try
            {
                ThrowIfCanceled();
                FileStream stream = _fileStream ?? throw new ObjectDisposedException(nameof(SHA256Calc));

                using IncrementalHash incrementalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                while (true)
                {
                    ThrowIfCanceled();

                    int bytesRead = stream.Read(rentedBuffer, 0, _bufferSize);
                    if (bytesRead == 0)
                        break;

                    incrementalHash.AppendData(rentedBuffer, 0, bytesRead);
                }

                _result = incrementalHash.GetHashAndReset();
                _calculated = true;
                return _result;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedBuffer);
                _fileStream?.Dispose();
                _fileStream = null;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _fileStream?.Dispose();
            _fileStream = null;

            if (_result is not null)
            {
                Array.Clear(_result, 0, _result.Length);
                _result = null;
            }
        }

        private void ThrowIfCanceled()
        {
            if (_isCanceled())
                throw new TaskCanceledException();
        }

        private void ThrowIfDisposed()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }
}
