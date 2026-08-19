using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace NES
{
    internal sealed class WaveOutAudio : IDisposable
    {
        private const uint WaveMapper = 0xFFFFFFFF;
        private const uint CallbackEvent = 0x00050000;
        private const ushort WaveFormatPcm = 1;
        private const uint HeaderDone = 0x00000001;
        private const uint HeaderPrepared = 0x00000002;
        // 1024 samples is about 23 ms at 44.1 kHz. Small blocks keep input
        // and sound in sync without making normal scheduling jitter audible.
        private const int BufferCount = 8;
        private const int SamplesPerBuffer = 1024;
        private const int PrebufferCount = 4;
        private const int PendingCapacity = 1024 * 1024;

        private IntPtr device;
        private BufferSlot[] slots;
        private readonly object pendingLock = new object();
        private readonly AutoResetEvent pendingEvent = new AutoResetEvent(false);
        private readonly AutoResetEvent bufferDoneEvent = new AutoResetEvent(false);
        private readonly byte[] pending = new byte[PendingCapacity];
        private int pendingRead;
        private int pendingWrite;
        private int pendingCount;
        private Thread playbackThread;
        private volatile bool disposed;
        private int queuedBufferCount;
        private bool underflowActive;

        internal int LastError { get; private set; }
        internal int SubmittedBufferCount { get; private set; }
        internal int DroppedBufferCount { get; private set; }
        internal int UnderflowCount { get; private set; }
        internal int QueuedBufferCount { get { return queuedBufferCount; } }
        internal bool IsAvailable { get { return device != IntPtr.Zero && !disposed; } }
        internal int PendingByteCount
        {
            get
            {
                lock (pendingLock)
                    return pendingCount;
            }
        }
        internal int BufferedByteCount
        {
            get
            {
                lock (pendingLock)
                    return pendingCount + queuedBufferCount * SamplesPerBuffer * APU.PcmBytesPerSample;
            }
        }

        internal WaveOutAudio(int sampleRate)
        {
            WaveFormat format = new WaveFormat();
            format.FormatTag = WaveFormatPcm;
            format.Channels = 1;
            format.SamplesPerSecond = (uint)sampleRate;
            format.BitsPerSample = 16;
            format.BlockAlign = 2;
            format.AverageBytesPerSecond = (uint)(sampleRate * format.BlockAlign);

            try
            {
                LastError = waveOutOpen(
                    out device,
                    WaveMapper,
                    ref format,
                    bufferDoneEvent.SafeWaitHandle.DangerousGetHandle(),
                    IntPtr.Zero,
                    CallbackEvent);
                if (LastError != 0)
                {
                    device = IntPtr.Zero;
                    return;
                }

                slots = new BufferSlot[BufferCount];
                int headerSize = Marshal.SizeOf(typeof(WaveHeader));
                for (int i = 0; i < slots.Length; i++)
                {
                    BufferSlot slot = new BufferSlot(SamplesPerBuffer * 2, headerSize);
                    slots[i] = slot;

                    WaveHeader header = new WaveHeader();
                    header.Data = slot.DataHandle.AddrOfPinnedObject();
                    header.BufferLength = (uint)slot.Data.Length;
                    Marshal.StructureToPtr(header, slot.Header, false);

                    LastError = waveOutPrepareHeader(device, slot.Header, (uint)headerSize);
                    if (LastError != 0)
                    {
                        Dispose();
                        return;
                    }
                    slot.Prepared = true;
                }

                playbackThread = new Thread(PlaybackLoop);
                playbackThread.IsBackground = true;
                playbackThread.Priority = ThreadPriority.AboveNormal;
                playbackThread.Name = "NES PCM playback";
                playbackThread.Start();
            }
            catch (DllNotFoundException)
            {
                Dispose();
            }
            catch (EntryPointNotFoundException)
            {
                Dispose();
            }
        }

        internal void Write(byte[] pcm, int byteCount)
        {
            if (device == IntPtr.Zero || slots == null || disposed)
                return;

            if (byteCount <= 0)
                return;
            if (byteCount > pcm.Length)
                byteCount = pcm.Length;

            int sourceOffset = 0;
            while (sourceOffset < byteCount)
            {
                lock (pendingLock)
                {
                    while (pendingCount == pending.Length && !disposed)
                    {
                        Monitor.Wait(pendingLock, 10);
                    }
                    if (disposed)
                        return;

                    int copyLength = pending.Length - pendingCount;
                    if (copyLength > byteCount - sourceOffset)
                        copyLength = byteCount - sourceOffset;
                    int firstPart = pending.Length - pendingWrite;
                    if (firstPart > copyLength)
                        firstPart = copyLength;

                    for (int i = 0; i < firstPart; i++)
                        pending[pendingWrite + i] = pcm[sourceOffset + i];
                    if (firstPart < copyLength)
                    {
                        for (int i = firstPart; i < copyLength; i++)
                            pending[i - firstPart] = pcm[sourceOffset + i];
                    }

                    pendingWrite = (pendingWrite + copyLength) % pending.Length;
                    pendingCount += copyLength;
                    sourceOffset += copyLength;
                    Monitor.PulseAll(pendingLock);
                }

                pendingEvent.Set();
            }
        }

        private void PlaybackLoop()
        {
            bool started = false;
            while (!disposed)
            {
                int slotIndex = FindFreeSlot();
                if (slotIndex < 0)
                {
                    bufferDoneEvent.WaitOne(10);
                    continue;
                }

                BufferSlot slot = slots[slotIndex];
                lock (pendingLock)
                {
                    int requiredBytes = started ? slot.Data.Length : slot.Data.Length * PrebufferCount;
                    if (pendingCount < requiredBytes)
                    {
                        if (started && queuedBufferCount == 0 && !underflowActive)
                        {
                            UnderflowCount++;
                            underflowActive = true;
                        }
                        Monitor.PulseAll(pendingLock);
                    }
                    else
                    {
                        ReadPending(slot.Data, 0, slot.Data.Length);
                        Monitor.PulseAll(pendingLock);
                        QueueSlot(slot);
                        started = true;
                        underflowActive = false;
                        continue;
                    }
                }

                pendingEvent.WaitOne(10);
            }
        }

        private void ReadPending(byte[] destination, int offset, int count)
        {
            int firstPart = pending.Length - pendingRead;
            if (firstPart > count)
                firstPart = count;
            for (int i = 0; i < firstPart; i++)
                destination[offset + i] = pending[pendingRead + i];
            if (firstPart < count)
            {
                for (int i = firstPart; i < count; i++)
                    destination[offset + i] = pending[i - firstPart];
            }
            pendingRead = (pendingRead + count) % pending.Length;
            pendingCount -= count;
        }

        private void QueueSlot(BufferSlot slot)
        {
            int headerSize = Marshal.SizeOf(typeof(WaveHeader));
            WaveHeader header = (WaveHeader)Marshal.PtrToStructure(slot.Header, typeof(WaveHeader));
            header.BufferLength = (uint)slot.Data.Length;
            header.BytesRecorded = 0;
            // Keep WHDR_PREPARED when reusing a completed native header.
            header.Flags &= HeaderPrepared;
            Marshal.StructureToPtr(header, slot.Header, false);

            LastError = waveOutWrite(device, slot.Header, (uint)headerSize);
            if (LastError == 0)
            {
                slot.Queued = true;
                queuedBufferCount++;
                SubmittedBufferCount++;
            }
            else
            {
                DroppedBufferCount++;
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            pendingEvent.Set();
            bufferDoneEvent.Set();
            lock (pendingLock)
            {
                Monitor.PulseAll(pendingLock);
            }

            if (playbackThread != null && playbackThread != Thread.CurrentThread)
                playbackThread.Join(1000);

            if (device != IntPtr.Zero)
                waveOutReset(device);

            if (slots != null)
            {
                int headerSize = Marshal.SizeOf(typeof(WaveHeader));
                for (int i = 0; i < slots.Length; i++)
                {
                    BufferSlot slot = slots[i];
                    if (slot == null)
                        continue;
                    if (device != IntPtr.Zero && slot.Prepared)
                        waveOutUnprepareHeader(device, slot.Header, (uint)headerSize);
                    slot.Dispose();
                }
                slots = null;
            }

            if (device != IntPtr.Zero)
            {
                waveOutClose(device);
                device = IntPtr.Zero;
            }
            pendingEvent.Dispose();
            bufferDoneEvent.Dispose();
        }

        private int FindFreeSlot()
        {
            int freeSlot = -1;
            for (int i = 0; i < slots.Length; i++)
            {
                BufferSlot slot = slots[i];
                if (slot.Queued)
                {
                    WaveHeader header = (WaveHeader)Marshal.PtrToStructure(slot.Header, typeof(WaveHeader));
                    if ((header.Flags & HeaderDone) != 0)
                    {
                        slot.Queued = false;
                        queuedBufferCount--;
                    }
                }

                if (!slot.Queued && freeSlot < 0)
                    freeSlot = i;
            }
            return freeSlot;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveFormat
        {
            internal ushort FormatTag;
            internal ushort Channels;
            internal uint SamplesPerSecond;
            internal uint AverageBytesPerSecond;
            internal ushort BlockAlign;
            internal ushort BitsPerSample;
            internal ushort ExtraSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHeader
        {
            internal IntPtr Data;
            internal uint BufferLength;
            internal uint BytesRecorded;
            internal IntPtr UserData;
            internal uint Flags;
            internal uint Loops;
            internal IntPtr Next;
            internal IntPtr Reserved;
        }

        private sealed class BufferSlot : IDisposable
        {
            internal readonly byte[] Data;
            internal readonly GCHandle DataHandle;
            internal readonly IntPtr Header;
            internal bool Prepared;
            internal bool Queued;

            internal BufferSlot(int size, int headerSize)
            {
                Data = new byte[size];
                DataHandle = GCHandle.Alloc(Data, GCHandleType.Pinned);
                Header = Marshal.AllocHGlobal(headerSize);
            }

            public void Dispose()
            {
                if (DataHandle.IsAllocated)
                    DataHandle.Free();
                if (Header != IntPtr.Zero)
                    Marshal.FreeHGlobal(Header);
            }
        }

        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out IntPtr waveOut, uint deviceId, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);

        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr waveOut, IntPtr header, uint headerSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr waveOut, IntPtr header, uint headerSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr waveOut);

        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr waveOut, IntPtr header, uint headerSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr waveOut);
    }
}
