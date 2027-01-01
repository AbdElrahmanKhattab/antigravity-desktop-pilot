using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using DesktopPilot.Core.Audit;

namespace DesktopPilot.App.Native;

/// <summary>
/// RAM-only WIC decoder (supports WebP, PNG, JPEG, BMP) and 1:1 pixel coordinate grid stamper
/// for vision screenshots. Uses color-coded 200px cyan / 100px amber lines and CENTERED intersection
/// badges so multimodal models read exact grid lines and never mistake a border label for a center.
/// </summary>
public static class VisionGridStamper
{
    public const int MinorStepPx = 100;
    public const int MajorStepPx = 200;
    public const int EdgeTickStepPx = 50;
    private const long JpegQuality = 85L;

    private static readonly ImageCodecInfo? JpegCodec = ImageCodecInfo
        .GetImageEncoders()
        .FirstOrDefault(c => string.Equals(c.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Decodes WebP/PNG/JPEG/BMP bytes in RAM into a 32bpp ARGB GDI+ Bitmap via Windows WIC.
    /// Thread-safe on background worker threads.
    /// </summary>
    public static Bitmap? DecodeImageToBitmap(byte[] imageBytes)
    {
        if (imageBytes is null || imageBytes.Length == 0) return null;

        try
        {
            using var ms = new MemoryStream(imageBytes, writable: false);
            var decoder = BitmapDecoder.Create(
                ms,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;

            BitmapSource src = decoder.Frames[0];
            if (src.Format != System.Windows.Media.PixelFormats.Bgra32)
            {
                var converted = new FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                converted.Freeze();
                src = converted;
            }

            int w = src.PixelWidth;
            int h = src.PixelHeight;
            if (w <= 0 || h <= 0) return null;

            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                src.CopyPixels(Int32Rect.Empty, data.Scan0, data.Stride * h, data.Stride);
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }
        catch (Exception ex)
        {
            DiagnosticErrorLogger.Shared.Log("VisionGridStamper.DecodeImageToBitmap", ex);
            return null;
        }
    }

    /// <summary>
    /// Stamps a high-contrast 1:1 coordinate grid:
    /// - Solid CYAN lines every 200 px with CENTERED (x,y) intersection pills
    /// - Dashed AMBER lines at odd 100 px (100, 300, 500, 700, 900...) with centered midline markers
    /// - Bold 100 px edge rulers and 50 px edge ticks
    /// </summary>
    public static (byte[] Bytes, string MimeType, int Width, int Height)? StampCoordinateGrid(byte[] imageBytes, string mimeType)
    {
        using var bmp = DecodeImageToBitmap(imageBytes);
        if (bmp is null) return null;

        int w = bmp.Width;
        int h = bmp.Height;
        if (w < 120 || h < 120) return null;

        try
        {
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            using var majorPen = new Pen(Color.FromArgb(145, 56, 189, 248), 1.2f);   // Antigravity sky cyan #38BDF8
            using var minorPen = new Pen(Color.FromArgb(125, 245, 158, 11), 1.0f)    // High-contrast amber #F59E0B
            {
                DashStyle = DashStyle.Dash,
                DashPattern = [4f, 3f]
            };
            using var tickPen = new Pen(Color.FromArgb(175, 56, 189, 248), 1.3f);
            using var crossPen = new Pen(Color.FromArgb(235, 56, 189, 248), 1.6f);
            using var edgeBg = new SolidBrush(Color.FromArgb(224, 9, 13, 22));        // #090D16
            using var nodeBg = new SolidBrush(Color.FromArgb(195, 9, 13, 22));
            using var cyanText = new SolidBrush(Color.FromArgb(255, 186, 230, 253));  // crisp light cyan
            using var amberText = new SolidBrush(Color.FromArgb(255, 253, 230, 138)); // crisp light amber
            using var edgeFont = new Font("Segoe UI", 11.5f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            using var nodeFont = new Font("Segoe UI", 9.5f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);

            // 1. Vertical and horizontal grid lines every 100 px (200px cyan solid, odd-100px amber dashed)
            for (int x = MinorStepPx; x < w; x += MinorStepPx)
            {
                bool isMajor = x % MajorStepPx == 0;
                g.DrawLine(isMajor ? majorPen : minorPen, x, 0, x, h);
            }

            for (int y = MinorStepPx; y < h; y += MinorStepPx)
            {
                bool isMajor = y % MajorStepPx == 0;
                g.DrawLine(isMajor ? majorPen : minorPen, 0, y, w, y);
            }

            // 2. 50 px edge ticks along all four borders
            for (int x = EdgeTickStepPx; x < w; x += EdgeTickStepPx)
            {
                g.DrawLine(tickPen, x, 0, x, 8);
                g.DrawLine(tickPen, x, h - 8, x, h);
            }

            for (int y = EdgeTickStepPx; y < h; y += EdgeTickStepPx)
            {
                g.DrawLine(tickPen, 0, y, 8, y);
                g.DrawLine(tickPen, w - 8, y, w, y);
            }

            // 3. Edge ruler labels every 100 px (top, bottom, left, right), color-coded cyan vs amber
            for (int x = MinorStepPx; x < w - 20; x += MinorStepPx)
            {
                bool isMajor = x % MajorStepPx == 0;
                var label = x.ToString();
                var sz = g.MeasureString(label, edgeFont);
                float bw = sz.Width + 4f;
                float bh = sz.Height;
                float bx = Math.Clamp(x - bw / 2f, 2f, w - bw - 2f);
                var brush = isMajor ? cyanText : amberText;

                g.FillRectangle(edgeBg, bx, 2f, bw, bh);
                g.DrawString(label, edgeFont, brush, bx + 2f, 2f);

                g.FillRectangle(edgeBg, bx, h - bh - 2f, bw, bh);
                g.DrawString(label, edgeFont, brush, bx + 2f, h - bh - 2f);
            }

            for (int y = MinorStepPx; y < h - 16; y += MinorStepPx)
            {
                bool isMajor = y % MajorStepPx == 0;
                var label = y.ToString();
                var sz = g.MeasureString(label, edgeFont);
                float bw = sz.Width + 4f;
                float bh = sz.Height;
                float by = Math.Clamp(y - bh / 2f, 18f, h - bh - 18f);
                var brush = isMajor ? cyanText : amberText;

                g.FillRectangle(edgeBg, 2f, by, bw, bh);
                g.DrawString(label, edgeFont, brush, 4f, by);

                g.FillRectangle(edgeBg, w - bw - 2f, by, bw, bh);
                g.DrawString(label, edgeFont, brush, w - bw, by);
            }

            // 4. CENTERED interior intersection pills every 200 px (centered right on the (x,y) crossing so
            //    the label never drifts into the square to the right!)
            for (int x = MajorStepPx; x < w - 40; x += MajorStepPx)
            {
                for (int y = MajorStepPx; y < h - 30; y += MajorStepPx)
                {
                    var label = $"{x},{y}";
                    var sz = g.MeasureString(label, nodeFont);
                    float bw = sz.Width + 2f;
                    float bh = sz.Height;
                    float bx = x - bw / 2f;
                    float by = y - bh / 2f;

                    g.DrawLine(crossPen, x - (bw / 2f) - 5f, y, x + (bw / 2f) + 5f, y);
                    g.DrawLine(crossPen, x, y - (bh / 2f) - 4f, x, y + (bh / 2f) + 4f);
                    g.FillRectangle(nodeBg, bx, by, bw, bh);
                    g.DrawString(label, nodeFont, cyanText, bx + 1f, by);
                }
            }

            // 5. Centered odd-100px amber markers along midline (y = 500 or nearest odd-100 midline)
            int midY = Math.Clamp(((h / 2) / MajorStepPx) * MajorStepPx + MinorStepPx, MinorStepPx, h - MinorStepPx);
            for (int x = MinorStepPx; x < w - 30; x += MajorStepPx)
            {
                var label = $"{x},{midY}";
                var sz = g.MeasureString(label, nodeFont);
                float bw = sz.Width + 2f;
                float bh = sz.Height;
                float bx = x - bw / 2f;
                float by = midY - bh / 2f;
                g.FillRectangle(nodeBg, bx, by, bw, bh);
                g.DrawString(label, nodeFont, amberText, bx + 1f, by);
            }

            using var outMs = new MemoryStream();
            if (JpegCodec is not null)
            {
                using var ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
                bmp.Save(outMs, JpegCodec, ep);
                return (outMs.ToArray(), "image/jpeg", w, h);
            }

            bmp.Save(outMs, ImageFormat.Png);
            return (outMs.ToArray(), "image/png", w, h);
        }
        catch (Exception ex)
        {
            DiagnosticErrorLogger.Shared.Log("VisionGridStamper.StampCoordinateGrid", ex);
            return null;
        }
    }
}
