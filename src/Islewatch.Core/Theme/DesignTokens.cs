namespace Islewatch.Core.Theme;

/// <summary>
/// Design & motion tokens from PRD §5.1 and §5.2.
/// </summary>
public static class DesignTokens
{
    public const string SurfaceRestHex = "#000000";
    public const string SurfacePanelHex = "#E00B0B0D"; // #0B0B0D at 88% alpha
    public const string TextPrimaryHex = "#FFFFFF";
    public const string TextSecondaryHex = "#A3FFFFFF"; // #FFFFFF at 64% alpha
    public const string AccentDefaultHex = "#4C9BFF";
    public const string StatusGoodHex = "#34C77B";
    public const string StatusWarnHex = "#FFB340";
    public const string StatusBadHex = "#FF5C5C";

    public const double MinAccentContrastRatio = 4.5;

    // Motion spring defaults (PRD §5.2)
    public const float SpringSizeDamping = 0.7f;
    public const int SpringSizePeriodMs = 50;

    public const float SpringMoveDamping = 0.8f;
    public const int SpringMovePeriodMs = 50;

    public const float SpringPlayfulDamping = 0.6f;
    public const int SpringPlayfulPeriodMs = 60;

    // Content choreography timings (PRD §5.2)
    public const int ContentFadeOutMs = 80;
    public const int ContentFadeInDelayMs = 60;
    public const int ContentFadeInMs = 160;
    public const float ContentFadeInInitialScale = 0.96f;
    public const int ReducedMotionFadeMs = 100;

    public static readonly RgbColor AccentDefault = new(0x4C, 0x9B, 0xFF);
    public static readonly RgbColor SurfacePanelBase = new(0x0B, 0x0B, 0x0D);
    public static readonly RgbColor SurfaceRestBase = new(0x00, 0x00, 0x00);

    /// <summary>
    /// Computes WCAG 2.1 contrast ratio between two sRGB colours.
    /// </summary>
    public static double ContrastRatio(RgbColor a, RgbColor b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        var lighter = Math.Max(la, lb);
        var darker = Math.Min(la, lb);
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>
    /// Ensures an extracted cover-art or app accent reaches 4.5:1 against the surface,
    /// otherwise falls back to the default accent (#4C9BFF) (PRD §5.1).
    /// </summary>
    public static RgbColor EnsureAccentContrast(RgbColor candidate, RgbColor? surface = null)
    {
        var bg = surface ?? SurfacePanelBase;
        return ContrastRatio(candidate, bg) >= MinAccentContrastRatio ? candidate : AccentDefault;
    }

    public static double RelativeLuminance(RgbColor c)
    {
        static double Linearize(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Linearize(c.R)) + (0.7152 * Linearize(c.G)) + (0.0722 * Linearize(c.B));
    }
}

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";
}
