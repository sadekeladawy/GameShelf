using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;
using GameShelf.Core.Models;

namespace GameShelf.Core.Utilities;

public sealed record RgbColor(byte R, byte G, byte B);

public sealed record DominantColorPalette(
    RgbColor TopColor,
    RgbColor BottomColor,
    RgbColor AccentHighlight,
    bool DerivedFromIcon);

/// <summary>
/// Fast image dimension/transparency inspector and dominant vibrant color extractor
/// used to enforce strict cover-vs-icon rules and generate cohesive 600x900 covers.
/// </summary>
public static class ImageMetadataHelper
{
    public static ImageDimensionInfo? InspectImageFile(string? filePath, bool checkTransparency = false)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            if (!checkTransparency && TryReadDimensionsFast(filePath, out int fw, out int fh) && fw > 0 && fh > 0)
            {
                return new ImageDimensionInfo(fw, fh, HasTransparency: false);
            }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var img = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false);
            int w = img.Width;
            int h = img.Height;
            if (w <= 0 || h <= 0) return null;

            bool hasAlpha = false;
            if (checkTransparency)
            {
                using var bmp = new Bitmap(img);
                hasAlpha = DetectEdgeTransparency(bmp);
            }

            return new ImageDimensionInfo(w, h, hasAlpha);
        }
        catch
        {
            return null;
        }
    }

    public static bool DetectEdgeTransparency(Bitmap bmp)
    {
        try
        {
            if ((bmp.PixelFormat & PixelFormat.Alpha) == 0 &&
                bmp.PixelFormat != PixelFormat.Format32bppArgb &&
                bmp.PixelFormat != PixelFormat.Format32bppPArgb &&
                bmp.PixelFormat != PixelFormat.Format64bppArgb)
            {
                return false;
            }

            int w = bmp.Width;
            int h = bmp.Height;
            if (w < 2 || h < 2) return false;

            // Sample corners and outer perimeter points to determine if the icon has transparency
            int transparentEdgeCount = 0;
            int totalSampled = 0;

            int[] xs = [0, Math.Min(2, w - 1), w / 4, w / 2, (3 * w) / 4, Math.Max(0, w - 3), w - 1];
            int[] ys = [0, Math.Min(2, h - 1), h / 4, h / 2, (3 * h) / 4, Math.Max(0, h - 3), h - 1];

            foreach (int x in xs)
            {
                if (bmp.GetPixel(x, 0).A < 220) transparentEdgeCount++;
                if (bmp.GetPixel(x, h - 1).A < 220) transparentEdgeCount++;
                totalSampled += 2;
            }

            foreach (int y in ys)
            {
                if (bmp.GetPixel(0, y).A < 220) transparentEdgeCount++;
                if (bmp.GetPixel(w - 1, y).A < 220) transparentEdgeCount++;
                totalSampled += 2;
            }

            // Also check all 4 corners explicitly
            int cornersTransparent = 0;
            if (bmp.GetPixel(0, 0).A < 220) cornersTransparent++;
            if (bmp.GetPixel(w - 1, 0).A < 220) cornersTransparent++;
            if (bmp.GetPixel(0, h - 1).A < 220) cornersTransparent++;
            if (bmp.GetPixel(w - 1, h - 1).A < 220) cornersTransparent++;

            return cornersTransparent >= 3 || (totalSampled > 0 && transparentEdgeCount >= totalSampled / 4);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Computes the icon's dominant vibrant color (ignoring near-white, near-black, and gray pixels,
    /// picking the highest-weight saturated hue cluster) darkened to a refined deep tone.
    /// Falls back to a deterministic neutral deep tone derived from a hash of the game title.
    /// </summary>
    public static DominantColorPalette ExtractDominantPalette(
        string? iconPath,
        string gameTitle,
        AccentColorPreset accentPreset)
    {
        var accentRgb = GetAccentRgb(accentPreset);

        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
        {
            try
            {
                using var fs = new FileStream(iconPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var src = new Bitmap(fs);

                // Downsample to <= 64x64 for fast, deterministic clustering
                int sampleW = Math.Clamp(src.Width, 1, 64);
                int sampleH = Math.Clamp(src.Height, 1, 64);
                using var scaled = new Bitmap(sampleW, sampleH, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                    g.DrawImage(src, 0, 0, sampleW, sampleH);
                }

                const int bucketCount = 24; // 15-degree hue buckets
                var weightSum = new double[bucketCount];
                var hueCosSum = new double[bucketCount];
                var hueSinSum = new double[bucketCount];
                var satSum = new double[bucketCount];

                for (int y = 0; y < sampleH; y++)
                {
                    for (int x = 0; x < sampleW; x++)
                    {
                        var px = scaled.GetPixel(x, y);
                        if (px.A < 128) continue;

                        RgbToHsl(px.R, px.G, px.B, out double h, out double s, out double l);

                        // Ignore near-white, near-black, and low-saturation gray pixels
                        if (l > 0.88 || l < 0.12 || s < 0.18) continue;

                        int bucket = Math.Clamp((int)(h / 15.0) % bucketCount, 0, bucketCount - 1);
                        double midLumFactor = 1.0 - Math.Abs(2.0 * l - 1.0) * 0.65;
                        double weight = (px.A / 255.0) * (s * s) * midLumFactor;

                        weightSum[bucket] += weight;
                        double rad = h * Math.PI / 180.0;
                        hueCosSum[bucket] += Math.Cos(rad) * weight;
                        hueSinSum[bucket] += Math.Sin(rad) * weight;
                        satSum[bucket] += s * weight;
                    }
                }

                // Combine adjacent buckets slightly so clusters straddling a 15° boundary stay intact
                int bestBucket = -1;
                double bestScore = 0.0;
                for (int i = 0; i < bucketCount; i++)
                {
                    int prev = (i + bucketCount - 1) % bucketCount;
                    int next = (i + 1) % bucketCount;
                    double neighborhood = weightSum[i] + 0.35 * (weightSum[prev] + weightSum[next]);
                    if (neighborhood > bestScore)
                    {
                        bestScore = neighborhood;
                        bestBucket = i;
                    }
                }

                if (bestBucket >= 0 && weightSum[bestBucket] > 0.25)
                {
                    double avgHue = Math.Atan2(hueSinSum[bestBucket], hueCosSum[bestBucket]) * 180.0 / Math.PI;
                    if (avgHue < 0) avgHue += 360.0;
                    double avgSat = satSum[bestBucket] / weightSum[bestBucket];

                    // Deep, refined gallery tones — rich but never neon
                    double deepSatTop = Math.Clamp(avgSat * 0.62, 0.28, 0.54);
                    double deepSatBot = Math.Clamp(avgSat * 0.54, 0.24, 0.46);
                    var top = HslToRgb(avgHue, deepSatTop, 0.23);
                    var bottom = HslToRgb(avgHue, deepSatBot, 0.10);
                    var highlight = HslToRgb(avgHue, Math.Clamp(avgSat * 0.72, 0.35, 0.65), 0.56);

                    // Subtle 8% accent tint harmonization so accent preset changes softly harmonize
                    top = Blend(top, Darken(accentRgb, 0.24), 0.08);
                    bottom = Blend(bottom, Darken(accentRgb, 0.12), 0.06);

                    return new DominantColorPalette(top, bottom, highlight, DerivedFromIcon: true);
                }
            }
            catch
            {
                // Fall back to deterministic neutral deep palette from title hash
            }
        }

        return CreateNeutralTitlePalette(gameTitle, accentRgb);
    }

    private static DominantColorPalette CreateNeutralTitlePalette(string gameTitle, RgbColor accentRgb)
    {
        // Curated deep neutral/dusk hues (no neon, calm editorial diversity)
        ReadOnlySpan<double> curatedHues = [212, 232, 258, 282, 326, 352, 18, 34, 158, 182, 198, 244];
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes((gameTitle ?? string.Empty).Trim().ToLowerInvariant()));
        double hue = curatedHues[hash[0] % curatedHues.Length];
        double hueOffset = ((hash[1] / 255.0) - 0.5) * 10.0;
        double finalHue = (hue + hueOffset + 360.0) % 360.0;

        var top = HslToRgb(finalHue, 0.28, 0.20);
        var bottom = HslToRgb(finalHue, 0.24, 0.095);
        var highlight = HslToRgb(finalHue, 0.42, 0.54);

        top = Blend(top, Darken(accentRgb, 0.22), 0.12);
        bottom = Blend(bottom, Darken(accentRgb, 0.11), 0.08);

        return new DominantColorPalette(top, bottom, highlight, DerivedFromIcon: false);
    }

    public static RgbColor GetAccentRgb(AccentColorPreset preset) => preset switch
    {
        AccentColorPreset.AuroraGreen => new RgbColor(0x52, 0xD1, 0x9A),
        AccentColorPreset.OceanBlue => new RgbColor(0x58, 0xA6, 0xFF),
        AccentColorPreset.Violet => new RgbColor(0xB0, 0x84, 0xF5),
        _ => new RgbColor(0xFF, 0x8A, 0x5C)
    };

    private static RgbColor Blend(RgbColor a, RgbColor b, double t)
    {
        double clamped = Math.Clamp(t, 0.0, 1.0);
        byte r = (byte)Math.Round(a.R * (1.0 - clamped) + b.R * clamped);
        byte g = (byte)Math.Round(a.G * (1.0 - clamped) + b.G * clamped);
        byte bl = (byte)Math.Round(a.B * (1.0 - clamped) + b.B * clamped);
        return new RgbColor(r, g, bl);
    }

    private static RgbColor Darken(RgbColor c, double factor) => new(
        (byte)Math.Clamp(Math.Round(c.R * factor), 0, 255),
        (byte)Math.Clamp(Math.Round(c.G * factor), 0, 255),
        (byte)Math.Clamp(Math.Round(c.B * factor), 0, 255));

    private static void RgbToHsl(byte rByte, byte gByte, byte bByte, out double h, out double s, out double l)
    {
        double r = rByte / 255.0;
        double g = gByte / 255.0;
        double b = bByte / 255.0;

        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2.0;

        double d = max - min;
        if (d < 1e-6)
        {
            h = 0;
            s = 0;
            return;
        }

        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);

        if (max == r) h = ((g - b) / d) + (g < b ? 6.0 : 0.0);
        else if (max == g) h = ((b - r) / d) + 2.0;
        else h = ((r - g) / d) + 4.0;

        h *= 60.0;
    }

    private static RgbColor HslToRgb(double h, double s, double l)
    {
        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0));
        double m = l - c / 2.0;

        double r, g, b;
        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }

        return new RgbColor(
            (byte)Math.Clamp(Math.Round((r + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((g + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((b + m) * 255.0), 0, 255));
    }

    private static bool TryReadDimensionsFast(string filePath, out int width, out int height)
    {
        width = 0;
        height = 0;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[32];
            int read = fs.Read(header);
            if (read < 10) return false;

            // PNG: 89 50 4E 47 0D 0A 1A 0A, IHDR width@16, height@20 (big-endian)
            if (read >= 24 &&
                header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
            {
                width = BinaryPrimitives.ReadInt32BigEndian(header.Slice(16, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(header.Slice(20, 4));
                return width > 0 && height > 0;
            }

            // GIF: GIF87a / GIF89a, width@6, height@8 (little-endian)
            if (read >= 10 && header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F')
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(6, 2));
                height = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(8, 2));
                return width > 0 && height > 0;
            }

            // BMP: BM, width@18, height@22 (little-endian)
            if (read >= 26 && header[0] == (byte)'B' && header[1] == (byte)'M')
            {
                width = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(header.Slice(18, 4)));
                height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(header.Slice(22, 4)));
                return width > 0 && height > 0;
            }

            // WEBP: RIFF....WEBP
            if (read >= 30 &&
                header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
                header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
            {
                if (header[12] == (byte)'V' && header[13] == (byte)'P' && header[14] == (byte)'8' && header[15] == (byte)'X')
                {
                    width = 1 + (header[24] | (header[25] << 8) | (header[26] << 16));
                    height = 1 + (header[27] | (header[28] << 8) | (header[29] << 16));
                    return width > 0 && height > 0;
                }
                if (header[12] == (byte)'V' && header[13] == (byte)'P' && header[14] == (byte)'8' && header[15] == (byte)' ')
                {
                    width = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(26, 2)) & 0x3FFF;
                    height = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(28, 2)) & 0x3FFF;
                    return width > 0 && height > 0;
                }
                if (header[12] == (byte)'V' && header[13] == (byte)'P' && header[14] == (byte)'8' && header[15] == (byte)'L')
                {
                    uint bits = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(21, 4));
                    width = (int)(bits & 0x3FFF) + 1;
                    height = (int)((bits >> 14) & 0x3FFF) + 1;
                    return width > 0 && height > 0;
                }
            }

            // JPEG: FF D8 -> scan SOF markers
            if (header[0] == 0xFF && header[1] == 0xD8)
            {
                fs.Position = 2;
                Span<byte> buf = stackalloc byte[9];
                while (fs.Position < fs.Length)
                {
                    int b = fs.ReadByte();
                    if (b < 0) break;
                    if (b != 0xFF) continue;

                    int marker = fs.ReadByte();
                    while (marker == 0xFF) marker = fs.ReadByte();
                    if (marker < 0 || marker == 0xD9 || marker == 0xDA) break;
                    if (marker is >= 0xD0 and <= 0xD7 or 0x01) continue;

                    if (fs.Read(buf[..2]) != 2) break;
                    int segLen = BinaryPrimitives.ReadUInt16BigEndian(buf[..2]);
                    if (segLen < 2) break;

                    bool isSof = marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF;
                    if (isSof)
                    {
                        if (fs.Read(buf[..5]) != 5) break;
                        height = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(1, 2));
                        width = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(3, 2));
                        return width > 0 && height > 0;
                    }

                    fs.Seek(segLen - 2, SeekOrigin.Current);
                }
            }
        }
        catch
        {
            // Fall through to System.Drawing fallback
        }

        return false;
    }
}
