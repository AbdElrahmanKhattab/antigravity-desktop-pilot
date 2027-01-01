using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DesktopPilot.Core.Mcp;

public sealed record ScreenWriteCommand(
    string Text,
    string? Title,
    string TextColor,
    string BackgroundColor,
    string? BorderColor,
    double FontSize,
    string Style,
    string Position,
    int? X,
    int? Y,
    bool Typewriter,
    int DurationMs);

public sealed record ScreenClearCommand(bool IncludeCursor);

public sealed record PilotCursorCommand(
    string Action,
    int X,
    int Y,
    string Color,
    string? Label,
    int SpeedMs,
    int DurationMs);

public static class OverlayColorParser
{
    private static readonly Regex HexPattern = new(@"^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> NamedColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = "#EF4444",
        ["crimson"] = "#E11D48",
        ["coral"] = "#F43F5E",
        ["rose"] = "#FB7185",
        ["orange"] = "#F97316",
        ["amber"] = "#F59E0B",
        ["yellow"] = "#FACC15",
        ["gold"] = "#EAB308",
        ["green"] = "#22C55E",
        ["emerald"] = "#10B981",
        ["lime"] = "#84CC16",
        ["teal"] = "#14B8A6",
        ["cyan"] = "#38BDF8",
        ["sky"] = "#38BDF8",
        ["blue"] = "#3B82F6",
        ["indigo"] = "#6366F1",
        ["purple"] = "#A855F7",
        ["violet"] = "#8B5CF6",
        ["pink"] = "#EC4899",
        ["magenta"] = "#D946EF",
        ["white"] = "#F8FAFC",
        ["black"] = "#F20A0A0C",
        ["solid_black"] = "#FF000000",
        ["dark"] = "#F0090D16",
        ["navy"] = "#F00F172A",
        ["slate"] = "#EA1E293B",
        ["gray"] = "#94A3B8",
        ["grey"] = "#94A3B8",
        ["glass"] = "#CC090D16",
        ["transparent"] = "#00000000",
        ["none"] = "#00000000"
    };

    public static string ParseHex(string? input, string fallback)
    {
        if (string.IsNullOrWhiteSpace(input)) return fallback;
        var trimmed = input.Trim();
        if (NamedColors.TryGetValue(trimmed, out var named)) return named;
        if (HexPattern.IsMatch(trimmed)) return trimmed.ToUpperInvariant();
        if (HexPattern.IsMatch("#" + trimmed)) return ("#" + trimmed).ToUpperInvariant();
        return fallback;
    }

    public static bool ContainsArabic(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
        {
            if ((ch >= '\u0600' && ch <= '\u06FF') || (ch >= '\u0750' && ch <= '\u077F') || (ch >= '\u08A0' && ch <= '\u08FF'))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Prevents unreadable same-luminance overlays (e.g. black text on black background or white on white).
    /// </summary>
    public static string EnsureReadableContrast(string textHex, string bgHex)
    {
        if (!TryParseArgb(bgHex, out byte bgA, out byte bgR, out byte bgG, out byte bgB) || bgA < 120)
            return textHex; // transparent background keeps user/caller text color

        if (!TryParseArgb(textHex, out _, out byte tR, out byte tG, out byte tB))
            return textHex;

        double lBg = RelativeLuminance(bgR, bgG, bgB);
        double lTxt = RelativeLuminance(tR, tG, tB);
        double ratio = (Math.Max(lBg, lTxt) + 0.05) / (Math.Min(lBg, lTxt) + 0.05);
        if (ratio >= 2.6) return textHex;

        return lBg >= 0.45 ? "#0A0A0C" : "#F8FAFC";
    }

    private static double RelativeLuminance(byte r, byte g, byte b) =>
        (0.2126 * (r / 255.0)) + (0.7152 * (g / 255.0)) + (0.0722 * (b / 255.0));

    private static bool TryParseArgb(string hex, out byte a, out byte r, out byte g, out byte b)
    {
        a = 255; r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var h = hex.Trim().TrimStart('#');
        try
        {
            if (h.Length == 3)
            {
                r = Convert.ToByte(new string(h[0], 2), 16);
                g = Convert.ToByte(new string(h[1], 2), 16);
                b = Convert.ToByte(new string(h[2], 2), 16);
                return true;
            }
            if (h.Length == 6)
            {
                r = Convert.ToByte(h[..2], 16);
                g = Convert.ToByte(h[2..4], 16);
                b = Convert.ToByte(h[4..6], 16);
                return true;
            }
            if (h.Length == 8)
            {
                a = Convert.ToByte(h[..2], 16);
                r = Convert.ToByte(h[2..4], 16);
                g = Convert.ToByte(h[4..6], 16);
                b = Convert.ToByte(h[6..8], 16);
                return true;
            }
        }
        catch { }
        return false;
    }
}

public static class OverlayShapeParser
{
    public static string Parse(string? rawStyle, string text, string? title)
    {
        var norm = (rawStyle ?? "").Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        if (string.IsNullOrEmpty(norm))
            return (text.Contains('\n') || text.Length > 75 || title is not null) ? "card" : "pill";

        return norm switch
        {
            "box" or "rect" or "rectangle" or "panel" => "rectangle",
            "square" => "square",
            "circle" or "round" or "dot" => "circle",
            "pill" or "oval" or "capsule" => "pill",
            "card" => "card",
            "subtitle" or "caption" => "subtitle",
            "minimal" or "plain" or "transparent" => "minimal",
            _ => (text.Contains('\n') || text.Length > 75 || title is not null) ? "card" : "pill"
        };
    }
}

public static class OverlayFontSizeParser
{
    public const double MinFontSize = 14.0;
    public const double MaxFontSize = 96.0;

    public static double Parse(JsonNode? node, double defaultSize = 40.0)
    {
        if (node is null) return defaultSize;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<double>(out var d)) return Math.Clamp(d, MinFontSize, MaxFontSize);
            if (val.TryGetValue<int>(out var i)) return Math.Clamp(i, MinFontSize, MaxFontSize);
            if (val.TryGetValue<string>(out var s))
            {
                var norm = s.Trim().ToLowerInvariant();
                if (double.TryParse(norm.TrimEnd('p', 'x', 't'), System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                    return Math.Clamp(parsed, MinFontSize, MaxFontSize);

                return norm switch
                {
                    "xs" or "tiny" => 18.0,
                    "sm" or "small" => 24.0,
                    "md" or "medium" or "normal" => 36.0,
                    "lg" or "large" or "big" => 48.0,
                    "xl" or "huge" => 64.0,
                    "xxl" or "giant" => 80.0,
                    _ => defaultSize
                };
            }
        }
        return defaultSize;
    }
}

public readonly record struct OverlayDipPoint(double X, double Y);

public readonly record struct OverlayDipRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

public enum OverlayCursorOwner
{
    None,
    Pilot,
    Intent
}

/// <summary>
/// Pure coordinate math for a single spanning PerMonitorV2 overlay Window.
/// Converts physical screen pixels to overlay-relative Canvas DIPs by subtracting
/// the overlay window's physical top-left origin in double precision (avoiding Int32 overflow)
/// and applying the window's own TransformFromDevice scale (never dividing by a secondary monitor's DPI directly).
/// </summary>
public static class OverlayCoordinateMath
{
    public static OverlayDipPoint PhysicalPointToOverlayDip(
        int physX,
        int physY,
        int windowPhysOriginX,
        int windowPhysOriginY,
        double windowScaleX,
        double windowScaleY) =>
        new((((double)physX - windowPhysOriginX) * windowScaleX),
            (((double)physY - windowPhysOriginY) * windowScaleY));

    public static OverlayDipRect PhysicalRectToOverlayDip(
        int physX,
        int physY,
        int physWidth,
        int physHeight,
        int windowPhysOriginX,
        int windowPhysOriginY,
        double windowScaleX,
        double windowScaleY,
        double minWidth = 0,
        double minHeight = 0) =>
        new((((double)physX - windowPhysOriginX) * windowScaleX),
            (((double)physY - windowPhysOriginY) * windowScaleY),
            Math.Max(minWidth, (double)physWidth * windowScaleX),
            Math.Max(minHeight, (double)physHeight * windowScaleY));

    public static OverlayDipPoint ClampToCanvas(
        double dipX,
        double dipY,
        double itemWidth,
        double itemHeight,
        double canvasWidth,
        double canvasHeight,
        double margin = 12.0) =>
        new(Math.Clamp(dipX, margin, Math.Max(margin, canvasWidth - itemWidth - margin)),
            Math.Clamp(dipY, margin, Math.Max(margin, canvasHeight - itemHeight - margin)));
}
