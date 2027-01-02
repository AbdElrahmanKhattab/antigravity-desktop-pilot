namespace DesktopPilot.Core.Voice;

/// <summary>
/// Strictly RAM-only circular PCM pre-buffer (default 0.4s at 16 kHz 16-bit mono = 12,800 bytes)
/// so the first syllable of speech is never clipped in Hands-Free mode.
/// </summary>
public sealed class PcmRingBuffer
{
    public const int DefaultPreBufferMs = 400;
    public const int BytesPerMillisecond = (WinMmAudioRecorder.SampleRate * WinMmAudioRecorder.Channels * (WinMmAudioRecorder.BitsPerSample / 8)) / 1000; // 32 bytes/ms

    private readonly byte[] _buffer;
    private int _writePos;
    private int _count;

    public int CapacityBytes => _buffer.Length;
    public int CountBytes => _count;

    public PcmRingBuffer(int durationMs = DefaultPreBufferMs)
    {
        int cap = Math.Max(BytesPerMillisecond * 100, durationMs * BytesPerMillisecond);
        _buffer = new byte[cap];
    }

    public void Write(ReadOnlySpan<byte> pcm)
    {
        if (pcm.IsEmpty) return;

        if (pcm.Length >= _buffer.Length)
        {
            pcm[^_buffer.Length..].CopyTo(_buffer);
            _writePos = 0;
            _count = _buffer.Length;
            return;
        }

        int firstPart = Math.Min(pcm.Length, _buffer.Length - _writePos);
        pcm[..firstPart].CopyTo(_buffer.AsSpan(_writePos, firstPart));
        int remaining = pcm.Length - firstPart;
        if (remaining > 0)
            pcm.Slice(firstPart, remaining).CopyTo(_buffer.AsSpan(0, remaining));

        _writePos = (_writePos + pcm.Length) % _buffer.Length;
        _count = Math.Min(_buffer.Length, _count + pcm.Length);
    }

    public byte[] DrainToBytes()
    {
        if (_count == 0) return Array.Empty<byte>();
        var output = new byte[_count];
        int start = (_writePos - _count + _buffer.Length) % _buffer.Length;
        int firstPart = Math.Min(_count, _buffer.Length - start);
        Buffer.BlockCopy(_buffer, start, output, 0, firstPart);
        int remaining = _count - firstPart;
        if (remaining > 0)
            Buffer.BlockCopy(_buffer, 0, output, firstPart, remaining);
        return output;
    }

    public void Clear()
    {
        Array.Clear(_buffer, 0, _buffer.Length);
        _writePos = 0;
        _count = 0;
    }
}

public sealed class AdaptiveNoiseFloor
{
    private readonly double _alpha;
    private readonly double _minSpeechRms;
    private readonly double _speechMultiplier;
    private bool _initialized;

    public double CurrentFloorRms { get; private set; }
    public double SpeechThresholdRms => Math.Max(_minSpeechRms, CurrentFloorRms * _speechMultiplier);
    public double BargeInThresholdRms => Math.Max(_minSpeechRms * 1.6, CurrentFloorRms * (_speechMultiplier + 1.0));

    public AdaptiveNoiseFloor(double alpha = 0.06, double minSpeechRms = 420.0, double speechMultiplier = 2.6)
    {
        _alpha = Math.Clamp(alpha, 0.01, 0.5);
        _minSpeechRms = Math.Max(50.0, minSpeechRms);
        _speechMultiplier = Math.Max(1.3, speechMultiplier);
    }

    public static double ComputePcm16Rms(ReadOnlySpan<byte> pcm)
    {
        int sampleCount = pcm.Length / 2;
        if (sampleCount == 0) return 0.0;

        double sumSq = 0.0;
        for (int i = 0; i < sampleCount * 2; i += 2)
        {
            short sample = (short)(pcm[i] | (pcm[i + 1] << 8));
            sumSq += sample * (double)sample;
        }
        return Math.Sqrt(sumSq / sampleCount);
    }

    public void ObserveSilence(double rms)
    {
        if (!_initialized)
        {
            CurrentFloorRms = rms;
            _initialized = true;
        }
        else
        {
            CurrentFloorRms = (1.0 - _alpha) * CurrentFloorRms + _alpha * rms;
        }
    }

    public bool IsSpeech(double rms) => rms >= SpeechThresholdRms;
    public bool IsBargeIn(double rms) => rms >= BargeInThresholdRms;

    public void Reset()
    {
        _initialized = false;
        CurrentFloorRms = 0.0;
    }
}

public enum HandsFreeState
{
    Off,
    Listening,
    CapturingSpeech,
    FollowUpWindow
}

public sealed record HandsFreeFrameResult(
    bool UtteranceReady,
    MemoryStream? WavStream,
    bool BargeInTriggered,
    double Rms);

/// <summary>
/// RAM-only continuous hands-free voice engine with 0.4s pre-buffer, adaptive noise floor,
/// follow-up conversation window, barge-in interruption, and Orb/HUD mic mutex.
/// </summary>
public sealed class HandsFreeVoiceEngine
{
    private readonly object _lock = new();
    private readonly PcmRingBuffer _preBuffer;
    private readonly AdaptiveNoiseFloor _noiseFloor;
    private readonly int _silenceEndMs;
    private readonly int _minSpeechMs;
    private readonly int _followUpWindowMs;

    private MemoryStream? _activeUtterance;
    private int _speechMs;
    private int _silenceMs;
    private int _consecutiveBargeInFrames;
    private DateTimeOffset _followUpExpiresUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _echoCooldownUntilUtc = DateTimeOffset.MinValue;
    private bool _isPilotSpeaking;
    private string? _micOwner;

    public const int DefaultEchoTailCooldownMs = 350;

    public HandsFreeState State { get; private set; } = HandsFreeState.Off;
    public bool IsPilotBusy { get; set; }
    public bool AllowVoiceBargeInWhileSpeaking { get; set; }
    public int EchoTailCooldownMs { get; set; } = DefaultEchoTailCooldownMs;

    public bool IsPilotSpeaking
    {
        get { lock (_lock) return _isPilotSpeaking; }
        set => SetPilotSpeaking(value, DateTimeOffset.UtcNow);
    }

    public void SetPilotSpeaking(bool speaking, DateTimeOffset nowUtc)
    {
        lock (_lock)
        {
            if (_isPilotSpeaking && !speaking)
            {
                _echoCooldownUntilUtc = nowUtc.AddMilliseconds(Math.Max(0, EchoTailCooldownMs));
                _preBuffer.Clear();
            }
            else if (speaking)
            {
                _preBuffer.Clear();
                if (_activeUtterance is not null)
                {
                    _activeUtterance.Dispose();
                    _activeUtterance = null;
                    _speechMs = 0;
                    _silenceMs = 0;
                    if (State == HandsFreeState.CapturingSpeech)
                        State = HandsFreeState.Listening;
                }
            }
            _isPilotSpeaking = speaking;
            _consecutiveBargeInFrames = 0;
        }
    }

    public AdaptiveNoiseFloor NoiseFloor => _noiseFloor;

    public HandsFreeVoiceEngine(
        int preBufferMs = PcmRingBuffer.DefaultPreBufferMs,
        int silenceEndMs = 900,
        int minSpeechMs = 250,
        int followUpWindowMs = 8000)
    {
        _preBuffer = new PcmRingBuffer(preBufferMs);
        _noiseFloor = new AdaptiveNoiseFloor();
        _silenceEndMs = Math.Max(300, silenceEndMs);
        _minSpeechMs = Math.Max(100, minSpeechMs);
        _followUpWindowMs = Math.Max(1000, followUpWindowMs);
    }

    public bool TryAcquireMicOwner(string owner)
    {
        lock (_lock)
        {
            if (_micOwner is not null && !string.Equals(_micOwner, owner, StringComparison.Ordinal))
                return false;
            _micOwner = owner;
            return true;
        }
    }

    public void ReleaseMicOwner(string owner)
    {
        lock (_lock)
        {
            if (string.Equals(_micOwner, owner, StringComparison.Ordinal))
                _micOwner = null;
        }
    }

    public void StartListening()
    {
        lock (_lock)
        {
            State = HandsFreeState.Listening;
            _speechMs = 0;
            _silenceMs = 0;
            _consecutiveBargeInFrames = 0;
        }
    }

    public void OpenFollowUpWindow(DateTimeOffset nowUtc)
    {
        lock (_lock)
        {
            if (State == HandsFreeState.Off) return;
            _followUpExpiresUtc = nowUtc.AddMilliseconds(_followUpWindowMs);
            State = HandsFreeState.FollowUpWindow;
        }
    }

    public bool IsInFollowUpWindow(DateTimeOffset nowUtc)
    {
        lock (_lock)
        {
            return State == HandsFreeState.FollowUpWindow && nowUtc <= _followUpExpiresUtc;
        }
    }

    public HandsFreeFrameResult ProcessPcmChunk(ReadOnlySpan<byte> pcm, DateTimeOffset nowUtc)
    {
        lock (_lock)
        {
            if (State == HandsFreeState.Off || pcm.IsEmpty)
                return new HandsFreeFrameResult(false, null, false, 0.0);

            int chunkMs = Math.Max(10, pcm.Length / PcmRingBuffer.BytesPerMillisecond);
            double rms = AdaptiveNoiseFloor.ComputePcm16Rms(pcm);

            if (State == HandsFreeState.FollowUpWindow && nowUtc > _followUpExpiresUtc)
                State = HandsFreeState.Listening;

            // Strict Speaker-Safe Echo Guard: while Pilot TTS is speaking (or during the 350ms room echo tail),
            // suppress Hands-Free mic capture so regular speakers never self-trigger or cause fake barge-in.
            // If the user explicitly enabled Headphones Barge-In, allow loud intentional speech to trigger barge-in.
            if (_isPilotSpeaking)
            {
                if (AllowVoiceBargeInWhileSpeaking && _noiseFloor.IsBargeIn(rms))
                {
                    _consecutiveBargeInFrames++;
                    if (_consecutiveBargeInFrames >= 2)
                    {
                        _consecutiveBargeInFrames = 0;
                        return new HandsFreeFrameResult(false, null, true, rms);
                    }
                }
                else
                {
                    _consecutiveBargeInFrames = 0;
                }
                return new HandsFreeFrameResult(false, null, false, rms);
            }

            if (nowUtc < _echoCooldownUntilUtc)
            {
                _consecutiveBargeInFrames = 0;
                return new HandsFreeFrameResult(false, null, false, rms);
            }

            // When Pilot is busy executing tools (not speaking), continue capturing utterances normally
            // so the 0-token VoiceAddressGate can distinguish room chatter vs Live Steering / Detour / Stop
            // without blindly cancelling the active turn.
            _consecutiveBargeInFrames = 0;
            bool speech = _noiseFloor.IsSpeech(rms);

            if (State is HandsFreeState.Listening or HandsFreeState.FollowUpWindow)
            {
                if (speech)
                {
                    State = HandsFreeState.CapturingSpeech;
                    _activeUtterance?.Dispose();
                    _activeUtterance = new MemoryStream();
                    var pre = _preBuffer.DrainToBytes();
                    if (pre.Length > 0) _activeUtterance.Write(pre, 0, pre.Length);
                    _activeUtterance.Write(pcm);
                    _preBuffer.Clear();
                    _speechMs = chunkMs;
                    _silenceMs = 0;
                }
                else
                {
                    _noiseFloor.ObserveSilence(rms);
                    _preBuffer.Write(pcm);
                }
                return new HandsFreeFrameResult(false, null, false, rms);
            }

            // CapturingSpeech
            _activeUtterance ??= new MemoryStream();
            _activeUtterance.Write(pcm);
            if (speech)
            {
                _speechMs += chunkMs;
                _silenceMs = 0;
                return new HandsFreeFrameResult(false, null, false, rms);
            }

            _silenceMs += chunkMs;
            if (_silenceMs >= _silenceEndMs)
            {
                byte[] pcmBytes = _activeUtterance.ToArray();
                _activeUtterance.Dispose();
                _activeUtterance = null;
                bool valid = _speechMs >= _minSpeechMs;
                _speechMs = 0;
                _silenceMs = 0;
                State = HandsFreeState.Listening;

                if (!valid || pcmBytes.Length == 0)
                    return new HandsFreeFrameResult(false, null, false, rms);

                var wav = new MemoryStream(44 + pcmBytes.Length);
                var hdr = WinMmAudioRecorder.BuildWavHeader(pcmBytes.Length);
                wav.Write(hdr, 0, hdr.Length);
                wav.Write(pcmBytes, 0, pcmBytes.Length);
                wav.Position = 0;
                return new HandsFreeFrameResult(true, wav, false, rms);
            }

            return new HandsFreeFrameResult(false, null, false, rms);
        }
    }

    public void WipeAllRamBuffers()
    {
        lock (_lock)
        {
            _preBuffer.Clear();
            if (_activeUtterance is not null)
            {
                if (_activeUtterance.TryGetBuffer(out var seg) && seg.Array is not null)
                    Array.Clear(seg.Array, seg.Offset, seg.Count);
                _activeUtterance.Dispose();
                _activeUtterance = null;
            }
            _speechMs = 0;
            _silenceMs = 0;
            _consecutiveBargeInFrames = 0;
            _followUpExpiresUtc = DateTimeOffset.MinValue;
            State = HandsFreeState.Off;
        }
    }
}
