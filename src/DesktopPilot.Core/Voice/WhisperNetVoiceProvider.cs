using System.Diagnostics;
using System.Text;
using Whisper.net;

namespace DesktopPilot.Core.Voice;

/// <summary>
/// Local Whisper.net voice provider configured for Vulkan GPU inference
/// with automatic CPU fallback and multilingual Arabic + English code-switching support.
/// </summary>
public sealed class WhisperNetVoiceProvider : IVoiceInputProvider, IDisposable
{
    public const string DefaultBilingualPrompt =
        "Desktop voice commands in Egyptian Arabic and English. Open Chrome, Brave, Notepad, Microsoft Store, Settings, Edge, Antigravity, افتح كروم, افتح نوتباد, ابحث عن, اقفل";

    private readonly string _modelPath;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _inferLock = new(1, 1);
    private WhisperFactory? _factory;

    public WhisperNetVoiceProvider(string modelPath)
    {
        _modelPath = modelPath;
    }

    public bool IsAvailable => File.Exists(_modelPath);

    public string ProviderName { get; private set; } = "Whisper.net (unloaded)";

    public long ModelLoadMs { get; private set; }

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
            if (!File.Exists(_modelPath))
                throw new FileNotFoundException("Whisper model file not found.", _modelPath);

            var sw = Stopwatch.StartNew();
            _factory = await Task.Run(() => WhisperFactory.FromPath(_modelPath), ct);
            sw.Stop();
            ModelLoadMs = sw.ElapsedMilliseconds;
            ProviderName = "Whisper.net (Vulkan/CPU)";
            return _factory;
        }
        finally
        {
            _initLock.Release();
        }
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
            var prompt = string.IsNullOrWhiteSpace(initialPrompt) ? DefaultBilingualPrompt : initialPrompt;
            using var processor = factory.CreateBuilder()
                .WithLanguage("auto")
                .WithPrompt(prompt)
                .Build();

            var sb = new StringBuilder();
            await foreach (var seg in processor.ProcessAsync(wavStream, ct))
            {
                if (!string.IsNullOrWhiteSpace(seg.Text))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(seg.Text.Trim());
                }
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
