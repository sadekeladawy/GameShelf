using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameShelf.Core.Utilities;

namespace GameShelf.App.Controls;

/// <summary>
/// Renders a pure C# QrCodeMatrix into a crisp, frozen WPF WriteableBitmap strictly on demand.
/// Zero third-party libraries; caller sets reference to null when Settings closes or hibernates.
/// </summary>
public static class QrCodeBitmapHelper
{
    public static BitmapSource? RenderQrBitmap(string? payload, int pixelsPerModule = 6, int quietZoneModules = 3)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;

        try
        {
            var matrix = QrCodeEncoder.Encode(payload);
            int totalModules = matrix.Size + (quietZoneModules * 2);
            int pxSize = totalModules * Math.Max(2, pixelsPerModule);
            int stride = pxSize * 4;
            var pixels = new byte[stride * pxSize];

            // Crisp soft-white card background (#F7F4F9) and deep charcoal-violet modules (#140F1A)
            const byte bgB = 0xF9, bgG = 0xF4, bgR = 0xF7, bgA = 0xFF;
            const byte fgB = 0x1A, fgG = 0x0F, fgR = 0x14, fgA = 0xFF;

            for (int py = 0; py < pxSize; py++)
            {
                int my = (py / pixelsPerModule) - quietZoneModules;
                int rowOffset = py * stride;
                for (int px = 0; px < pxSize; px++)
                {
                    int mx = (px / pixelsPerModule) - quietZoneModules;
                    bool dark = mx >= 0 && my >= 0 && mx < matrix.Size && my < matrix.Size && matrix.Get(mx, my);
                    int idx = rowOffset + (px * 4);
                    if (dark)
                    {
                        pixels[idx] = fgB;
                        pixels[idx + 1] = fgG;
                        pixels[idx + 2] = fgR;
                        pixels[idx + 3] = fgA;
                    }
                    else
                    {
                        pixels[idx] = bgB;
                        pixels[idx + 1] = bgG;
                        pixels[idx + 2] = bgR;
                        pixels[idx + 3] = bgA;
                    }
                }
            }

            var bmp = new WriteableBitmap(pxSize, pxSize, 96, 96, PixelFormats.Pbgra32, null);
            bmp.WritePixels(new Int32Rect(0, 0, pxSize, pxSize), pixels, stride, 0);
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
