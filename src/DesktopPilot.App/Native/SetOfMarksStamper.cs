using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using DesktopPilot.Core.Mcp;

namespace DesktopPilot.App.Native;

/// <summary>
/// Stamps numbered Antigravity-cyan Set-of-Marks badges onto a cropped window image in RAM
/// (scaled to max 1600px width) for bounded visual fallback when OCR/UIA cannot resolve a control.
/// </summary>
public static class SetOfMarksStamper
{
    public const int MaxWidthPx = 1600;

    public static byte[]? StampInRam(byte[] pngBytes, PixelRect windowRect, IReadOnlyList<SetOfMarksTag> tags)
    {
        if (pngBytes.Length == 0 || tags.Count == 0 || windowRect.IsEmpty) return null;

        try
        {
            using var inMs = new MemoryStream(pngBytes, writable: false);
            using var src = new Bitmap(inMs);

            double scale = src.Width > MaxWidthPx ? (double)MaxWidthPx / src.Width : 1.0;
            int outW = Math.Max(1, (int)Math.Round(src.Width * scale));
            int outH = Math.Max(1, (int)Math.Round(src.Height * scale));

            using var canvas = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(canvas);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(src, 0, 0, outW, outH);

            using var boxPen = new Pen(Color.FromArgb(215, 56, 189, 248), 1.5f); // #38BDF8
            using var badgeBg = new SolidBrush(Color.FromArgb(235, 9, 13, 22));  // #090D16
            using var badgeBorder = new Pen(Color.FromArgb(255, 56, 189, 248), 1.2f);
            using var textBrush = new SolidBrush(Color.FromArgb(255, 248, 250, 252)); // #F8FAFC
            using var font = new Font("Segoe UI", 9.5f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);

            foreach (var tag in tags)
            {
                float x = (float)((tag.Bounds.Left - windowRect.Left) * scale);
                float y = (float)((tag.Bounds.Top - windowRect.Top) * scale);
                float w = (float)(tag.Bounds.Width * scale);
                float h = (float)(tag.Bounds.Height * scale);
                if (w < 4 || h < 4 || x >= outW || y >= outH || x + w <= 0 || y + h <= 0) continue;

                g.DrawRectangle(boxPen, x, y, w, h);

                string label = tag.TagId.ToString();
                var textSize = g.MeasureString(label, font);
                float bw = Math.Max(18f, textSize.Width + 4f);
                float bh = Math.Max(14f, textSize.Height);
                float bx = Math.Clamp(x, 0f, Math.Max(0f, outW - bw));
                float by = Math.Clamp(y - bh + 2f, 0f, Math.Max(0f, outH - bh));

                g.FillRectangle(badgeBg, bx, by, bw, bh);
                g.DrawRectangle(badgeBorder, bx, by, bw, bh);
                g.DrawString(label, font, textBrush, bx + 2f, by + 1f);
            }

            using var outMs = new MemoryStream();
            canvas.Save(outMs, ImageFormat.Png);
            return outMs.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
