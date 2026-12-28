namespace DesktopPilot.Core.Mcp;

/// <summary>
/// Fast local 16x16 grayscale frame-diff stuck detector (256 bytes, zero LLM cost).
/// Flags "stuck" when consecutive actions produce neither pixel change nor UIA change.
/// </summary>
public sealed class FrameStuckDetector
{
    public const int FrameSide = 16;
    public const int FrameLength = FrameSide * FrameSide;

    private readonly double _diffThreshold;
    private readonly int _stuckAfterCount;
    private byte[]? _previousFrame;
    private int _consecutiveNoChange;

    public int ConsecutiveNoChange => _consecutiveNoChange;
    public bool IsStuck => _consecutiveNoChange >= _stuckAfterCount;

    public FrameStuckDetector(double diffThreshold = 1.5, int stuckAfterCount = 2)
    {
        _diffThreshold = Math.Max(0.0, diffThreshold);
        _stuckAfterCount = Math.Max(1, stuckAfterCount);
    }

    public static double MeanAbsoluteDiff(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
    {
        if (before.Length == 0 || before.Length != after.Length)
            return double.MaxValue;

        long sum = 0;
        for (int i = 0; i < before.Length; i++)
            sum += Math.Abs(before[i] - after[i]);

        return (double)sum / before.Length;
    }

    public bool RecordAction(ReadOnlySpan<byte> afterFrame, bool uiaChanged = false)
    {
        if (afterFrame.Length != FrameLength)
        {
            Reset();
            return false;
        }

        if (_previousFrame is null)
        {
            _previousFrame = afterFrame.ToArray();
            _consecutiveNoChange = 0;
            return false;
        }

        double diff = MeanAbsoluteDiff(_previousFrame, afterFrame);
        afterFrame.CopyTo(_previousFrame);

        if (uiaChanged || diff > _diffThreshold)
        {
            _consecutiveNoChange = 0;
            return false;
        }

        _consecutiveNoChange++;
        return IsStuck;
    }

    public void Reset()
    {
        _previousFrame = null;
        _consecutiveNoChange = 0;
    }
}
