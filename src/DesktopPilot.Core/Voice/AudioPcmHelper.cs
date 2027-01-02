namespace DesktopPilot.Core.Voice;

/// <summary>
/// Pure-C# RAM-only PCM16 audio utilities (zero disk I/O).
/// </summary>
public static class AudioPcmHelper
{
    /// <summary>
    /// Strips leading and trailing near-silence from PCM16 audio strictly in RAM
    /// (keeps 30ms lead-in and 120ms tail, matching OpenUltron's trim() — cuts ~1s dead air Edge TTS adds per sentence).
    /// </summary>
    public static byte[] TrimSilencePcm16(
        byte[] pcm,
        int sampleRate,
        int channels,
        int bitsPerSample,
        short threshold = 328)
    {
        if (bitsPerSample != 16 || pcm.Length < 4 || sampleRate < 8000 || channels < 1)
            return pcm;

        int frameBytes = channels * 2;
        int totalFrames = pcm.Length / frameBytes;
        if (totalFrames <= 0) return pcm;

        int firstLoud = -1;
        int lastLoud = -1;
        for (int f = 0; f < totalFrames; f++)
        {
            int offset = f * frameBytes;
            int sum = 0;
            for (int c = 0; c < channels; c++)
            {
                short s = (short)(pcm[offset + c * 2] | (pcm[offset + c * 2 + 1] << 8));
                sum += Math.Abs(s == short.MinValue ? short.MaxValue : s);
            }
            if (sum / channels > threshold)
            {
                if (firstLoud < 0) firstLoud = f;
                lastLoud = f;
            }
        }

        if (firstLoud < 0)
            return pcm;

        int leadFrames = (int)(sampleRate * 0.03);
        int tailFrames = (int)(sampleRate * 0.12);
        int startFrame = Math.Max(0, firstLoud - leadFrames);
        int endFrame = Math.Min(totalFrames - 1, lastLoud + tailFrames);
        int byteStart = startFrame * frameBytes;
        int byteLen = (endFrame - startFrame + 1) * frameBytes;

        if (byteStart == 0 && byteLen >= pcm.Length)
            return pcm;

        var trimmed = new byte[byteLen];
        Buffer.BlockCopy(pcm, byteStart, trimmed, 0, byteLen);
        return trimmed;
    }
}
