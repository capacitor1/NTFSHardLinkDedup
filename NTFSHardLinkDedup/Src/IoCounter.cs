using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace NTFSHardLinkDedup.Src
{
    public sealed class IoCounter : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS lpIoCounters);

        private readonly Process _process;
        private readonly Lock _syncRoot = new();

        private System.Threading.Timer? _timer;
        private IO_COUNTERS _lastCounters;
        private long _lastTimestamp;
        private bool _disposed;
        private bool _started;

        private long _readSpeed;
        private long _writeSpeed;

        public long ReadSpeed => Volatile.Read(ref _readSpeed);
        public long WriteSpeed => Volatile.Read(ref _writeSpeed);

        public IoCounter()
        {
            _process = Process.GetCurrentProcess();

            if (!GetProcessIoCounters(_process.Handle, out _lastCounters))
                throw new InvalidOperationException("GetProcessIoCounters initialization failed.");
        }

        public void Start()
        {
            lock (_syncRoot)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(IoCounter));
                if (_started)
                    return;

                if (!GetProcessIoCounters(_process.Handle, out _lastCounters))
                    throw new InvalidOperationException("GetProcessIoCounters initialization failed.");

                _lastTimestamp = Stopwatch.GetTimestamp();
                _timer = new System.Threading.Timer(TimerCallback, null, 200, 200);
                _started = true;
            }
        }

        private void TimerCallback(object? state)
        {
            lock (_syncRoot)
            {
                if (_disposed)
                    return;

                if (!GetProcessIoCounters(_process.Handle, out IO_COUNTERS currentCounters))
                    return;

                long currentTimestamp = Stopwatch.GetTimestamp();
                long elapsedTicks = currentTimestamp - _lastTimestamp;
                if (elapsedTicks <= 0)
                    return;

                double elapsedSeconds = (double)elapsedTicks / Stopwatch.Frequency;
                if (elapsedSeconds <= 0)
                    return;

                ulong readBytes = currentCounters.ReadTransferCount - _lastCounters.ReadTransferCount;
                ulong writeBytes = currentCounters.WriteTransferCount - _lastCounters.WriteTransferCount;

                Volatile.Write(ref _readSpeed, (long)(readBytes / elapsedSeconds));
                Volatile.Write(ref _writeSpeed, (long)(writeBytes / elapsedSeconds));

                _lastCounters = currentCounters;
                _lastTimestamp = currentTimestamp;
            }
        }

        public void Dispose()
        {
            lock (_syncRoot)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _timer?.Dispose();
                _timer = null;
                _process.Dispose();
            }
        }
    }
}
