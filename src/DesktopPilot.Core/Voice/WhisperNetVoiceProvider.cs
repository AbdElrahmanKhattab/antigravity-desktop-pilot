using System.Diagnostics;
using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace DesktopPilot.Core.Voice;

/// <summary>
/// Local Whisper.net voice provider with real Vulkan GPU vs CPU detection,
/// 4 language modes (mixed AR+EN Egyptian code-switching, auto, ar, en),
/// dynamic AppMemoryStore prompt conditioning, and NoSpeechProbability hallucination filtering.
/// </summary>
public sealed class WhisperNetVoiceProvider : IVoiceInputProvider, IDisposable
{
    public const string DefaultBilingualPrompt =
        "Desktop voice commands in Egyptian Arabic and English code-switching: " +
        "افتح Brave, افتح Chrome, افتح Notepad, افتح Paint, افتح Blender, افتح VS Code, افتح Settings, افتح YouTube, افتح Gmail, " +
        "بايلوت, يا بايلوت, Pilot, Antigravity, chess.com, Human Benchmark, 2048, " +
        "ابحث عن, اقفل, وقف الشرح, اشرحلي, كمّل, اعمل كذا الأول وبعدين ارجع, شوف الإيميل, Calendar, Ctrl+Z, tab, browser.";

    public const string DefaultArabicPrompt =
        "أوامر صوتية باللغة العربية المصرية والفصحى للتحكم في الكمبيوتر: افتح المتصفح، ابحث عن، اقفل النافذة، وقف الشرح، اشرحلي، بايلوت، الرسام، المفكرة، الإعدادات.";

    public const string DefaultEnglishPrompt =
        "Desktop voice commands in English: Pilot, Antigravity, open Brave, Chrome, Notepad, Paint, Blender, VS Code, Settings, search for, click, scroll, stop explaining, continue, check email, calendar.";

    public const float DefaultNoSpeechThreshold = 0.60f;
    public const float DefaultNoSpeechSegmentCutoff = 0.65f;

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _inferLock = new(1, 1);
    private readonly Func<IReadOnlyList<string>>? _knownAppsSupplier;
    private readonly Func<bool>? _isSensitiveSessionActive;
    private string _modelPath;
    private string _languageMode;
    private WhisperFactory? _factory;

    public WhisperNetVoiceProvider(
        string modelPath,
        string languageMode = VoiceModelCatalog.SttModeMixed,
        Func<IReadOnlyList<string>>? knownAppsSupplier = null,
        Func<bool>? isSensitiveSessionActive = null)
    {
        _modelPath = modelPath;
        _languageMode = VoiceModelCatalog.NormalizeSttLanguageMode(languageMode);
        _knownAppsSupplier = knownAppsSupplier;
        _isSensitiveSessionActive = isSensitiveSessionActive;
    }

    public string ModelPath => _modelPath;
    public string LanguageMode
    {
        get => _languageMode;
        set => _languageMode = VoiceModelCatalog.NormalizeSttLanguageMode(value);
    }

    public float NoSpeechSegmentCutoff { get; set; } = DefaultNoSpeechSegmentCutoff;

    public bool IsAvailable => !string.IsNullOrWhiteSpace(_modelPath) && File.Exists(_modelPath);

    public string DetectedBackend { get; private set; } = "Unloaded";

    public string ProviderName { get; private set; } = "Whisper.net (unloaded)";

    public long ModelLoadMs { get; private set; }

    public async Task ReloadModelAsync(string newModelPath, string? newLanguageMode = null, CancellationToken ct = default)
    {
        await _initLock.WaitAsync(ct);
        try
        {
            await _inferLock.WaitAsync(ct);
            try
            {
                _factory?.Dispose();
                _factory = null;
                _modelPath = newModelPath;
                if (!string.IsNullOrWhiteSpace(newLanguageMode))
                    _languageMode = VoiceModelCatalog.NormalizeSttLanguageMode(newLanguageMode);
                DetectedBackend = "Unloaded";
                ProviderName = "Whisper.net (unloaded)";
                ModelLoadMs = 0;
            }
            finally
            {
                _inferLock.Release();
            }
        }
        finally
        {
            _initLock.Release();
        }

        if (IsAvailable)
            await WarmUpAsync(ct);
    }

    public async Task WarmUpAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return;
        await EnsureFactoryAsync(ct);
    }

    private async Task<WhisperFactory> EnsureFactoryAsync(CancellationToken ct)
    {
        if (_factory is not null) return _factory;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_factory is not null) return _factory;
            if (!IsAvailable)
                throw new FileNotFoundException("Whisper model file not found.", _modelPath);

            var sw = Stopwatch.StartNew();
            _factory = await Task.Run(() => WhisperFactory.FromPath(_modelPath), ct);
            sw.Stop();
            ModelLoadMs = sw.ElapsedMilliseconds;
            DetectedBackend = FormatBackendName(RuntimeOptions.LoadedLibrary);
            var modelFile = Path.GetFileName(_modelPath);
            ProviderName = $"Whisper.net ({DetectedBackend} · {modelFile})";
            return _factory;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public static string FormatBackendName(RuntimeLibrary? loadedLibrary) => loadedLibrary switch
    {
        RuntimeLibrary.Vulkan => "Vulkan GPU",
        RuntimeLibrary.Cuda or RuntimeLibrary.Cuda12 => "CUDA GPU",
        RuntimeLibrary.OpenVino => "OpenVINO",
        RuntimeLibrary.CoreML => "CoreML",
        RuntimeLibrary.Cpu => "CPU",
        RuntimeLibrary.CpuNoAvx => "CPU (No AVX)",
        _ => "CPU (Auto)"
    };

    public static (string WhisperLanguageArg, string? EffectivePrompt) BuildModeConfiguration(
        string languageMode,
        string? explicitPrompt = null,
        IEnumerable<string>? knownAppNames = null,
        bool isSensitiveSessionActive = false)
    {
        var norm = VoiceModelCatalog.NormalizeSttLanguageMode(languageMode);

        if (!string.IsNullOrWhiteSpace(explicitPrompt))
        {
            var langArg = norm switch
            {
                VoiceModelCatalog.SttModeArabic => "ar",
                VoiceModelCatalog.SttModeEnglish => "en",
                _ => "auto"
            };
            return (langArg, explicitPrompt.Trim());
        }

        return norm switch
        {
            VoiceModelCatalog.SttModeArabic => ("ar", DefaultArabicPrompt),
            VoiceModelCatalog.SttModeEnglish => ("en", DefaultEnglishPrompt),
            VoiceModelCatalog.SttModeAuto => ("auto", null),
            _ => ("auto", BuildDynamicMixedPrompt(isSensitiveSessionActive ? null : knownAppNames))
        };
    }

    public static string BuildDynamicMixedPrompt(IEnumerable<string>? knownAppNames)
    {
        if (knownAppNames is null) return DefaultBilingualPrompt;
        var extra = knownAppNames
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Where(a => a.Length is >= 2 and <= 24)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(16)
            .ToList();

        if (extra.Count == 0) return DefaultBilingualPrompt;
        return $"{DefaultBilingualPrompt} Apps: {string.Join(", ", extra)}.";
    }

    public static bool ShouldKeepSegment(string? text, float noSpeechProbability, float cutoff = DefaultNoSpeechSegmentCutoff)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (noSpeechProbability >= cutoff) return false;
        return true;
    }

    public async Task<string?> TranscribeWavAsync(string wavPath, string? initialPrompt = null, CancellationToken ct = default)
    {
        if (!File.Exists(wavPath)) return null;
        await using var fs = File.OpenRead(wavPath);
        return await TranscribeWavStreamAsync(fs, initialPrompt, ct);
    }

    public async Task<string?> TranscribeWavStreamAsync(Stream wavStream, string? initialPrompt = null, CancellationToken ct = default)
    {
        if (!IsAvailable) return null;
        if (wavStream.CanSeek) wavStream.Position = 0;

        var factory = await EnsureFactoryAsync(ct);
        await _inferLock.WaitAsync(ct);
        try
        {
            bool sensitive = _isSensitiveSessionActive?.Invoke() == true;
            var knownApps = sensitive ? null : _knownAppsSupplier?.Invoke();
            var (whisperLang, effectivePrompt) = BuildModeConfiguration(_languageMode, initialPrompt, knownApps, sensitive);

            var builder = factory.CreateBuilder()
                .WithLanguage(whisperLang)
                .WithProbabilities()
                .WithNoSpeechThreshold(DefaultNoSpeechThreshold);

            if (!string.IsNullOrWhiteSpace(effectivePrompt))
                builder = builder.WithPrompt(effectivePrompt);

            using var processor = builder.Build();

            var sb = new StringBuilder();
            await foreach (var seg in processor.ProcessAsync(wavStream, ct))
            {
                if (!ShouldKeepSegment(seg.Text, seg.NoSpeechProbability, NoSpeechSegmentCutoff))
                    continue;

                if (sb.Length > 0) sb.Append(' ');
                sb.Append(seg.Text.Trim());
            }

            var result = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(result) || VoiceTranscriptGuard.IsLikelyHallucination(result))
                return null;
            return result;
        }
        finally
        {
            _inferLock.Release();
        }
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _factory = null;
        _initLock.Dispose();
        _inferLock.Dispose();
    }
}
