using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;

namespace DesktopPilot.Core.Voice;

/// <summary>
/// Offline Kokoro-82M (English Only) TTS provider backed by an on-demand SHA-256 verified
/// sherpa-onnx Windows x64 runtime + single shared kokoro-int8-en-v0_19 model pack.
/// Streams synthesized WAV bytes through an in-memory Windows Named Pipe so zero audio files ever hit disk.
/// </summary>
public sealed class KokoroTtsProvider : IVoiceOutputProvider
{
    private static readonly Dictionary<string, int> SpeakerIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["af_alloy"] = 0,
        ["af_aoede"] = 1,
        ["af_bella"] = 2,
        ["af_heart"] = 3,
        ["af_jessica"] = 4,
        ["af_kore"] = 5,
        ["af_nicole"] = 6,
        ["af_nova"] = 7,
        ["af_river"] = 8,
        ["af_sarah"] = 9,
        ["af_sky"] = 10,
        ["am_adam"] = 11,
        ["am_michael"] = 12,
        ["bf_emma"] = 13,
        ["bm_george"] = 14
    };

    private readonly string _modelsRoot;

    public KokoroTtsProvider(string? modelsRoot = null)
    {
        _modelsRoot = string.IsNullOrWhiteSpace(modelsRoot) ? VoiceModelCatalog.DefaultModelsRoot : modelsRoot;
    }

    public string ProviderId => VoiceModelCatalog.TtsProviderKokoro;
    public bool IsOnline => false;

    public string RuntimeExePath => FindSherpaTtsExe(_modelsRoot);
    public string ModelDir => Path.Combine(_modelsRoot, "tts", "kokoro", "model", "kokoro-int8-en-v0_19");

    public static bool TryGetSpeakerId(string? voiceId, out int speakerId)
    {
        if (string.IsNullOrWhiteSpace(voiceId))
        {
            speakerId = 0;
            return false;
        }
        return SpeakerIds.TryGetValue(voiceId.Trim(), out speakerId);
    }

    /// <summary>
    /// Locates a compatible sherpa-onnx v1.x TTS executable (v2.0+ dropped espeak-ng --kokoro-data-dir support,
    /// so any stale sherpa-onnx-v2.* subfolder is intentionally skipped).
    /// </summary>
    public static string FindSherpaTtsExe(string modelsRoot)
    {
        var runtimeRoot = Path.Combine(modelsRoot, "tts", "kokoro", "runtime");
        if (Directory.Exists(runtimeRoot))
        {
            var found = Directory.EnumerateFiles(runtimeRoot, "sherpa-onnx-offline-tts.exe", SearchOption.AllDirectories)
                .Where(p => !IsIncompatibleV2RuntimePath(p))
                .OrderByDescending(p => p.Contains("v1.13.", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(found))
                return found;
        }
        return Path.Combine(runtimeRoot, "bin", "sherpa-onnx-offline-tts.exe");
    }

    public static bool IsIncompatibleV2RuntimePath(string path) =>
        path.Contains("sherpa-onnx-v2.", StringComparison.OrdinalIgnoreCase);

    public static void CleanIncompatibleV2Runtimes(string? modelsRoot = null)
    {
        var runtimeRoot = Path.Combine(
            string.IsNullOrWhiteSpace(modelsRoot) ? VoiceModelCatalog.DefaultModelsRoot : modelsRoot,
            "tts", "kokoro", "runtime");
        if (!Directory.Exists(runtimeRoot)) return;
        foreach (var dir in Directory.EnumerateDirectories(runtimeRoot, "sherpa-onnx-v2.*"))
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    public bool IsAvailableForVoice(string voiceId)
    {
        var desc = VoiceModelCatalog.FindTtsVoice(ProviderId, voiceId);
        // Strictly English Only
        if (desc is null || !string.Equals(desc.LanguageCode, "en", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!TryGetSpeakerId(voiceId, out _))
            return false;
        return File.Exists(RuntimeExePath) &&
               File.Exists(Path.Combine(ModelDir, "model.int8.onnx")) &&
               File.Exists(Path.Combine(ModelDir, "voices.bin")) &&
               File.Exists(Path.Combine(ModelDir, "tokens.txt"));
    }

    public async Task<TtsAudioPayload?> SynthesizeAsync(
        string text,
        string voiceId,
        double speechRate = 1.0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text) || !IsAvailableForVoice(voiceId))
            return null;
        if (!TryGetSpeakerId(voiceId, out int sid))
            return null;

        var exe = RuntimeExePath;
        var modelPath = Path.Combine(ModelDir, "model.int8.onnx");
        var voicesPath = Path.Combine(ModelDir, "voices.bin");
        var tokensPath = Path.Combine(ModelDir, "tokens.txt");
        var dataDir = Path.Combine(ModelDir, "espeak-ng-data");
        double clampedRate = VoiceModelCatalog.ClampSpeechRate(speechRate);

        // Stream WAV strictly into RAM via Windows Named Pipe (zero disk files!)
        var pipeName = $"dp-kokoro-{Guid.NewGuid():N}";
        var pipePath = $@"\\.\pipe\{pipeName}";

        using var pipeServer = new NamedPipeServerStream(
            pipeName,
            PipeDirection.In,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? _modelsRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add($"--kokoro-model={modelPath}");
        psi.ArgumentList.Add($"--kokoro-voices={voicesPath}");
        psi.ArgumentList.Add($"--kokoro-tokens={tokensPath}");
        if (Directory.Exists(dataDir))
            psi.ArgumentList.Add($"--kokoro-data-dir={dataDir}");
        psi.ArgumentList.Add($"--sid={sid}");
        psi.ArgumentList.Add($"--kokoro-length-scale={(1.0 / clampedRate).ToString("0.00", CultureInfo.InvariantCulture)}");
        psi.ArgumentList.Add($"--output-filename={pipePath}");
        psi.ArgumentList.Add(text);

        using var proc = Process.Start(psi);
        if (proc is null) return null;

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        using var wavOut = new MemoryStream();
        var pipeTask = Task.Run(async () =>
        {
            await pipeServer.WaitForConnectionAsync(ct);
            await pipeServer.CopyToAsync(wavOut, ct);
        }, ct);

        var stdOutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stdErrTask = proc.StandardError.ReadToEndAsync(ct);

        await Task.WhenAny(pipeTask, proc.WaitForExitAsync(ct));
        await proc.WaitForExitAsync(ct);
        try { await Task.WhenAll(stdOutTask, stdErrTask); } catch { }
        if (pipeTask.IsCompletedSuccessfully || !pipeTask.IsFaulted)
        {
            try { await pipeTask.WaitAsync(TimeSpan.FromMilliseconds(500), ct); } catch { }
        }

        if (proc.ExitCode != 0 || wavOut.Length < 44)
            return null;

        return new TtsAudioPayload(wavOut.ToArray(), "wav", SampleRate: 24000, Channels: 1, BitsPerSample: 16);
    }
}
