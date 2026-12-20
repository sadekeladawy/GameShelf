using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

namespace GameShelf.Core.Utilities;

/// <summary>
/// Extracts a single dominant vibrant cover color ONCE per cover image (downsampled to 48x72),
/// ignoring near-black, near-white, and grayscale pixels, clustering by hue, and clamping
/// saturation & lightness into a calm dark-to-mid range. Also provides WCAG 2.1 contrast safeguards
/// so primary white text always stays crisp and readable over ambient-tinted glass surfaces.
/// </summary>
public static class DominantColorExtractor
{
    private const int SampleWidth = 48;
    private const int SampleHeight = 72;
    private const int HueBins = 24; // 15 deg per bin
    private const double MinContrastRatio = 7.0; // AAA crisp readability for primary text (#F6F1F4)

    // Primary text (#F6F1F4) & base dark plum tint (#241C26)
    private const byte PrimaryTextR = 0xF6, PrimaryTextG = 0xF1, PrimaryTextB = 0xF4;
    private const byte BaseDarkR = 0x24, BaseDarkG = 0x1C, BaseDarkB = 0x26;

    public static string? ExtractDominantHex(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return null;
        }

        try
        {
            byte[] bytes;
            using (var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length == 0) return null;
                bytes = new byte[fs.Length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int n = fs.Read(bytes, offset, bytes.Length - offset);
                    if (n == 0) break;
                    offset += n;
                }
            }

            using var ms = new MemoryStream(bytes);
            using var src = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            if (src.Width <= 0 || src.Height <= 0) return null;

            using var thumb = new Bitmap(SampleWidth, SampleHeight, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(thumb))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(src, 0, 0, SampleWidth, SampleHeight);
            }

            return ExtractFromDownsampledBitmap(thumb);
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractFromDownsampledBitmap(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int byteCount = Math.Abs(data.Stride) * bmp.Height;
            var pixels = new byte[byteCount];
            Marshal.Copy(data.Scan0, pixels, 0, byteCount);

            var binWeight = new double[HueBins];
            var binCos = new double[HueBins];
            var binSin = new double[HueBins];
            var binSat = new double[HueBins];
            var binLight = new double[HueBins];
            var binCount = new int[HueBins];

            int totalChromatic = 0;

            for (int y = 0; y < bmp.Height; y++)
            {
                int rowOffset = y * data.Stride;
                for (int x = 0; x < bmp.Width; x++)
                {
                    int idx = rowOffset + (x * 4);
                    byte b = pixels[idx];
                    byte g = pixels[idx + 1];
                    byte r = pixels[idx + 2];
                    byte a = pixels[idx + 3];

                    if (a < 128) continue;

                    RgbToHsl(r, g, b, out double h, out double s, out double l);

                    // Ignore near-black, near-white, and near-gray pixels
                    if (l < 0.10 || l > 0.90 || s < 0.14) continue;

                    int bin = ((int)(h / (360.0 / HueBins))) % HueBins;
                    if (bin < 0) bin += HueBins;

                    // Prefer rich vibrant hues while weighting by cluster frequency
                    double w = 0.35 + (s * 1.45);
                    double rad = h * Math.PI / 180.0;

                    binWeight[bin] += w;
                    binCos[bin] += Math.Cos(rad) * w;
                    binSin[bin] += Math.Sin(rad) * w;
                    binSat[bin] += s * w;
                    binLight[bin] += l * w;
                    binCount[bin]++;
                    totalChromatic++;
                }
            }

            // Pure grayscale / monochrome / dark cover -> return null so default theme accent applies cleanly
            if (totalChromatic < 18)
            {
                return null;
            }

            // Pick cluster with best combined vibrancy + frequency (merge immediate neighbor bin contribution gently for tie breaking)
            int bestBin = 0;
            double bestScore = -1;
            for (int i = 0; i < HueBins; i++)
            {
                if (binWeight[i] <= 0) continue;
                int prev = (i - 1 + HueBins) % HueBins;
                int next = (i + 1) % HueBins;
                double score = binWeight[i] + (0.25 * (binWeight[prev] + binWeight[next]));
                if (score > bestScore)
                {
                    bestScore = score;
                    bestBin = i;
                }
            }

            double totalW = binWeight[bestBin];
            if (totalW <= 0) return null;

            double avgHue = Math.Atan2(binSin[bestBin], binCos[bestBin]) * 180.0 / Math.PI;
            if (avgHue < 0) avgHue += 360.0;
            double avgSat = binSat[bestBin] / totalW;
            double avgLight = binLight[bestBin] / totalW;

            // Normalize: cap saturation and clamp lightness into a rich dark-to-mid range so text stays legible
            double normSat = Math.Clamp(avgSat, 0.32, 0.72);
            double normLight = Math.Clamp(avgLight, 0.28, 0.46);

            HslToRgb(avgHue, normSat, normLight, out byte outR, out byte outG, out byte outB);
            return $"#{outR:X2}{outG:X2}{outB:X2}";
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    public static bool TryParseHex(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;

        var s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 8) s = s[2..]; // strip alpha if ARGB
        if (s.Length != 6) return false;

        return byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
               byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
               byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }

    /// <summary>
    /// Computes the safe ambient tint opacity (0.0..0.36) for a given cover color &amp; user intensity (0-100%),
    /// automatically lowering opacity for bright/yellow/cyan colors so WCAG contrast of #F6F1F4 text stays >= 7.0.
    /// </summary>
    public static double ComputeSafeTintOpacity(
        byte tintR,
        byte tintG,
        byte tintB,
        int intensityPercent,
        bool isDetailsBoost = false,
        bool isReducedFallback = false)
    {
        int clamped = Math.Clamp(intensityPercent, 0, 100);
        if (clamped == 0) return 0.0;

        // 55% default => ~0.185 (right inside 14-24% sweet spot); 100% => 0.27; details boost => 1.4x (capped 0.36)
        double baseOpacity = (clamped / 100.0) * 0.27;
        if (clamped > 0 && baseOpacity < 0.05) baseOpacity = 0.05;
        if (isDetailsBoost) baseOpacity = Math.Min(0.36, baseOpacity * 1.4);
        if (isReducedFallback) baseOpacity *= 0.55;

        // Safeguard: verify primary text contrast against composited background (both over dark plum base and brighter surface)
        double textLum = ComputeRelativeLuminance(PrimaryTextR, PrimaryTextG, PrimaryTextB);
        double opacity = baseOpacity;

        while (opacity > 0.04)
        {
            // Worst-case slightly brighter backdrop behind glass (#3A303E) so bright wallpapers still preserve readability
            double compR = (tintR * opacity) + (0x3A * (1.0 - opacity));
            double compG = (tintG * opacity) + (0x30 * (1.0 - opacity));
            double compB = (tintB * opacity) + (0x3E * (1.0 - opacity));

            double bgLum = ComputeRelativeLuminance(
                (byte)Math.Clamp(Math.Round(compR), 0, 255),
                (byte)Math.Clamp(Math.Round(compG), 0, 255),
                (byte)Math.Clamp(Math.Round(compB), 0, 255));

            double ratio = (Math.Max(textLum, bgLum) + 0.05) / (Math.Min(textLum, bgLum) + 0.05);
            if (ratio >= MinContrastRatio)
            {
                break;
            }

            opacity -= 0.02;
        }

        // Also check over normal dark base (#241C26) to be doubly certain
        double darkCompR = (tintR * opacity) + (BaseDarkR * (1.0 - opacity));
        double darkCompG = (tintG * opacity) + (BaseDarkG * (1.0 - opacity));
        double darkCompB = (tintB * opacity) + (BaseDarkB * (1.0 - opacity));
        double darkLum = ComputeRelativeLuminance((byte)darkCompR, (byte)darkCompG, (byte)darkCompB);
        double darkRatio = (Math.Max(textLum, darkLum) + 0.05) / (Math.Min(textLum, darkLum) + 0.05);
        if (darkRatio < MinContrastRatio)
        {
            opacity = Math.Min(opacity, 0.08);
        }

        return Math.Round(Math.Clamp(opacity, 0.0, 0.36), 3);
    }

    public static double ComputeContrastRatio(byte r1, byte g1, byte b1, byte r2, byte g2, byte b2)
    {
        double l1 = ComputeRelativeLuminance(r1, g1, b1);
        double l2 = ComputeRelativeLuminance(r2, g2, b2);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    public static double ComputeRelativeLuminance(byte r, byte g, byte b)
    {
        static double Linearize(byte channel)
        {
            double srgb = channel / 255.0;
            return srgb <= 0.03928 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);
    }

    public static void RgbToHsl(byte r, byte g, byte b, out double h, out double s, out double l)
    {
        double rd = r / 255.0;
        double gd = g / 255.0;
        double bd = b / 255.0;

        double max = Math.Max(rd, Math.Max(gd, bd));
        double min = Math.Min(rd, Math.Min(gd, bd));
        double delta = max - min;

        l = (max + min) / 2.0;

        if (delta < 1e-6)
        {
            h = 0;
            s = 0;
            return;
        }

        s = l > 0.5 ? delta / (2.0 - max - min) : delta / (max + min);

        if (max == rd)
            h = ((gd - bd) / delta) + (gd < bd ? 6.0 : 0.0);
        else if (max == gd)
            h = ((bd - rd) / delta) + 2.0;
        else
            h = ((rd - gd) / delta) + 4.0;

        h *= 60.0;
    }

    public static void HslToRgb(double h, double s, double l, out byte r, out byte g, out byte b)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        s = Math.Clamp(s, 0.0, 1.0);
        l = Math.Clamp(l, 0.0, 1.0);

        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0));
        double m = l - (c / 2.0);

        double r1, g1, b1;
        if (h < 60) (r1, g1, b1) = (c, x, 0);
        else if (h < 120) (r1, g1, b1) = (x, c, 0);
        else if (h < 180) (r1, g1, b1) = (0, c, x);
        else if (h < 240) (r1, g1, b1) = (0, x, c);
        else if (h < 300) (r1, g1, b1) = (x, 0, c);
        else (r1, g1, b1) = (c, 0, x);

        r = (byte)Math.Clamp(Math.Round((r1 + m) * 255.0), 0, 255);
        g = (byte)Math.Clamp(Math.Round((g1 + m) * 255.0), 0, 255);
        b = (byte)Math.Clamp(Math.Round((b1 + m) * 255.0), 0, 255);
    }
}
