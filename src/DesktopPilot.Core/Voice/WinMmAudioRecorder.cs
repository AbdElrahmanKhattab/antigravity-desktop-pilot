using System.Runtime.InteropServices;

namespace DesktopPilot.Core.Voice;

/// <summary>
/// Captures 16 kHz, 16-bit, mono PCM audio via Win32 winmm.dll strictly in RAM (MemoryStream).
/// Never writes temporary audio files to disk.
/// </summary>
public sealed class WinMmAudioRecorder : IDisposable
{
    public const int SampleRate = 16000;
    public const short Channels = 1;
    public const short BitsPerSample = 16;

    private const int BufferCount = 4;
    private const int BufferSizeBytes = 3200; // 100 ms at 16 kHz 16-bit mono (32,000 bytes/sec)
    private const uint CallbackEvent = 0x00050000;
    private const uint WhdrDone = 0x00000001;

    private readonly object _lock = new();
    private IntPtr _hWaveIn;
    private AutoResetEvent? _bufferEvent;
    private ManualResetEventSlim? _stopEvent;
    private Task? _readerTask;
    private MemoryStream? _pcmStream;
    private bool _recording;
    private bool _stopping;

    private readonly WAVEHDR[] _headers = new WAVEHDR[BufferCount];
    private readonly byte[][] _buffers = new byte[BufferCount][];
    private readonly GCHandle[] _bufferPins = new GCHandle[BufferCount];
    private readonly GCHandle[] _headerPins = new GCHandle[BufferCount];

    public event Action<byte[], int>? PcmChunkCaptured;

    public bool IsRecording
    {
        get { lock (_lock) return _recording; }
    }

    public static int GetInputDeviceCount() => (int)waveInGetNumDevs();

    /// <summary>
    /// Builds a standard 44-byte RIFF/WAVE PCM header.
    /// </summary>
    public static byte[] BuildWavHeader(int pcmLength, int sampleRate = SampleRate, short channels = Channels, short bitsPerSample = BitsPerSample)
    {
        if (pcmLength < 0) throw new ArgumentOutOfRangeException(nameof(pcmLength));
        var header = new byte[44];
        using var ms = new MemoryStream(header, writable: true);
        using var bw = new BinaryWriter(ms);

        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        short blockAlign = (short)(channels * (bitsPerSample / 8));

        bw.Write("RIFF"u8);
        bw.Write(36 + pcmLength);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16); // Subchunk1Size for PCM
        bw.Write((short)1); // AudioFormat = PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write("data"u8);
        bw.Write(pcmLength);
        bw.Flush();
        return header;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_recording) return;
            if (GetInputDeviceCount() <= 0)
                throw new InvalidOperationException("No Windows audio input device detected.");

            _stopping = false;
            _pcmStream = new MemoryStream();
            _bufferEvent = new AutoResetEvent(false);
            _stopEvent = new ManualResetEventSlim(false);

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = BitsPerSample,
                nBlockAlign = (short)(Channels * (BitsPerSample / 8)),
                nAvgBytesPerSec = SampleRate * Channels * (BitsPerSample / 8),
                cbSize = 0
            };

            uint res = waveInOpen(
                out _hWaveIn,
                0xFFFFFFFF, // WAVE_MAPPER
                ref fmt,
                _bufferEvent.SafeWaitHandle.DangerousGetHandle(),
                IntPtr.Zero,
                CallbackEvent);

            if (res != 0)
            {
                CleanupHandles();
                throw new InvalidOperationException($"waveInOpen failed with MMRESULT={res}.");
            }

            try
            {
                for (int i = 0; i < BufferCount; i++)
                {
                    _buffers[i] = new byte[BufferSizeBytes];
                    _bufferPins[i] = GCHandle.Alloc(_buffers[i], GCHandleType.Pinned);
                    _headers[i] = new WAVEHDR
                    {
                        lpData = _bufferPins[i].AddrOfPinnedObject(),
                        dwBufferLength = BufferSizeBytes,
                        dwFlags = 0
                    };
                    _headerPins[i] = GCHandle.Alloc(_headers[i], GCHandleType.Pinned);

                    uint prep = waveInPrepareHeader(_hWaveIn, _headerPins[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
                    if (prep != 0) throw new InvalidOperationException($"waveInPrepareHeader failed: {prep}");

                    uint add = waveInAddBuffer(_hWaveIn, _headerPins[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
                    if (add != 0) throw new InvalidOperationException($"waveInAddBuffer failed: {add}");
                }

                uint startRes = waveInStart(_hWaveIn);
                if (startRes != 0) throw new InvalidOperationException($"waveInStart failed: {startRes}");

                _recording = true;
                _readerTask = Task.Run(ReaderLoop);
            }
            catch
            {
                _stopping = true;
                _stopEvent?.Set();
                CleanupHandles();
                throw;
            }
        }
    }

    private void ReaderLoop()
    {
        var handles = new WaitHandle[] { _bufferEvent!, _stopEvent!.WaitHandle };
        int hdrSize = Marshal.SizeOf<WAVEHDR>();

        while (true)
        {
            int signaled = WaitHandle.WaitAny(handles, 250);
            DrainCompletedBuffers(hdrSize);
            if (_stopping && signaled == 1)
                break;
            if (_stopping)
                break;
        }
    }

    private void DrainCompletedBuffers(int hdrSize)
    {
        if (_hWaveIn == IntPtr.Zero || _pcmStream is null) return;

        for (int i = 0; i < BufferCount; i++)
        {
            if (!_headerPins[i].IsAllocated) continue;
            IntPtr hdrPtr = _headerPins[i].AddrOfPinnedObject();
            var hdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtr);
            if ((hdr.dwFlags & WhdrDone) != 0)
            {
                if (hdr.dwBytesRecorded > 0 && hdr.dwBytesRecorded <= _buffers[i].Length)
                {
                    int recorded = (int)hdr.dwBytesRecorded;
                    lock (_lock)
                    {
                        _pcmStream?.Write(_buffers[i], 0, recorded);
                    }
                    if (PcmChunkCaptured is { } handler)
                    {
                        var copy = new byte[recorded];
                        Buffer.BlockCopy(_buffers[i], 0, copy, 0, recorded);
                        handler(copy, recorded);
                    }
                }

                if (!_stopping)
                {
                    // Re-queue buffer for continuous capture
                    hdr.dwFlags &= ~WhdrDone;
                    hdr.dwBytesRecorded = 0;
                    Marshal.StructureToPtr(hdr, hdrPtr, false);
                    waveInAddBuffer(_hWaveIn, hdrPtr, (uint)hdrSize);
                }
            }
        }
    }

    /// <summary>
    /// Stops recording, releases WinMM handles, and returns a seeked-to-0 WAV MemoryStream.
    /// </summary>
    public MemoryStream StopAndBuildWav()
    {
        Task? reader;
        lock (_lock)
        {
            if (!_recording)
                return new MemoryStream();

            _stopping = true;
            _recording = false;
            _stopEvent?.Set();

            if (_hWaveIn != IntPtr.Zero)
            {
                waveInStop(_hWaveIn);
                waveInReset(_hWaveIn);
            }

            reader = _readerTask;
        }

        try { reader?.Wait(1000); } catch { /* ignore wait timeout */ }

        lock (_lock)
        {
            DrainCompletedBuffers(Marshal.SizeOf<WAVEHDR>());
            byte[] pcmBytes = _pcmStream?.ToArray() ?? Array.Empty<byte>();
            CleanupHandles();

            var wav = new MemoryStream(44 + pcmBytes.Length);
            byte[] header = BuildWavHeader(pcmBytes.Length, SampleRate, Channels, BitsPerSample);
            wav.Write(header, 0, header.Length);
            wav.Write(pcmBytes, 0, pcmBytes.Length);
            wav.Position = 0;
            return wav;
        }
    }

    private void CleanupHandles()
    {
        if (_hWaveIn != IntPtr.Zero)
        {
            int hdrSize = Marshal.SizeOf<WAVEHDR>();
            for (int i = 0; i < BufferCount; i++)
            {
                if (_headerPins[i].IsAllocated)
                {
                    waveInUnprepareHeader(_hWaveIn, _headerPins[i].AddrOfPinnedObject(), (uint)hdrSize);
                }
            }
            waveInClose(_hWaveIn);
            _hWaveIn = IntPtr.Zero;
        }

        for (int i = 0; i < BufferCount; i++)
        {
            if (_headerPins[i].IsAllocated) _headerPins[i].Free();
            if (_bufferPins[i].IsAllocated) _bufferPins[i].Free();
        }

        _bufferEvent?.Dispose();
        _bufferEvent = null;
        _stopEvent?.Dispose();
        _stopEvent = null;
        _pcmStream?.Dispose();
        _pcmStream = null;
        _readerTask = null;
    }

    public void Dispose()
    {
        if (IsRecording)
        {
            using var _ = StopAndBuildWav();
        }
        else
        {
            lock (_lock) CleanupHandles();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public short wFormatTag;
        public short nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public short nBlockAlign;
        public short wBitsPerSample;
        public short cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern uint waveInOpen(
        out IntPtr lphWaveIn,
        uint uDeviceID,
        ref WAVEFORMATEX lpFormat,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveInPrepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern uint waveInUnprepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern uint waveInAddBuffer(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern uint waveInStart(IntPtr hWaveIn);

    [DllImport("winmm.dll")]
    private static extern uint waveInStop(IntPtr hWaveIn);

    [DllImport("winmm.dll")]
    private static extern uint waveInReset(IntPtr hWaveIn);

    [DllImport("winmm.dll")]
    private static extern uint waveInClose(IntPtr hWaveIn);
}
