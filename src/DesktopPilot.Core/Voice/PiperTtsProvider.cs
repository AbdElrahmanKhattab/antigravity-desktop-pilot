using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace DesktopPilot.Core.Voice;

/// <summary>
/// Offline Piper neural TTS provider using an on-demand SHA-256 verified Windows x64 piper.exe runtime
/// under %LOCALAPPDATA%\AntigravityDesktopPilot\models\tts\piper\runtime\.
/// Pipes UTF-8 text over stdin and reads raw 16-bit PCM directly from stdout strictly in RAM (zero disk .wav files).
/// </summary>
public sealed class PiperTtsProvider : IVoiceOutputProvider
{
    private readonly string _modelsRoot;

    public PiperTtsProvider(string? modelsRoot = null)
    {
        _modelsRoot = string.IsNullOrWhiteSpace(modelsRoot) ? VoiceModelCatalog.DefaultModelsRoot : modelsRoot;
    }

    public string ProviderId => VoiceModelCatalog.TtsProviderPiper;
    public bool IsOnline => false;

    public string RuntimeExePath => FindPiperExe(_modelsRoot);

    public string GetVoiceModelPath(string voiceId) =>
        Path.Combine(_modelsRoot, "tts", "piper", "voices", $"{voiceId}.onnx");

    public string GetVoiceConfigPath(string voiceId) =>
        Path.Combine(_modelsRoot, "tts", "piper", "voices", $"{voiceId}.onnx.json");

    public bool IsAvailableForVoice(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        if (VoiceModelCatalog.FindTtsVoice(ProviderId, voiceId) is null) return false;
        return File.Exists(RuntimeExePath) &&
               File.Exists(GetVoiceModelPath(voiceId)) &&
               File.Exists(GetVoiceConfigPath(voiceId));
    }

    public static string FindPiperExe(string modelsRoot)
    {
        string[] candidates =
        [
            Path.Combine(modelsRoot, "tts", "piper", "runtime", "piper", "piper.exe"),
            Path.Combine(modelsRoot, "tts", "piper", "runtime", "piper.exe")
        ];
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    public static int ReadSampleRateFromConfig(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return 22050;
            var node = JsonNode.Parse(File.ReadAllText(configPath));
            var sr = node?["audio"]?["sample_rate"]?.GetValue<int?>();
            return sr is >= 8000 and <= 48000 ? sr.Value : 22050;
        }
        catch
        {
            return 22050;
        }
    }

    public async Task<TtsAudioPayload?> SynthesizeAsync(
        string text,
        string voiceId,
        double speechRate = 1.0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text) || !IsAvailableForVoice(voiceId))
            return null;

        var exe = RuntimeExePath;
        var model = GetVoiceModelPath(voiceId);
        var cfg = GetVoiceConfigPath(voiceId);
        int sampleRate = ReadSampleRateFromConfig(cfg);

        double clampedRate = VoiceModelCatalog.ClampSpeechRate(speechRate);
        // Piper length_scale is inverse of speed (<1.0 = faster, >1.0 = slower)
        double lengthScale = Math.Clamp(1.0 / clampedRate, 0.70, 1.35);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"--model \"{model}\" --config \"{cfg}\" --output-raw --length_scale {lengthScale.ToString("0.00", CultureInfo.InvariantCulture)}",
            WorkingDirectory = Path.GetDirectoryName(exe) ?? _modelsRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };

        using var proc = Process.Start(psi);
        if (proc is null) return null;

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        using var pcmOut = new MemoryStream();
        var readTask = proc.StandardOutput.BaseStream.CopyToAsync(pcmOut, ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);

        await proc.StandardInput.WriteLineAsync(text.AsMemory(), ct);
        await proc.StandardInput.FlushAsync(ct);
        proc.StandardInput.Close();

        await Task.WhenAll(readTask, errTask);
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0 || pcmOut.Length == 0)
            return null;

        return new TtsAudioPayload(pcmOut.ToArray(), "pcm16", SampleRate: sampleRate, Channels: 1, BitsPerSample: 16);
    }
}
