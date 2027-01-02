namespace DesktopPilot.Core.Voice;

public sealed record TtsAudioPayload(
    byte[] Bytes,
    string Format,
    int SampleRate = 24000,
    int Channels = 1,
    int BitsPerSample = 16);

public interface IVoiceOutputProvider
{
    string ProviderId { get; }
    bool IsOnline { get; }
    bool IsAvailableForVoice(string voiceId);
    Task WarmUpAsync(string? voiceId = null, CancellationToken ct = default) => Task.CompletedTask;
    Task<TtsAudioPayload?> SynthesizeAsync(
        string text,
        string voiceId,
        double speechRate = 1.0,
        CancellationToken ct = default);
}

public interface IAudioPlayer : IDisposable
{
    bool IsPlaying { get; }
    Task PlayAsync(TtsAudioPayload payload, CancellationToken ct = default);
    void Stop();
}
