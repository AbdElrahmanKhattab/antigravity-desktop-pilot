using System.IO;
using DesktopPilot.Core.Voice;
using Windows.Media.SpeechSynthesis;

namespace DesktopPilot.App.Native;

/// <summary>
/// 0 MB offline fallback TTS provider using built-in Windows OneCore WinRT SpeechSynthesizer,
/// synthesizing WAV bytes strictly into RAM (zero disk files).
/// </summary>
public sealed class WindowsBuiltInTtsProvider : IVoiceOutputProvider
{
    public string ProviderId => VoiceModelCatalog.TtsProviderWindows;
    public bool IsOnline => false;

    public bool IsAvailableForVoice(string voiceId)
    {
        try
        {
            var voices = SpeechSynthesizer.AllVoices;
            if (voices.Count == 0) return false;
            bool wantsArabic = voiceId.Contains("-ar-", StringComparison.OrdinalIgnoreCase) ||
                               voiceId.StartsWith("ar", StringComparison.OrdinalIgnoreCase);
            return wantsArabic
                ? voices.Any(v => v.Language.StartsWith("ar", StringComparison.OrdinalIgnoreCase))
                : voices.Any(v => v.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase)) || voices.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<TtsAudioPayload?> SynthesizeAsync(
        string text,
        string voiceId,
        double speechRate = 1.0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var synth = new SpeechSynthesizer();
            synth.Options.SpeakingRate = VoiceModelCatalog.ClampSpeechRate(speechRate);

            var voices = SpeechSynthesizer.AllVoices;
            bool wantsArabic = voiceId.Contains("-ar-", StringComparison.OrdinalIgnoreCase) ||
                               voiceId.StartsWith("ar", StringComparison.OrdinalIgnoreCase);
            var matched = voices.FirstOrDefault(v =>
                v.Language.StartsWith(wantsArabic ? "ar" : "en", StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
                synth.Voice = matched;

            using var stream = await synth.SynthesizeTextToStreamAsync(text).AsTask(ct);
            using var netStream = stream.AsStreamForRead();
            using var ms = new MemoryStream();
            await netStream.CopyToAsync(ms, ct);
            var wavBytes = ms.ToArray();
            if (wavBytes.Length < 44) return null;
            return new TtsAudioPayload(wavBytes, "wav", SampleRate: 22050, Channels: 1, BitsPerSample: 16);
        }
        catch
        {
            return null;
        }
    }
}
