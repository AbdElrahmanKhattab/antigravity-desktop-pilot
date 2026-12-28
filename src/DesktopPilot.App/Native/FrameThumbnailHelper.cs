using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using DesktopPilot.Core.Mcp;

namespace DesktopPilot.App.Native;

/// <summary>
/// Captures a fast 16x16 grayscale thumbnail (256 bytes) of a window strictly in RAM
/// for local FrameStuckDetector comparisons (< 2 ms, zero disk writes).
/// </summary>
public static class FrameThumbnailHelper
{
    public static byte[]? Capture16x16Grayscale(long hwnd)
    {
        var rect = WindowFocusHelper.TryGetWindowRect(hwnd);
        if (rect is not { W: > 16, H: > 16 } r) return null;

        try
        {
            using var full = new Bitmap(r.W, r.H, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(full))
            {
                g.CopyFromScreen(r.X, r.Y, 0, 0, new Size(r.W, r.H), CopyPixelOperation.SourceCopy);
            }

            using var thumb = new Bitmap(FrameStuckDetector.FrameSide, FrameStuckDetector.FrameSide, PixelFormat.Format24bppRgb);
            using (var tg = Graphics.FromImage(thumb))
            {
                tg.InterpolationMode = InterpolationMode.Bilinear;
                tg.DrawImage(full, 0, 0, FrameStuckDetector.FrameSide, FrameStuckDetector.FrameSide);
            }

            var result = new byte[FrameStuckDetector.FrameLength];
            int idx = 0;
            for (int y = 0; y < FrameStuckDetector.FrameSide; y++)
            {
                for (int x = 0; x < FrameStuckDetector.FrameSide; x++)
                {
                    var px = thumb.GetPixel(x, y);
                    result[idx++] = (byte)((px.R * 299 + px.G * 587 + px.B * 114) / 1000);
                }
            }
            return result;
        }
        catch
        {
            return null;
        }
    }
}
