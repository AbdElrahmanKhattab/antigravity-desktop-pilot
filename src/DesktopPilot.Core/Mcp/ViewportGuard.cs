namespace DesktopPilot.Core.Mcp;

public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static PixelRect FromBounds(int x, int y, int width, int height) =>
        new(x, y, x + Math.Max(0, width), y + Math.Max(0, height));
}

/// <summary>
/// Clips web/UI element bounds to the actual scrollable DocumentControl viewport
/// (preventing clicks on scrolled-under browser chrome such as the bookmarks bar)
/// and checks ElementFromPoint occlusion results before clicking.
/// </summary>
public static class ViewportGuard
{
    public static PixelRect Intersect(PixelRect windowRect, PixelRect documentRect)
    {
        if (windowRect.IsEmpty) return default;
        if (documentRect.IsEmpty) return windowRect;

        int left = Math.Max(windowRect.Left, documentRect.Left);
        int top = Math.Max(windowRect.Top, documentRect.Top);
        int right = Math.Min(windowRect.Right, documentRect.Right);
        int bottom = Math.Min(windowRect.Bottom, documentRect.Bottom);
        return right > left && bottom > top ? new PixelRect(left, top, right, bottom) : default;
    }

    public static bool IsElementVisibleInViewport(PixelRect elementRect, PixelRect viewport)
    {
        if (elementRect.IsEmpty || viewport.IsEmpty) return false;
        int centerX = elementRect.Left + (elementRect.Width / 2);
        int centerY = elementRect.Top + (elementRect.Height / 2);
        return IsPointInsideViewport(centerX, centerY, viewport);
    }

    public static bool IsPointInsideViewport(int x, int y, PixelRect viewport)
    {
        if (viewport.IsEmpty) return false;
        return x >= viewport.Left && x < viewport.Right && y >= viewport.Top && y < viewport.Bottom;
    }

    public static bool IsOcclusionMatch(
        string? expectedName,
        string? expectedControlType,
        string? hitName,
        string? hitControlType)
    {
        if (string.IsNullOrWhiteSpace(expectedName) && string.IsNullOrWhiteSpace(expectedControlType))
            return true;

        var expName = expectedName?.Trim() ?? "";
        var actName = hitName?.Trim() ?? "";
        if (!string.IsNullOrEmpty(expName) && !string.IsNullOrEmpty(actName))
        {
            if (actName.Contains(expName, StringComparison.OrdinalIgnoreCase) ||
                expName.Contains(actName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(expectedControlType) && !string.IsNullOrWhiteSpace(hitControlType))
        {
            if (string.Equals(expectedControlType.Trim(), hitControlType.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrEmpty(expName))
            {
                return true;
            }
        }

        return false;
    }
}
