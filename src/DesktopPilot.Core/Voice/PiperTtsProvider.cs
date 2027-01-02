using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace DesktopPilot.Core.Voice;

/// <summary>
/// Offline Piper neural TTS provider using an on-demand SHA-256 verified Windows x64 piper.exe runtime
/// under %LOCALAPPDATA%\AntigravityDesktopPilot\models\tts\piper\runtime\.
/// Keeps a warm resident piper.exe (--output-raw) process alive per (voiceId, lengthScale) so consecutive
/// sentences skip ONNX model reload (~1.5s faster per sentence), streaming raw PCM16 strictly in RAM (zero disk .wav files).
/// </summary>
public sealed class PiperTtsProvider : IVoiceOutputProvider, IDisposable
{
    private const int FirstChunkTimeoutMs = 8000;
    private const int InterChunkDrainTimeoutMs = 75;

    private readonly string _modelsRoot;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Process? _residentProc;
    private Channel<byte[]>? _residentChannel;
    private string? _residentKey;
    private int _residentSampleRate = 22050;
    private bool _disposed;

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

    /// <summary>
    /// Older Windows piper.exe builds (2023.11.14-2) abort with exit code -1073740791 if phoneme_id_map
    /// contains multi-codepoint keys. Keeps the original SHA-256 verified .onnx.json untouched and
    /// generates a sanitized .compat.json sidecar only when needed.
    /// </summary>
    public static string EnsureCompatibleConfigPath(string configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
            return configPath;

        try
        {
            var raw = File.ReadAllText(configPath, Encoding.UTF8);
            if (JsonNode.Parse(raw) is not JsonObject root ||
                root["phoneme_id_map"] is not JsonObject idMap)
            {
                return configPath;
            }

            var multiCodepointKeys = idMap
                .Select(kv => kv.Key)
                .Where(k => k.EnumerateRunes().Count() > 1)
                .ToList();

            if (multiCodepointKeys.Count == 0)
                return configPath;

            var compatPath = configPath.EndsWith(".onnx.json", StringComparison.OrdinalIgnoreCase)
                ? configPath[..^".onnx.json".Length] + ".compat.json"
                : configPath + ".compat.json";

            if (File.Exists(compatPath) &&
                File.GetLastWriteTimeUtc(compatPath) >= File.GetLastWriteTimeUtc(configPath))
            {
                return compatPath;
            }

            foreach (var badKey in multiCodepointKeys)
                idMap.Remove(badKey);

            var tmp = $"{compatPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmp, compatPath, overwrite: true);
            return compatPath;
        }
        catch
        {
            return configPath;
        }
    }

    public async Task WarmUpAsync(string? voiceId = null, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(voiceId) || !IsAvailableForVoice(voiceId))
            return;

        try
        {
            // Synthesize a tiny token once in RAM so the resident ONNX model stays warm for real replies
            await SynthesizeAsync("Ready.", voiceId, 1.0, ct);
        }
        catch
        {
            // Non-fatal warmup
        }
    }

    public async Task<TtsAudioPayload?> SynthesizeAsync(
        string text,
        string voiceId,
        double speechRate = 1.0,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(text) || !IsAvailableForVoice(voiceId))
            return null;

        var singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (singleLine.Length == 0) return null;

        double clampedRate = VoiceModelCatalog.ClampSpeechRate(speechRate);
        double lengthScale = Math.Clamp(1.0 / clampedRate, 0.70, 1.35);
        string key = $"{voiceId}|{lengthScale.ToString("0.00", CultureInfo.InvariantCulture)}";

        await _gate.WaitAsync(ct);
        try
        {
            if (_disposed) return null;

            if (!EnsureResidentProcess(voiceId, lengthScale, key))
                return null;

            var proc = _residentProc!;
            var channel = _residentChannel!;

            // Drain any stale trailing bytes before starting this utterance
            while (channel.Reader.TryRead(out _)) { }

            await proc.StandardInput.WriteLineAsync(singleLine.AsMemory(), ct);
            await proc.StandardInput.FlushAsync(ct);

            using var pcmOut = new MemoryStream();
            while (true)
            {
                int timeoutMs = pcmOut.Length == 0 ? FirstChunkTimeoutMs : InterChunkDrainTimeoutMs;
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(timeoutMs);
                try
                {
                    if (!await channel.Reader.WaitToReadAsync(waitCts.Token))
                        break; // Process exited

                    while (channel.Reader.TryRead(out var chunk))
                        pcmOut.Write(chunk, 0, chunk.Length);
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested)
                    {
                        // Reset resident process on caller cancellation so leftover PCM never leaks into next sentence
                        ResetResidentProcess();
                        throw;
                    }
                    break; // Inter-chunk idle drain reached -> utterance complete
                }
            }

            if (pcmOut.Length == 0)
            {
                ResetResidentProcess();
                return null;
            }

            return new TtsAudioPayload(pcmOut.ToArray(), "pcm16", SampleRate: _residentSampleRate, Channels: 1, BitsPerSample: 16);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            ResetResidentProcess();
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool EnsureResidentProcess(string voiceId, double lengthScale, string key)
    {
        if (_residentProc is not null && !_residentProc.HasExited &&
            string.Equals(_residentKey, key, StringComparison.Ordinal))
        {
            return true;
        }

        ResetResidentProcess();

        var exe = RuntimeExePath;
        var model = GetVoiceModelPath(voiceId);
        var cfg = EnsureCompatibleConfigPath(GetVoiceConfigPath(voiceId));
        _residentSampleRate = ReadSampleRateFromConfig(cfg);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"--model \"{model}\" --config \"{cfg}\" --output-raw --length_scale {lengthScale.ToString("0.00", CultureInfo.InvariantCulture)} --sentence_silence 0.05 --quiet",
            WorkingDirectory = Path.GetDirectoryName(exe) ?? _modelsRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };

        var proc = Process.Start(psi);
        if (proc is null) return false;

        var ch = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
        _ = Task.Run(() =>
        {
            var buf = new byte[16384];
            try
            {
                int n;
                while ((n = proc.StandardOutput.BaseStream.Read(buf, 0, buf.Length)) > 0)
                {
                    var copy = new byte[n];
                    Buffer.BlockCopy(buf, 0, copy, 0, n);
                    ch.Writer.TryWrite(copy);
                }
            }
            catch { }
            finally
            {
                ch.Writer.TryComplete();
            }
        });

        // Drain stderr so Piper never blocks on a full stderr pipe
        _ = Task.Run(async () =>
        {
            try { await proc.StandardError.ReadToEndAsync(); } catch { }
        });

        _residentProc = proc;
        _residentChannel = ch;
        _residentKey = key;
        return true;
    }

    private void ResetResidentProcess()
    {
        var proc = _residentProc;
        _residentProc = null;
        _residentChannel = null;
        _residentKey = null;
        if (proc is not null)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { proc.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ResetResidentProcess();
        _gate.Dispose();
    }
}
