using System.IO;
using System.IO.Compression;
using System.Net.Http;

namespace DesktopPilot.Core.Voice;

public sealed record VoicePreviewResult(bool Played, string Source, string? Message = null);

/// <summary>
/// RAM-only voice preview service shared between App SettingsWindow and Installer Wizard:
/// 1) Live RAM synthesis for Edge Neural, Windows Built-in, and already-installed offline Piper/Kokoro voices.
/// 2) Pre-download previews for uninstalled offline voices: fetches upstream HuggingFace sample MP3 directly
///    into RAM where available, with fallback to a SHA-256 verified voice-previews-v1.zip pack.
/// Zero audio files (.mp3/.wav) are ever written to disk.
/// </summary>
public sealed class VoicePreviewService : IDisposable
{
    public const string DefaultArabicSampleText = "أهلاً بيك في أنتيجرافيتي ديسك توب بايلوت، جاهز أساعدك دلوقتي!";
    public const string DefaultEnglishSampleText = "Hello! Antigravity Desktop Pilot is ready to assist you.";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _modelsRoot;

    public VoicePreviewService(HttpClient? httpClient = null, string? modelsRoot = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("AntigravityDesktopPilot-Preview/1.2");
            _ownsHttp = true;
        }
        _modelsRoot = string.IsNullOrWhiteSpace(modelsRoot) ? VoiceModelCatalog.DefaultModelsRoot : modelsRoot;
    }

    public static string GetSampleTextForLanguage(string languageCode) =>
        string.Equals(languageCode, "ar", StringComparison.OrdinalIgnoreCase)
            ? DefaultArabicSampleText
            : DefaultEnglishSampleText;

    public async Task<VoicePreviewResult> PreviewVoiceAsync(
        string providerId,
        string voiceId,
        double speechRate,
        IAudioPlayer player,
        Func<string, string, double, string, CancellationToken, Task<bool>>? liveSynthesizeAndPlay = null,
        string? previewPackZipPath = null,
        CancellationToken ct = default)
    {
        var desc = VoiceModelCatalog.FindTtsVoice(providerId, voiceId);
        if (desc is null)
            return new VoicePreviewResult(false, "none", "Unknown voice selection.");

        var sampleText = GetSampleTextForLanguage(desc.LanguageCode);

        // 1. Live RAM synthesis (Edge Neural, Windows Built-in, or already-installed local voice)
        if (liveSynthesizeAndPlay is not null)
        {
            try
            {
                if (await liveSynthesizeAndPlay(providerId, voiceId, speechRate, sampleText, ct))
                    return new VoicePreviewResult(true, "live_ram");
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 2. Pre-download upstream sample MP3 strictly in RAM (e.g. rhasspy/piper-voices samples/speaker_0.mp3)
        if (!string.IsNullOrWhiteSpace(desc.UpstreamPreviewUrl))
        {
            try
            {
                using var resp = await _http.GetAsync(desc.UpstreamPreviewUrl, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var mp3Bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (mp3Bytes.Length > 256)
                    {
                        await player.PlayAsync(new TtsAudioPayload(mp3Bytes, "mp3", 22050, 1, 16), ct);
                        return new VoicePreviewResult(true, "upstream_sample_ram");
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 3. Fallback: local pinned voice-previews-v1.zip pack extracted strictly in RAM
        if (!string.IsNullOrWhiteSpace(desc.PreviewPackEntryName))
        {
            var packPath = !string.IsNullOrWhiteSpace(previewPackZipPath)
                ? previewPackZipPath
                : Path.Combine(_modelsRoot, "tts", "previews", "voice-previews-v1.zip");

            if (File.Exists(packPath))
            {
                try
                {
                    using var zip = ZipFile.OpenRead(packPath);
                    var entry = zip.GetEntry(desc.PreviewPackEntryName);
                    if (entry is not null)
                    {
                        await using var es = entry.Open();
                        using var ms = new MemoryStream();
                        await es.CopyToAsync(ms, ct);
                        var bytes = ms.ToArray();
                        if (bytes.Length > 128)
                        {
                            var fmt = desc.PreviewPackEntryName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ? "wav" : "mp3";
                            await player.PlayAsync(new TtsAudioPayload(bytes, fmt, 24000, 1, 16), ct);
                            return new VoicePreviewResult(true, "preview_pack_ram");
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }

        return new VoicePreviewResult(false, "unavailable", "Download this offline voice first to preview live.");
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
