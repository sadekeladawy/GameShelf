using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.App.Services;

/// <summary>
/// Pre-renders consistent, crisp 600x900 PNG covers on dedicated background STA threads
/// using WPF DrawingVisual + RenderTargetBitmap (frozen immediately) so UI scrolling stays
/// fast and 500+ game libraries generate covers with zero UI freezes.
/// </summary>
public sealed class GeneratedCoverRenderer : IGeneratedCoverRenderer, IDisposable
{
    public const int CoverWidth = 600;
    public const int CoverHeight = 900;
    public const int MaxIconRenderSize = 256;

    private sealed record RenderJob(
        GeneratedCoverRequest Request,
        CancellationToken CancellationToken,
        TaskCompletionSource<string?> Completion);

    private readonly BlockingCollection<RenderJob> _jobs = new();
    private readonly List<Thread> _workers = new();
    private bool _disposed;

    public GeneratedCoverRenderer(int workerCount = 2)
    {
        int threads = Math.Clamp(workerCount, 1, 3);
        for (int i = 0; i < threads; i++)
        {
            var t = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = $"GameShelf.CoverGen.{i + 1}"
            };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            _workers.Add(t);
        }
    }

    public Task<string?> RenderCoverPngAsync(GeneratedCoverRequest request, CancellationToken cancellationToken = default)
    {
        if (_disposed || cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult<string?>(null);
        }

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _jobs.Add(new RenderJob(request, cancellationToken, tcs), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            tcs.TrySetCanceled(cancellationToken);
        }
        catch
        {
            tcs.TrySetResult(null);
        }

        return tcs.Task;
    }

    private void WorkerLoop()
    {
        foreach (var job in _jobs.GetConsumingEnumerable())
        {
            if (job.CancellationToken.IsCancellationRequested)
            {
                job.Completion.TrySetCanceled(job.CancellationToken);
                continue;
            }

            try
            {
                var path = RenderCoverSync(job.Request);
                job.Completion.TrySetResult(path);
            }
            catch (Exception)
            {
                job.Completion.TrySetResult(null);
            }
        }
    }

    public static string? RenderCoverSync(GeneratedCoverRequest request)
    {
        var outDir = Path.GetDirectoryName(request.OutputPngPath);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var palette = ImageMetadataHelper.ExtractDominantPalette(
            request.IconImagePath,
            request.Title,
            request.AccentPreset);

        BitmapSource? iconBitmap = LoadNativeIconBitmap(request.IconImagePath);
        BitmapSource? blurredWash = iconBitmap is not null ? BuildSoftColorWashBitmap(iconBitmap) : null;

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        RenderOptions.SetEdgeMode(visual, EdgeMode.Unspecified);

        using (var dc = visual.RenderOpen())
        {
            var fullRect = new Rect(0, 0, CoverWidth, CoverHeight);

            // 1. Deep vertical tonal gradient (top lighter, bottom darker; calm, never neon)
            var topColor = Color.FromRgb(palette.TopColor.R, palette.TopColor.G, palette.TopColor.B);
            var midColor = Color.FromRgb(
                (byte)((palette.TopColor.R * 0.45) + (palette.BottomColor.R * 0.55)),
                (byte)((palette.TopColor.G * 0.45) + (palette.BottomColor.G * 0.55)),
                (byte)((palette.TopColor.B * 0.45) + (palette.BottomColor.B * 0.55)));
            var botColor = Color.FromRgb(palette.BottomColor.R, palette.BottomColor.G, palette.BottomColor.B);

            var bgGradient = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0)
            };
            bgGradient.GradientStops.Add(new GradientStop(topColor, 0.0));
            bgGradient.GradientStops.Add(new GradientStop(midColor, 0.56));
            bgGradient.GradientStops.Add(new GradientStop(botColor, 1.0));
            bgGradient.Freeze();
            dc.DrawRectangle(bgGradient, null, fullRect);

            // 2. Baked soft blurred color wash from the icon (rendered ONCE here, zero live BlurEffect!)
            if (blurredWash is not null)
            {
                var washMask = new RadialGradientBrush
                {
                    Center = new Point(0.5, 0.40),
                    GradientOrigin = new Point(0.5, 0.38),
                    RadiusX = 0.62,
                    RadiusY = 0.46
                };
                washMask.GradientStops.Add(new GradientStop(Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF), 0.0));
                washMask.GradientStops.Add(new GradientStop(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF), 0.55));
                washMask.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0));
                washMask.Freeze();

                dc.PushOpacityMask(washMask);
                dc.DrawImage(blurredWash, new Rect(-60, -20, CoverWidth + 120, 720));
                dc.Pop();
            }

            // 3. Soft center focal lift behind icon + calm edge vignette
            var focalLift = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.40),
                GradientOrigin = new Point(0.5, 0.38),
                RadiusX = 0.50,
                RadiusY = 0.36
            };
            focalLift.GradientStops.Add(new GradientStop(Color.FromArgb(0x22, palette.AccentHighlight.R, palette.AccentHighlight.G, palette.AccentHighlight.B), 0.0));
            focalLift.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, palette.AccentHighlight.R, palette.AccentHighlight.G, palette.AccentHighlight.B), 1.0));
            focalLift.Freeze();
            dc.DrawRectangle(focalLift, null, fullRect);

            var vignette = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.44),
                GradientOrigin = new Point(0.5, 0.44),
                RadiusX = 0.78,
                RadiusY = 0.74
            };
            vignette.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x06, 0x05, 0x09), 0.35));
            vignette.GradientStops.Add(new GradientStop(Color.FromArgb(0x64, 0x06, 0x05, 0x09), 1.0));
            vignette.Freeze();
            dc.DrawRectangle(vignette, null, fullRect);

            // 4. Upper-Middle Centered Sharp Icon OR Neutral Monogram Emblem
            const double focalCenterX = CoverWidth * 0.5;
            const double focalCenterY = 352.0;

            if (iconBitmap is not null)
            {
                DrawSharpCenteredIcon(dc, iconBitmap, request.IconHasTransparency, focalCenterX, focalCenterY);
            }
            else
            {
                DrawMonogramEmblem(dc, request.Title, focalCenterX, focalCenterY);
            }

            // 5. Soft dark readability strip behind bottom title & source chip
            var titleStrip = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0)
            };
            titleStrip.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x08, 0x06, 0x0C), 0.0));
            titleStrip.GradientStops.Add(new GradientStop(Color.FromArgb(0x8E, 0x08, 0x06, 0x0C), 0.36));
            titleStrip.GradientStops.Add(new GradientStop(Color.FromArgb(0xE4, 0x08, 0x06, 0x0C), 1.0));
            titleStrip.Freeze();
            dc.DrawRectangle(titleStrip, null, new Rect(0, 520, CoverWidth, CoverHeight - 520));

            // 6. Auto-fit Game Title at bottom (max 3 lines, auto-shrink, centered)
            DrawCenteredTitle(dc, request.Title);

            // 7. Tiny Source Label Chip centered near bottom (never collides with top-left Check EXE/RUNNING chips or top-right heart!)
            DrawSourceChip(dc, request.SourceLabel);
        }

        var rtb = new RenderTargetBitmap(CoverWidth, CoverHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));

        var tempPath = request.OutputPngPath + ".tmp";
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            encoder.Save(fs);
        }

        File.Move(tempPath, request.OutputPngPath, overwrite: true);
        return request.OutputPngPath;
    }

    private static void DrawSourceChip(DrawingContext dc, string sourceLabel)
    {
        if (string.IsNullOrWhiteSpace(sourceLabel)) return;

        var typeface = new Typeface(
            new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontStyles.Normal,
            FontWeights.SemiBold,
            FontStretches.Normal);

        var textBrush = new SolidColorBrush(Color.FromArgb(0xE0, 0xF4, 0xEE, 0xF1));
        textBrush.Freeze();

        var ft = new FormattedText(
            sourceLabel.Trim(),
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            19.0,
            textBrush,
            1.0);

        double padX = 16.0;
        double padY = 6.5;
        double pillW = Math.Min(CoverWidth - 64, ft.Width + padX * 2);
        double pillH = ft.Height + padY * 2;
        var pillRect = new Rect(Math.Round((CoverWidth - pillW) * 0.5), CoverHeight - pillH - 28.0, pillW, pillH);

        var chipBg = new SolidColorBrush(Color.FromArgb(0x64, 0x16, 0x12, 0x1E));
        chipBg.Freeze();
        var chipBorder = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        chipBorder.Freeze();
        var chipPen = new Pen(chipBorder, 1.25);
        chipPen.Freeze();

        dc.DrawRoundedRectangle(chipBg, chipPen, pillRect, pillH * 0.5, pillH * 0.5);
        dc.DrawText(ft, new Point(pillRect.X + padX, pillRect.Y + padY - 0.5));
    }

    private static void DrawSharpCenteredIcon(
        DrawingContext dc,
        BitmapSource icon,
        bool hasTransparency,
        double centerX,
        double centerY)
    {
        int nativeW = icon.PixelWidth;
        int nativeH = icon.PixelHeight;
        if (nativeW <= 0 || nativeH <= 0) return;

        // STRICT RULE: at most 256 px (~0.43x of 600px cover width) AND NEVER larger than native pixel size!
        int maxNative = Math.Max(nativeW, nativeH);
        double scale = maxNative > MaxIconRenderSize ? (double)MaxIconRenderSize / maxNative : 1.0;
        double drawW = Math.Round(nativeW * scale);
        double drawH = Math.Round(nativeH * scale);

        // If native icon is small (< 112px), frame it cleanly inside a calm frosted emblem plate at exact 1x native pixels
        if (maxNative < 112)
        {
            const double plateSize = 188.0;
            var plateRect = new Rect(centerX - plateSize * 0.5, centerY - plateSize * 0.5, plateSize, plateSize);

            DrawSoftElevationShadow(dc, centerX, centerY + 14, plateSize * 0.62, plateSize * 0.55);

            var plateFill = new LinearGradientBrush(
                Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF),
                new Point(0, 0),
                new Point(1, 1));
            plateFill.Freeze();

            var plateStroke = new Pen(new SolidColorBrush(Color.FromArgb(0x2C, 0xFF, 0xFF, 0xFF)), 1.5);
            plateStroke.Brush.Freeze();
            plateStroke.Freeze();

            dc.DrawRoundedRectangle(plateFill, plateStroke, plateRect, 42, 42);
        }
        else
        {
            DrawSoftElevationShadow(dc, centerX, centerY + 18, drawW * 0.62, drawH * 0.55);
        }

        var iconRect = new Rect(
            Math.Round(centerX - drawW * 0.5),
            Math.Round(centerY - drawH * 0.5),
            drawW,
            drawH);

        double ratio = drawH > 0 ? drawW / drawH : 1.0;
        bool isOpaqueSquare = !hasTransparency && ratio >= 0.88 && ratio <= 1.14;

        if (isOpaqueSquare)
        {
            // ~22% corner radius for solid square icons (e.g., Epic/Xbox/EA square tiles)
            double radius = Math.Round(Math.Min(drawW, drawH) * 0.22);
            var clip = new RectangleGeometry(iconRect, radius, radius);
            clip.Freeze();

            dc.PushClip(clip);
            dc.DrawImage(icon, iconRect);
            dc.Pop();

            var rimBrush = new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
            rimBrush.Freeze();
            var rimPen = new Pen(rimBrush, 1.5);
            rimPen.Freeze();
            dc.DrawRoundedRectangle(null, rimPen, iconRect, radius, radius);
        }
        else
        {
            dc.DrawImage(icon, iconRect);
        }
    }

    private static void DrawMonogramEmblem(DrawingContext dc, string title, double centerX, double centerY)
    {
        const double emblemSize = 216.0;
        var rect = new Rect(centerX - emblemSize * 0.5, centerY - emblemSize * 0.5, emblemSize, emblemSize);

        DrawSoftElevationShadow(dc, centerX, centerY + 16, emblemSize * 0.64, emblemSize * 0.58);

        var fill = new LinearGradientBrush(
            Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x0C, 0xFF, 0xFF, 0xFF),
            new Point(0, 0),
            new Point(1, 1));
        fill.Freeze();

        var strokeBrush = new SolidColorBrush(Color.FromArgb(0x2C, 0xFF, 0xFF, 0xFF));
        strokeBrush.Freeze();
        var stroke = new Pen(strokeBrush, 1.5);
        stroke.Freeze();

        dc.DrawRoundedRectangle(fill, stroke, rect, 48, 48);

        var letter = ExtractFirstMonogramLetter(title);
        var typeface = new Typeface(
            new FontFamily("Segoe UI Variable Display, Segoe UI"),
            FontStyles.Normal,
            FontWeights.SemiBold,
            FontStretches.Normal);

        var glyphBrush = new SolidColorBrush(Color.FromArgb(0xEC, 0xF6, 0xF1, 0xF4));
        glyphBrush.Freeze();

        var ft = new FormattedText(
            letter,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            106.0,
            glyphBrush,
            1.0);

        dc.DrawText(ft, new Point(
            Math.Round(centerX - ft.Width * 0.5),
            Math.Round(centerY - ft.Height * 0.5 - 2.0)));
    }

    private static void DrawSoftElevationShadow(DrawingContext dc, double centerX, double centerY, double rx, double ry)
    {
        var shadowBrush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        shadowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x6E, 0x04, 0x03, 0x07), 0.0));
        shadowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x34, 0x04, 0x03, 0x07), 0.55));
        shadowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x04, 0x03, 0x07), 1.0));
        shadowBrush.Freeze();

        dc.DrawEllipse(shadowBrush, null, new Point(centerX, centerY), rx, ry);
    }

    private static void DrawCenteredTitle(DrawingContext dc, string title)
    {
        var displayTitle = string.IsNullOrWhiteSpace(title) ? "Untitled Game" : title.Trim();
        var typeface = new Typeface(
            new FontFamily("Segoe UI Variable Display, Segoe UI"),
            FontStyles.Normal,
            FontWeights.SemiBold,
            FontStretches.Normal);

        var whiteBrush = new SolidColorBrush(Color.FromRgb(0xF7, 0xF4, 0xF6));
        whiteBrush.Freeze();

        const double maxTextWidth = CoverWidth - 88.0; // 44px horizontal margin on each side
        double[] candidateSizes = [48.0, 42.0, 36.0, 31.0, 27.0];

        FormattedText? chosen = null;
        double chosenSize = 27.0;
        foreach (double size in candidateSizes)
        {
            var probe = new FormattedText(
                displayTitle,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                size,
                whiteBrush,
                1.0)
            {
                MaxTextWidth = maxTextWidth,
                TextAlignment = TextAlignment.Center,
                Trimming = TextTrimming.None
            };

            double maxThreeLinesHeight = size * 1.32 * 3.0 + 4.0;
            if (probe.Height <= maxThreeLinesHeight)
            {
                chosen = probe;
                chosenSize = size;
                break;
            }
        }

        if (chosen is null)
        {
            chosenSize = 27.0;
            chosen = new FormattedText(
                displayTitle,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                chosenSize,
                whiteBrush,
                1.0)
            {
                MaxTextWidth = maxTextWidth,
                MaxLineCount = 3,
                TextAlignment = TextAlignment.Center,
                Trimming = TextTrimming.CharacterEllipsis
            };
        }

        // Anchor cleanly in bottom typography band [616..810] above the centered bottom source chip
        double bandTop = 616.0;
        double bandHeight = 192.0;
        double textY = Math.Round(bandTop + Math.Max(0, (bandHeight - chosen.Height) * 0.55));

        // Subtle text shadow baked in for extra contrast over bright washes
        var shadowBrush = new SolidColorBrush(Color.FromArgb(0x88, 0x05, 0x04, 0x08));
        shadowBrush.Freeze();
        var shadowFt = new FormattedText(
            displayTitle,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            chosenSize,
            shadowBrush,
            1.0)
        {
            MaxTextWidth = maxTextWidth,
            MaxLineCount = 3,
            TextAlignment = TextAlignment.Center,
            Trimming = chosen.Trimming
        };

        dc.DrawText(shadowFt, new Point(44.0, textY + 2.0));
        dc.DrawText(chosen, new Point(44.0, textY));
    }

    private static BitmapSource? LoadNativeIconBitmap(string? iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath))
        {
            return null;
        }

        try
        {
            var bytes = File.ReadAllBytes(iconPath);
            if (bytes.Length == 0) return null;

            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Creates a heavily softened 24x24 blurred color wash bitmap from the icon in pure C#
    /// (&lt;0.5ms per cover, zero live WPF BlurEffect).
    /// </summary>
    private static BitmapSource? BuildSoftColorWashBitmap(BitmapSource source)
    {
        try
        {
            const int size = 24;
            var transformed = new TransformedBitmap(source, new ScaleTransform(
                (double)size / Math.Max(1, source.PixelWidth),
                (double)size / Math.Max(1, source.PixelHeight)));
            var formatted = new FormatConvertedBitmap(transformed, PixelFormats.Bgra32, null, 0);

            int stride = size * 4;
            var pixels = new byte[stride * size];
            formatted.CopyPixels(pixels, stride, 0);

            // 3 passes of 3x3 box blur for an ultra-smooth, gradient-like color bloom
            var temp = new byte[pixels.Length];
            for (int pass = 0; pass < 3; pass++)
            {
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        int sumB = 0, sumG = 0, sumR = 0, sumA = 0, count = 0;
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int ny = Math.Clamp(y + dy, 0, size - 1);
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int nx = Math.Clamp(x + dx, 0, size - 1);
                                int idx = (ny * size + nx) * 4;
                                sumB += pixels[idx];
                                sumG += pixels[idx + 1];
                                sumR += pixels[idx + 2];
                                sumA += pixels[idx + 3];
                                count++;
                            }
                        }

                        int outIdx = (y * size + x) * 4;
                        temp[outIdx] = (byte)(sumB / count);
                        temp[outIdx + 1] = (byte)(sumG / count);
                        temp[outIdx + 2] = (byte)(sumR / count);
                        temp[outIdx + 3] = (byte)(sumA / count);
                    }
                }

                (pixels, temp) = (temp, pixels);
            }

            var wb = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
            wb.WritePixels(new Int32Rect(0, 0, size, size), pixels, stride, 0);
            wb.Freeze();
            return wb;
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractFirstMonogramLetter(string? title)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            foreach (char c in title.Trim())
            {
                if (char.IsLetterOrDigit(c))
                {
                    return char.ToUpperInvariant(c).ToString();
                }
            }
        }

        return "G";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _jobs.CompleteAdding();
        foreach (var t in _workers)
        {
            try { t.Join(500); } catch { }
        }
        _jobs.Dispose();
    }
}
