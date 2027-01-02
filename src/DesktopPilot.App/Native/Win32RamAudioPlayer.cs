using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using DesktopPilot.Core.Voice;

namespace DesktopPilot.App.Native;

/// <summary>
/// Strictly RAM-only audio player (zero temp .wav or .mp3 files ever written to disk):
/// - Plays raw PCM16 &amp; WAV payloads directly via Win32 winmm.dll waveOut APIs.
/// - Decodes MP3 (e.g. Edge Neural TTS &amp; preview samples) purely in memory via Windows Media Foundation
///   (SHCreateMemStream -> MFCreateMFByteStreamOnStream -> MFCreateSourceReaderFromByteStream -> PCM16).
/// </summary>
public sealed class Win32RamAudioPlayer : IAudioPlayer
{
    private const int WAVE_FORMAT_PCM = 1;
    private const int WHDR_DONE = 0x00000001;
    private const uint MF_VERSION = 0x00020070;
    private const uint MFSTARTUP_NOSOCKET = 0x1;
    private const uint MF_SOURCE_READER_FIRST_AUDIO_STREAM = 0xFFFFFFFD;
    private const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00aa00389b71");

    private static readonly object MfInitLock = new();
    private static bool _mfInitialized;

    private readonly object _lock = new();
    private IntPtr _hWaveOut;
    private CancellationTokenSource? _activePlayCts;
    private volatile bool _isPlaying;

    public bool IsPlaying => _isPlaying;

    public Task PlayAsync(TtsAudioPayload payload, CancellationToken ct = default)
    {
        if (payload.Bytes.Length == 0) return Task.CompletedTask;

        return Task.Run(() =>
        {
            byte[] pcm;
            int sampleRate = payload.SampleRate;
            int channels = payload.Channels;
            int bits = payload.BitsPerSample;

            if (string.Equals(payload.Format, "mp3", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryDecodeMp3InRam(payload.Bytes, out pcm, out sampleRate, out channels, out bits))
                    return;
            }
            else if (string.Equals(payload.Format, "wav", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryExtractWavPcm(payload.Bytes, out pcm, out sampleRate, out channels, out bits))
                    return;
            }
            else
            {
                pcm = payload.Bytes;
            }

            if (pcm.Length == 0 || ct.IsCancellationRequested) return;
            pcm = AudioPcmHelper.TrimSilencePcm16(pcm, sampleRate, channels, bits);
            if (pcm.Length == 0 || ct.IsCancellationRequested) return;
            PlayPcmBlocking(pcm, sampleRate, channels, bits, ct);
        }, ct);
    }

    public void Stop()
    {
        lock (_lock)
        {
            try { _activePlayCts?.Cancel(); } catch { }
            if (_hWaveOut != IntPtr.Zero)
            {
                try { waveOutReset(_hWaveOut); } catch { }
            }
        }
    }

    private void PlayPcmBlocking(byte[] pcm, int sampleRate, int channels, int bitsPerSample, CancellationToken ct)
    {
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_lock)
        {
            try { _activePlayCts?.Cancel(); } catch { }
            _activePlayCts = localCts;
        }

        var fmt = new WAVEFORMATEX
        {
            wFormatTag = WAVE_FORMAT_PCM,
            nChannels = (ushort)Math.Clamp(channels, 1, 2),
            nSamplesPerSec = (uint)Math.Clamp(sampleRate, 8000, 96000),
            wBitsPerSample = (ushort)(bitsPerSample == 8 ? 8 : 16)
        };
        fmt.nBlockAlign = (ushort)(fmt.nChannels * (fmt.wBitsPerSample / 8));
        fmt.nAvgBytesPerSec = fmt.nSamplesPerSec * fmt.nBlockAlign;

        IntPtr hwo = IntPtr.Zero;
        GCHandle dataPin = default;
        IntPtr hdrPtr = IntPtr.Zero;
        bool prepared = false;

        try
        {
            int openRes = waveOutOpen(out hwo, -1, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
            if (openRes != 0 || hwo == IntPtr.Zero) return;

            lock (_lock)
            {
                _hWaveOut = hwo;
                _isPlaying = true;
            }

            dataPin = GCHandle.Alloc(pcm, GCHandleType.Pinned);
            var hdr = new WAVEHDR
            {
                lpData = dataPin.AddrOfPinnedObject(),
                dwBufferLength = (uint)pcm.Length
            };
            hdrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());
            Marshal.StructureToPtr(hdr, hdrPtr, false);

            if (waveOutPrepareHeader(hwo, hdrPtr, (uint)Marshal.SizeOf<WAVEHDR>()) != 0)
                return;
            prepared = true;

            if (waveOutWrite(hwo, hdrPtr, (uint)Marshal.SizeOf<WAVEHDR>()) != 0)
                return;

            while (!localCts.IsCancellationRequested)
            {
                var cur = Marshal.PtrToStructure<WAVEHDR>(hdrPtr);
                if ((cur.dwFlags & WHDR_DONE) != 0)
                    break;
                Thread.Sleep(15);
            }

            if (localCts.IsCancellationRequested)
            {
                waveOutReset(hwo);
            }
        }
        finally
        {
            if (hwo != IntPtr.Zero)
            {
                try { waveOutReset(hwo); } catch { }
                if (prepared && hdrPtr != IntPtr.Zero)
                {
                    try { waveOutUnprepareHeader(hwo, hdrPtr, (uint)Marshal.SizeOf<WAVEHDR>()); } catch { }
                }
                try { waveOutClose(hwo); } catch { }
            }
            if (hdrPtr != IntPtr.Zero) Marshal.FreeHGlobal(hdrPtr);
            if (dataPin.IsAllocated) dataPin.Free();
            lock (_lock)
            {
                if (_hWaveOut == hwo) _hWaveOut = IntPtr.Zero;
                _isPlaying = false;
                if (ReferenceEquals(_activePlayCts, localCts)) _activePlayCts = null;
            }
        }
    }

    public static bool TryExtractWavPcm(byte[] wav, out byte[] pcm, out int sampleRate, out int channels, out int bits)
    {
        pcm = Array.Empty<byte>();
        sampleRate = 24000;
        channels = 1;
        bits = 16;

        if (wav.Length < 44) return false;
        if (wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F') return false;

        int pos = 12;
        while (pos + 8 <= wav.Length)
        {
            uint chunkSize = BitConverter.ToUInt32(wav, pos + 4);
            int dataStart = pos + 8;
            if (wav[pos] == 'f' && wav[pos + 1] == 'm' && wav[pos + 2] == 't' && wav[pos + 3] == ' ' && dataStart + 16 <= wav.Length)
            {
                channels = BitConverter.ToUInt16(wav, dataStart + 2);
                sampleRate = BitConverter.ToInt32(wav, dataStart + 4);
                bits = BitConverter.ToUInt16(wav, dataStart + 14);
            }
            else if (wav[pos] == 'd' && wav[pos + 1] == 'a' && wav[pos + 2] == 't' && wav[pos + 3] == 'a')
            {
                int avail = (int)Math.Min(chunkSize, (uint)Math.Max(0, wav.Length - dataStart));
                if (avail <= 0) return false;
                pcm = new byte[avail];
                Buffer.BlockCopy(wav, dataStart, pcm, 0, avail);
                return true;
            }

            long next = dataStart + (long)chunkSize + (chunkSize % 2);
            if (next <= pos || next > wav.Length) break;
            pos = (int)next;
        }
        return false;
    }

    public static bool TryDecodeMp3InRam(byte[] mp3Bytes, out byte[] pcm, out int sampleRate, out int channels, out int bits)
    {
        pcm = Array.Empty<byte>();
        sampleRate = 24000;
        channels = 1;
        bits = 16;

        EnsureMfStartup();
        IStream? memStream = null;
        IMFByteStream? mfByteStream = null;
        IMFSourceReader? reader = null;
        IMFMediaType? reqType = null;
        IMFMediaType? actualType = null;

        try
        {
            memStream = SHCreateMemStream(mp3Bytes, (uint)mp3Bytes.Length);
            if (memStream is null) return false;

            if (MFCreateMFByteStreamOnStream(memStream, out mfByteStream) != 0 || mfByteStream is null)
                return false;

            if (MFCreateSourceReaderFromByteStream(mfByteStream, IntPtr.Zero, out reader) != 0 || reader is null)
                return false;

            if (MFCreateMediaType(out reqType) != 0 || reqType is null)
                return false;

            reqType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
            reqType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM);
            reqType.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16);

            if (reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, IntPtr.Zero, reqType) != 0)
                return false;

            if (reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, out actualType) == 0 && actualType is not null)
            {
                if (actualType.GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint sr) == 0 && sr > 0)
                    sampleRate = (int)sr;
                if (actualType.GetUINT32(MF_MT_AUDIO_NUM_CHANNELS, out uint ch) == 0 && ch > 0)
                    channels = (int)ch;
                if (actualType.GetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, out uint bps) == 0 && bps > 0)
                    bits = (int)bps;
            }

            using var outMs = new MemoryStream(mp3Bytes.Length * 4);
            while (true)
            {
                int hr = reader.ReadSample(
                    MF_SOURCE_READER_FIRST_AUDIO_STREAM,
                    0,
                    out _,
                    out uint flags,
                    out _,
                    out IMFSample? sample);

                if (hr != 0) break;

                if (sample is not null)
                {
                    try
                    {
                        if (sample.ConvertToContiguousBuffer(out IMFMediaBuffer? buf) == 0 && buf is not null)
                        {
                            try
                            {
                                if (buf.Lock(out IntPtr dataPtr, out _, out uint curLen) == 0 && curLen > 0)
                                {
                                    try
                                    {
                                        var chunk = new byte[curLen];
                                        Marshal.Copy(dataPtr, chunk, 0, (int)curLen);
                                        outMs.Write(chunk, 0, chunk.Length);
                                    }
                                    finally
                                    {
                                        buf.Unlock();
                                    }
                                }
                            }
                            finally
                            {
                                Marshal.FinalReleaseComObject(buf);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FinalReleaseComObject(sample);
                    }
                }

                if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                    break;
            }

            pcm = outMs.ToArray();
            return pcm.Length > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (actualType is not null) try { Marshal.FinalReleaseComObject(actualType); } catch { }
            if (reqType is not null) try { Marshal.FinalReleaseComObject(reqType); } catch { }
            if (reader is not null) try { Marshal.FinalReleaseComObject(reader); } catch { }
            if (mfByteStream is not null) try { Marshal.FinalReleaseComObject(mfByteStream); } catch { }
            if (memStream is not null) try { Marshal.FinalReleaseComObject(memStream); } catch { }
        }
    }

    private static void EnsureMfStartup()
    {
        lock (MfInitLock)
        {
            if (_mfInitialized) return;
            MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
            _mfInitialized = true;
        }
    }

    public void Dispose()
    {
        Stop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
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
    private static extern int waveOutOpen(out IntPtr phwo, int uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hwo);

    [DllImport("shlwapi.dll")]
    private static extern IStream? SHCreateMemStream(byte[] pInit, uint cbInit);

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMFByteStreamOnStream(IStream pStream, out IMFByteStream ppByteStream);

    [DllImport("mfreadwrite.dll")]
    private static extern int MFCreateSourceReaderFromByteStream(IMFByteStream pByteStream, IntPtr pAttributes, out IMFSourceReader ppSourceReader);

    [ComImport, Guid("ad4c1b00-4bf7-422f-9175-756693d9130d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFByteStream { }

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        int GetItem(ref Guid guidKey, IntPtr pValue);
        int GetItemType(ref Guid guidKey, out int pType);
        int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
        int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        int GetUINT32([In] ref Guid guidKey, out uint punValue);
        int GetUINT64([In] ref Guid guidKey, out ulong punValue);
        int GetDouble([In] ref Guid guidKey, out double pfValue);
        int GetGUID([In] ref Guid guidKey, out Guid pguidValue);
        int GetStringLength([In] ref Guid guidKey, out uint pcchLength);
        int GetString([In] ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        int GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        int GetBlobSize([In] ref Guid guidKey, out uint pcbBlobSize);
        int GetBlob([In] ref Guid guidKey, byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        int GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        int GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
        int SetItem([In] ref Guid guidKey, IntPtr value);
        int DeleteItem([In] ref Guid guidKey);
        int DeleteAllItems();
        int SetUINT32([In] ref Guid guidKey, uint unValue);
        int SetUINT64([In] ref Guid guidKey, ulong unValue);
        int SetDouble([In] ref Guid guidKey, double fValue);
        int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
        int SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        int SetBlob([In] ref Guid guidKey, byte[] pBuf, uint cbBufSize);
        int SetUnknown([In] ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        int LockStore();
        int UnlockStore();
        int GetCount(out uint pcItems);
        int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType : IMFAttributes
    {
        new int GetItem(ref Guid guidKey, IntPtr pValue);
        new int GetItemType(ref Guid guidKey, out int pType);
        new int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
        new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        new int GetUINT32([In] ref Guid guidKey, out uint punValue);
        new int GetUINT64([In] ref Guid guidKey, out ulong punValue);
        new int GetDouble([In] ref Guid guidKey, out double pfValue);
        new int GetGUID([In] ref Guid guidKey, out Guid pguidValue);
        new int GetStringLength([In] ref Guid guidKey, out uint pcchLength);
        new int GetString([In] ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        new int GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        new int GetBlobSize([In] ref Guid guidKey, out uint pcbBlobSize);
        new int GetBlob([In] ref Guid guidKey, byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        new int GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        new int GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
        new int SetItem([In] ref Guid guidKey, IntPtr value);
        new int DeleteItem([In] ref Guid guidKey);
        new int DeleteAllItems();
        new int SetUINT32([In] ref Guid guidKey, uint unValue);
        new int SetUINT64([In] ref Guid guidKey, ulong unValue);
        new int SetDouble([In] ref Guid guidKey, double fValue);
        new int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
        new int SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        new int SetBlob([In] ref Guid guidKey, byte[] pBuf, uint cbBufSize);
        new int SetUnknown([In] ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        new int LockStore();
        new int UnlockStore();
        new int GetCount(out uint pcItems);
        new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        new int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        int Unlock();
        int GetCurrentLength(out uint pcbCurrentLength);
        int SetCurrentLength(uint cbCurrentLength);
        int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample : IMFAttributes
    {
        new int GetItem(ref Guid guidKey, IntPtr pValue);
        new int GetItemType(ref Guid guidKey, out int pType);
        new int CompareItem(ref Guid guidKey, IntPtr value, out bool pbResult);
        new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        new int GetUINT32([In] ref Guid guidKey, out uint punValue);
        new int GetUINT64([In] ref Guid guidKey, out ulong punValue);
        new int GetDouble([In] ref Guid guidKey, out double pfValue);
        new int GetGUID([In] ref Guid guidKey, out Guid pguidValue);
        new int GetStringLength([In] ref Guid guidKey, out uint pcchLength);
        new int GetString([In] ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        new int GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        new int GetBlobSize([In] ref Guid guidKey, out uint pcbBlobSize);
        new int GetBlob([In] ref Guid guidKey, byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        new int GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        new int GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
        new int SetItem([In] ref Guid guidKey, IntPtr value);
        new int DeleteItem([In] ref Guid guidKey);
        new int DeleteAllItems();
        new int SetUINT32([In] ref Guid guidKey, uint unValue);
        new int SetUINT64([In] ref Guid guidKey, ulong unValue);
        new int SetDouble([In] ref Guid guidKey, double fValue);
        new int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
        new int SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        new int SetBlob([In] ref Guid guidKey, byte[] pBuf, uint cbBufSize);
        new int SetUnknown([In] ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        new int LockStore();
        new int UnlockStore();
        new int GetCount(out uint pcItems);
        new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        new int CopyAllItems(IMFAttributes pDest);
        int GetSampleFlags(out uint pdwSampleFlags);
        int SetSampleFlags(uint dwSampleFlags);
        int GetSampleTime(out long phnsSampleTime);
        int SetSampleTime(long hnsSampleTime);
        int GetSampleDuration(out long phnsSampleDuration);
        int SetSampleDuration(long hnsSampleDuration);
        int GetBufferCount(out uint pdwBufferCount);
        int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
    }

    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        int GetStreamSelection(uint dwStreamIndex, out bool pfSelected);
        int SetStreamSelection(uint dwStreamIndex, bool fSelected);
        int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType ppMediaType);
        int GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType ppMediaType);
        int SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
        int SetCurrentPosition([In] ref Guid guidTimeFormat, IntPtr varPosition);
        int ReadSample(uint dwStreamIndex, uint dwControlFlags, out uint pdwActualStreamIndex, out uint pdwStreamFlags, out long pllTimestamp, out IMFSample? ppSample);
    }
}
