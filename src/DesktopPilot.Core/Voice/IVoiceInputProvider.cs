namespace DesktopPilot.Core.Voice;

/// <summary>
/// Pluggable local speech-to-text boundary for Phase 2 (e.g., Vulkan whisper.cpp).
/// Phase 1 ships with NullVoiceInputProvider while keeping the seam clean.
/// </summary>
public interface IVoiceInputProvider
{
    bool IsAvailable { get; }
    string ProviderName { get; }
    Task<string?> TranscribeWavAsync(string wavPath, string? initialPrompt = null, CancellationToken ct = default);
    Task<string?> TranscribeWavStreamAsync(Stream wavStream, string? initialPrompt = null, CancellationToken ct = default);
}

public sealed class NullVoiceInputProvider : IVoiceInputProvider
{
    public bool IsAvailable => false;
    public string ProviderName => "Phase1-TextOnly";
    public Task<string?> TranscribeWavAsync(string wavPath, string? initialPrompt = null, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);
    public Task<string?> TranscribeWavStreamAsync(Stream wavStream, string? initialPrompt = null, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);
}
