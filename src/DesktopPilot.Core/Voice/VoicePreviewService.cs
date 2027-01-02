using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;

namespace DesktopPilot.Core.Voice;

public sealed record VoicePreviewResult(bool Played, string Source, string? Message = null);

/// <summary>
/// RAM-only voice preview service shared between App SettingsWindow and Installer Wizard:
/// 1) Instant (&lt;50ms) offline bundled MP3 clips embedded inside Setup.exe or copied under assets\voice-previews\
///    (zero network wait, zero temp audio files written to disk).
/// 2) Live RAM synthesis (Edge Neural v2, Windows Built-in, or installed local Piper/Kokoro voices).
/// 3) Upstream sample MP3 / pinned voice-previews-v1.zip fallback strictly in RAM.
/// </summary>
public sealed class VoicePreviewService : IDisposable
{
    public const string DefaultArabicSampleText = "أهلاً بيك في أنتيجرافيتي ديسك توب بايلوت، جاهز أساعدك دلوقتي!";
    public const string DefaultEnglishSampleText = "Hello! Antigravity Desktop Pilot is ready to assist you.";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _modelsRoot;
    private readonly string _appBaseDir;
    private readonly Assembly _resourceAssembly;

    public VoicePreviewService(
        HttpClient? httpClient = null,
        string? modelsRoot = null,
        string? appBaseDir = null,
        Assembly? resourceAssembly = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("AntigravityDesktopPilot-Preview/1.3");
            _ownsHttp = true;
        }
        _modelsRoot = string.IsNullOrWhiteSpace(modelsRoot) ? VoiceModelCatalog.DefaultModelsRoot : modelsRoot;
        _appBaseDir = string.IsNullOrWhiteSpace(appBaseDir) ? AppContext.BaseDirectory : appBaseDir;
        _resourceAssembly = resourceAssembly ?? Assembly.GetEntryAssembly() ?? typeof(VoicePreviewService).Assembly;
    }

    public static string GetSampleTextForLanguage(string languageCode) =>
        string.Equals(languageCode, "ar", StringComparison.OrdinalIgnoreCase)
            ? DefaultArabicSampleText
            : DefaultEnglishSampleText;

    public byte[]? TryLoadBundledPreviewBytes(string providerId, string voiceId, out string source)
    {
        source = "none";
        var resName = VoiceModelCatalog.GetEmbeddedPreviewResourceName(providerId, voiceId);
        var fileName = VoiceModelCatalog.GetPreviewClipFileName(providerId, voiceId);

        // 1. Embedded resource (Setup.exe single-file or host assembly)
        foreach (var asm in new[] { _resourceAssembly, typeof(VoicePreviewService).Assembly }.Distinct())
        {
            try
            {
                using var stream = asm.GetManifestResourceStream(resName);
                if (stream is not null && stream.Length > 128)
                {
                    using var ms = new MemoryStream((int)stream.Length);
                    stream.CopyTo(ms);
                    source = "bundled_embedded_ram";
                    return ms.ToArray();
                }
            }
            catch { }
        }

        // 2. Installed application folder assets\voice-previews\<provider>_<voice>.mp3 (and dev repo root fallback)
        foreach (var dir in EnumerateLocalPreviewDirs(_appBaseDir))
        {
            try
            {
                var path = Path.Combine(dir, fileName);
                if (File.Exists(path))
                {
                    var bytes = File.ReadAllBytes(path);
                    if (bytes.Length > 128)
                    {
                        source = "bundled_local_ram";
                        return bytes;
                    }
                }
            }
            catch { }
        }

        return null;
    }

    public static IReadOnlyList<string> EnumerateLocalPreviewDirs(string appBaseDir)
    {
        var dirs = new List<string>(2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var primary = Path.Combine(appBaseDir, "assets", "voice-previews");
        if (seen.Add(primary)) dirs.Add(primary);

        try
        {
            var repoDev = Path.GetFullPath(Path.Combine(appBaseDir, "..", "..", "..", "..", "..", "assets", "voice-previews"));
            if (seen.Add(repoDev)) dirs.Add(repoDev);
        }
        catch { }

        return dirs;
    }

    public async Task<VoicePreviewResult> PreviewVoiceAsync(
        string providerId,
        string voiceId,
        double speechRate,
        IAudioPlayer player,
        Func<string, string, double, string, CancellationToken, Task<bool>>? liveSynthesizeAndPlay = null,
        string? previewPackZipPath = null,
        bool preferLiveSynthesis = false,
        CancellationToken ct = default)
    {
        var desc = VoiceModelCatalog.FindTtsVoice(providerId, voiceId);
        if (desc is null)
            return new VoicePreviewResult(false, "none", "Unknown voice selection.");

        var sampleText = GetSampleTextForLanguage(desc.LanguageCode);

        // Option A (default): Instant (<50ms) offline bundled clip first
        if (!preferLiveSynthesis)
        {
            var bundled = TryLoadBundledPreviewBytes(providerId, voiceId, out var bundledSource);
            if (bundled is not null)
            {
                await player.PlayAsync(new TtsAudioPayload(bundled, "mp3", 24000, 1, 16), ct);
                return new VoicePreviewResult(true, bundledSource);
            }
        }

        // Option B: Live RAM synthesis (Edge Neural v2, Windows Built-in, or already-installed local voice)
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

        // If preferLiveSynthesis failed (e.g. offline), fall back to bundled offline clip before network
        if (preferLiveSynthesis)
        {
            var bundled = TryLoadBundledPreviewBytes(providerId, voiceId, out var bundledSource);
            if (bundled is not null)
            {
                await player.PlayAsync(new TtsAudioPayload(bundled, "mp3", 24000, 1, 16), ct);
                return new VoicePreviewResult(true, bundledSource);
            }
        }

        // Fallback: Pre-download upstream sample MP3 strictly in RAM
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

        // Fallback: local pinned voice-previews-v1.zip pack extracted strictly in RAM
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

        return new VoicePreviewResult(false, "unavailable", "Preview clip unavailable for this voice.");
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
