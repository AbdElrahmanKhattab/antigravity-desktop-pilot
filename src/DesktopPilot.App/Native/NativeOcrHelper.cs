using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace DesktopPilot.App.Native;

public sealed record OcrWordHit(string Text, int X, int Y, int Width, int Height);

/// <summary>
/// Native Windows.Media.Ocr helper — runs strictly in RAM with zero PowerShell spawn
/// and zero network traffic.
/// </summary>
public static class NativeOcrHelper
{
    public static async Task<IReadOnlyList<OcrWordHit>> RecognizePngAsync(byte[] pngBytes, CancellationToken ct = default)
    {
        var results = new List<OcrWordHit>();
        if (pngBytes.Length == 0) return results;

        try
        {
            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is null) return results;

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(pngBytes.AsBuffer()).AsTask(ct);
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
            using var bitmap = await decoder.GetSoftwareBitmapAsync().AsTask(ct);
            var ocrResult = await engine.RecognizeAsync(bitmap).AsTask(ct);

            foreach (var line in ocrResult.Lines)
            {
                foreach (var word in line.Words)
                {
                    var r = word.BoundingRect;
                    results.Add(new OcrWordHit(
                        word.Text,
                        (int)Math.Round(r.X),
                        (int)Math.Round(r.Y),
                        (int)Math.Round(r.Width),
                        (int)Math.Round(r.Height)));
                }
            }
        }
        catch
        {
            // OCR unavailable or invalid image bytes — caller falls back cleanly.
        }

        return results;
    }
}
