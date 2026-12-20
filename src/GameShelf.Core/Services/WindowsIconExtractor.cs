using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Services;

/// <summary>
/// Extracts the HIGHEST-resolution icon available for a game without blind upscaling:
/// 1. Native PE RT_GROUP_ICON / RT_ICON (prefers 256x256 PNG-compressed entries verbatim)
/// 2. Windows Shell IShellItemImageFactory.GetImage(256x256, SIIGBF_ICONONLY) with alpha preservation & transparent padding trim
/// 3. .ico files next to the game
/// 4. DisplayIcon from Windows Uninstall Registry
/// 5. Shortcut (.lnk) icons in the install folder
/// Records exact native pixel dimensions and edge transparency.
/// </summary>
public sealed class WindowsIconExtractor : IIconExtractor
{
    private const uint LoadLibraryAsDatafile = 0x00000002;
    private const uint LoadLibraryAsImageResource = 0x00000020;
    private static readonly IntPtr RtIcon = new(3);
    private static readonly IntPtr RtGroupIcon = new(14);
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private delegate bool EnumResNameProc(IntPtr hModule, IntPtr lpszType, IntPtr lpszName, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumResourceNamesW(IntPtr hModule, IntPtr lpszType, EnumResNameProc lpEnumFunc, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr FindResourceW(IntPtr hModule, IntPtr lpName, IntPtr lpType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LockResource(IntPtr hResData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetObjectW(IntPtr hObject, int nCount, ref BITMAP lpObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbmp,
        uint uStartScan,
        uint cScanLines,
        byte[] lpvBits,
        ref BITMAPINFO lpbi,
        uint uUsage);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(
        string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHDefExtractIconW(
        string pszIconFile, int iIndex, uint uFlags, out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIconSize);

    [Flags]
    private enum SIIGBF : uint
    {
        ResizeToFit = 0x00,
        BiggerSizeOk = 0x01,
        MemoryOnly = 0x02,
        IconOnly = 0x04,
        ThumbnailOnly = 0x08,
        InCacheOnly = 0x10
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage([In, MarshalAs(UnmanagedType.Struct)] SIZE size, [In] SIIGBF flags, out IntPtr phbm);
    }

    private sealed record IconCandidate(byte[] PngBytes, int Width, int Height, bool HasTransparency, string Source);

    public bool TryExtractIconToPng(string executablePath, string outputPngPath)
    {
        var req = new IconExtractionRequest(
            GameId: string.Empty,
            Title: Path.GetFileNameWithoutExtension(executablePath ?? string.Empty),
            ExecutablePath: executablePath,
            InstallDirectory: string.IsNullOrWhiteSpace(executablePath) ? null : Path.GetDirectoryName(executablePath));

        return ExtractBestIconToPng(req, outputPngPath) is not null;
    }

    public ExtractedIconInfo? ExtractBestIconToPng(IconExtractionRequest request, string outputPngPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(outputPngPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            IconCandidate? best = null;

            void Consider(IconCandidate? candidate)
            {
                if (candidate is null || candidate.Width < 16 || candidate.Height < 16) return;
                if (best is null || ScoreCandidate(candidate) > ScoreCandidate(best))
                {
                    best = candidate;
                }
            }

            bool hasExe = !string.IsNullOrWhiteSpace(request.ExecutablePath) && File.Exists(request.ExecutablePath);

            // 1. Native PE RT_GROUP_ICON / RT_ICON (true native resolution, lossless 256x256 PNG when embedded!)
            if (hasExe)
            {
                Consider(TryExtractFromPeResources(request.ExecutablePath!, "PE RT_GROUP_ICON"));
            }

            // 2. If PE did not yield a full 256px icon, check authentic game-specific icon sources BEFORE generic Shell fallback
            if (best is null || Math.Max(best.Width, best.Height) < 256)
            {
                // 2a. .ico file sitting next to the game (often 256x256 when EXE has no embedded icon)
                Consider(TryExtractFromNearbyIcoFiles(request));

                // 2b. DisplayIcon from Uninstall Registry
                if (best is null || Math.Max(best.Width, best.Height) < 128)
                {
                    Consider(TryExtractFromUninstallDisplayIcon(request));
                }

                // 2c. Shortcut (.lnk) icon in game directory
                if (best is null || Math.Max(best.Width, best.Height) < 128)
                {
                    Consider(TryExtractFromNearbyShortcut(request));
                }

                // 2d. IShellItemImageFactory (SIIGBF_ICONONLY) at 256x256 with transparent-margin trimming
                if (hasExe && (best is null || Math.Max(best.Width, best.Height) < 128))
                {
                    Consider(TryExtractViaShellImageFactory(request.ExecutablePath!, "ShellImageFactory"));
                }

                // 2e. Last-resort GDI fallback (SHDefExtractIconW / ExtractIconEx)
                if (best is null && hasExe)
                {
                    Consider(TryExtractLegacyWin32(request.ExecutablePath!));
                }
            }

            if (best is null) return null;

            var tempPath = outputPngPath + ".tmp";
            File.WriteAllBytes(tempPath, best.PngBytes);
            File.Move(tempPath, outputPngPath, overwrite: true);

            return new ExtractedIconInfo(
                FilePath: outputPngPath,
                PixelWidth: best.Width,
                PixelHeight: best.Height,
                HasTransparency: best.HasTransparency,
                Source: best.Source);
        }
        catch
        {
            return null;
        }
    }

    private static int ScoreCandidate(IconCandidate c)
    {
        int dim = Math.Max(c.Width, c.Height);
        // Prefer authentic PE / .ico / DisplayIcon resources over shell placeholders at equal size
        int sourceBonus = c.Source switch
        {
            "PE RT_GROUP_ICON" => 20,
            "Game .ico" => 15,
            "Uninstall DisplayIcon" => 10,
            "Shortcut Icon" => 8,
            "ShellImageFactory" => 5,
            _ => 0
        };
        return dim * 100 + sourceBonus;
    }

    private static IconCandidate? TryExtractFromPeResources(string pePath, string sourceLabel, int preferredGroupIndex = 0)
    {
        IntPtr hModule = IntPtr.Zero;
        try
        {
            hModule = LoadLibraryExW(pePath, IntPtr.Zero, LoadLibraryAsDatafile | LoadLibraryAsImageResource);
            if (hModule == IntPtr.Zero) return null;

            var groupNames = new List<IntPtr>();
            EnumResourceNamesW(hModule, RtGroupIcon, (_, _, name, _) =>
            {
                groupNames.Add(name);
                return groupNames.Count < 8;
            }, IntPtr.Zero);

            if (groupNames.Count == 0) return null;

            // Check preferred group first, then scan up to 3 groups for the highest-resolution icon
            var orderedGroups = new List<IntPtr>();
            if (preferredGroupIndex >= 0 && preferredGroupIndex < groupNames.Count)
            {
                orderedGroups.Add(groupNames[preferredGroupIndex]);
            }
            foreach (var g in groupNames)
            {
                if (!orderedGroups.Contains(g)) orderedGroups.Add(g);
            }

            byte[]? bestRaw = null;
            int bestDim = 0;
            int bestBpp = 0;
            bool bestIsPng = false;

            foreach (var groupName in orderedGroups.Take(3))
            {
                var grpBytes = ReadResourceBytes(hModule, RtGroupIcon, groupName);
                if (grpBytes is null || grpBytes.Length < 6) continue;

                ushort idType = BinaryPrimitives.ReadUInt16LittleEndian(grpBytes.AsSpan(2, 2));
                ushort idCount = BinaryPrimitives.ReadUInt16LittleEndian(grpBytes.AsSpan(4, 2));
                if (idType != 1 || idCount == 0) continue;

                int offset = 6;
                for (int i = 0; i < idCount && offset + 14 <= grpBytes.Length; i++, offset += 14)
                {
                    int w = grpBytes[offset] == 0 ? 256 : grpBytes[offset];
                    int h = grpBytes[offset + 1] == 0 ? 256 : grpBytes[offset + 1];
                    ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(grpBytes.AsSpan(offset + 6, 2));
                    ushort iconId = BinaryPrimitives.ReadUInt16LittleEndian(grpBytes.AsSpan(offset + 12, 2));

                    var iconBytes = ReadResourceBytes(hModule, RtIcon, new IntPtr(iconId));
                    if (iconBytes is null || iconBytes.Length < 16) continue;

                    bool isPng = IsPngBytes(iconBytes);
                    if (isPng && iconBytes.Length >= 24)
                    {
                        int pw = BinaryPrimitives.ReadInt32BigEndian(iconBytes.AsSpan(16, 4));
                        int ph = BinaryPrimitives.ReadInt32BigEndian(iconBytes.AsSpan(20, 4));
                        if (pw > 0 && ph > 0)
                        {
                            w = pw;
                            h = ph;
                        }
                    }

                    int dim = Math.Max(w, h);
                    if (dim > bestDim || (dim == bestDim && (isPng && !bestIsPng || bpp > bestBpp)))
                    {
                        bestDim = dim;
                        bestBpp = bpp;
                        bestIsPng = isPng;
                        bestRaw = iconBytes;
                    }
                }

                // If primary group already yielded >= 128px, stop scanning secondary icons
                if (bestDim >= 128) break;
            }

            if (bestRaw is null) return null;
            return DecodeIconPayloadToCandidate(bestRaw, sourceLabel);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hModule != IntPtr.Zero) FreeLibrary(hModule);
        }
    }

    private static IconCandidate? TryExtractFromIcoFile(string icoPath, string sourceLabel)
    {
        try
        {
            if (!File.Exists(icoPath)) return null;
            var data = File.ReadAllBytes(icoPath);
            if (data.Length < 22) return null;

            ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2, 2));
            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4, 2));
            if (reserved != 0 || type != 1 || count == 0) return null;

            byte[]? bestRaw = null;
            int bestDim = 0;
            int bestBpp = 0;
            bool bestIsPng = false;

            int offset = 6;
            for (int i = 0; i < count && offset + 16 <= data.Length; i++, offset += 16)
            {
                int w = data[offset] == 0 ? 256 : data[offset];
                int h = data[offset + 1] == 0 ? 256 : data[offset + 1];
                ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 6, 2));
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 8, 4));
                uint imgOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 12, 4));

                if (imgOffset >= data.Length || size == 0 || imgOffset + size > data.Length) continue;
                var entryBytes = data.AsSpan((int)imgOffset, (int)size).ToArray();
                bool isPng = IsPngBytes(entryBytes);
                if (isPng && entryBytes.Length >= 24)
                {
                    int pw = BinaryPrimitives.ReadInt32BigEndian(entryBytes.AsSpan(16, 4));
                    int ph = BinaryPrimitives.ReadInt32BigEndian(entryBytes.AsSpan(20, 4));
                    if (pw > 0 && ph > 0) { w = pw; h = ph; }
                }

                int dim = Math.Max(w, h);
                if (dim > bestDim || (dim == bestDim && (isPng && !bestIsPng || bpp > bestBpp)))
                {
                    bestDim = dim;
                    bestBpp = bpp;
                    bestIsPng = isPng;
                    bestRaw = entryBytes;
                }
            }

            if (bestRaw is null) return null;
            return DecodeIconPayloadToCandidate(bestRaw, sourceLabel);
        }
        catch
        {
            return null;
        }
    }

    private static IconCandidate? DecodeIconPayloadToCandidate(byte[] payload, string sourceLabel)
    {
        try
        {
            if (IsPngBytes(payload))
            {
                using var ms = new MemoryStream(payload);
                using var bmp = new Bitmap(ms);
                return TrimAndEncodeBitmap(bmp, sourceLabel);
            }

            // Reconstruct a single-entry .ico in memory so System.Drawing.Icon decodes DIB + AND mask cleanly
            if (payload.Length < 40) return null;
            int dibW = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4, 4));
            int dibH = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(8, 4))) / 2;
            ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(14, 2));
            if (dibW <= 0 || dibH <= 0 || dibW > 512 || dibH > 512) return null;

            using var icoMs = new MemoryStream(22 + payload.Length);
            Span<byte> hdr = stackalloc byte[22];
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[0..2], 0);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..4], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[4..6], 1);
            hdr[6] = dibW >= 256 ? (byte)0 : (byte)dibW;
            hdr[7] = dibH >= 256 ? (byte)0 : (byte)dibH;
            hdr[8] = 0;
            hdr[9] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[10..12], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr[12..14], bpp);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[14..18], (uint)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[18..22], 22);
            icoMs.Write(hdr);
            icoMs.Write(payload);
            icoMs.Position = 0;

            using var icon = new Icon(icoMs);
            using var bmp2 = icon.ToBitmap();
            return TrimAndEncodeBitmap(bmp2, sourceLabel);
        }
        catch
        {
            return null;
        }
    }

    private static IconCandidate? TryExtractViaShellImageFactory(string filePath, string sourceLabel)
    {
        IntPtr hBitmap = IntPtr.Zero;
        IShellItemImageFactory? factory = null;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            int hr = SHCreateItemFromParsingName(filePath, IntPtr.Zero, iid, out factory);
            if (hr != 0 || factory is null) return null;

            var desired = new SIZE { cx = 256, cy = 256 };
            hr = factory.GetImage(desired, SIIGBF.IconOnly | SIIGBF.BiggerSizeOk, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero) return null;

            using var argb = HBitmapTo32BppArgbBitmap(hBitmap);
            if (argb is null) return null;

            return TrimAndEncodeBitmap(argb, sourceLabel);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (factory is not null) Marshal.ReleaseComObject(factory);
        }
    }

    private static Bitmap? HBitmapTo32BppArgbBitmap(IntPtr hBitmap)
    {
        var bm = new BITMAP();
        if (GetObjectW(hBitmap, Marshal.SizeOf<BITMAP>(), ref bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
        {
            return null;
        }

        int width = bm.bmWidth;
        int height = bm.bmHeight;
        var pixels = new byte[width * height * 4];

        var bi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        IntPtr hdc = GetDC(IntPtr.Zero);
        try
        {
            int lines = GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref bi, 0);
            if (lines == 0) return null;
        }
        finally
        {
            if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
        }

        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, width, height);
        var bmpData = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            Marshal.Copy(pixels, 0, bmpData.Scan0, pixels.Length);
        }
        finally
        {
            bmp.UnlockBits(bmpData);
        }

        return bmp;
    }

    /// <summary>
    /// Detects transparent outer padding (for example when Windows Shell pads a 32x32 or 48x48 icon
    /// inside a 256x256 canvas) and crops to the genuine artwork bounds so we preserve TRUE native resolution.
    /// </summary>
    private static IconCandidate? TrimAndEncodeBitmap(Bitmap source, string sourceLabel)
    {
        int w = source.Width;
        int h = source.Height;
        if (w <= 0 || h <= 0) return null;

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (source.GetPixel(x, y).A > 12)
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY) return null;

        int contentW = maxX - minX + 1;
        int contentH = maxY - minY + 1;

        Bitmap target = source;
        bool ownsTarget = false;

        // Only crop when significant empty padding surrounds the icon (>18% margin)
        if (contentW < w * 0.82 || contentH < h * 0.82)
        {
            // Keep clean square framing if artwork is nearly square
            int side = Math.Max(contentW, contentH);
            int pad = Math.Clamp(side / 32, 0, 4);
            int cropW = Math.Min(w, contentW + pad * 2);
            int cropH = Math.Min(h, contentH + pad * 2);
            int cropX = Math.Clamp(minX - pad, 0, Math.Max(0, w - cropW));
            int cropY = Math.Clamp(minY - pad, 0, Math.Max(0, h - cropH));

            target = new Bitmap(cropW, cropH, PixelFormat.Format32bppArgb);
            ownsTarget = true;
            using var g = Graphics.FromImage(target);
            g.DrawImage(source, new Rectangle(0, 0, cropW, cropH), new Rectangle(cropX, cropY, cropW, cropH), GraphicsUnit.Pixel);
        }

        try
        {
            bool hasTransparency = ImageMetadataHelper.DetectEdgeTransparency(target);
            using var ms = new MemoryStream();
            target.Save(ms, ImageFormat.Png);
            return new IconCandidate(ms.ToArray(), target.Width, target.Height, hasTransparency, sourceLabel);
        }
        finally
        {
            if (ownsTarget) target.Dispose();
        }
    }

    private static IconCandidate? TryExtractFromNearbyIcoFiles(IconExtractionRequest request)
    {
        var dirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.ExecutablePath))
        {
            var exeDir = Path.GetDirectoryName(request.ExecutablePath);
            if (!string.IsNullOrWhiteSpace(exeDir) && Directory.Exists(exeDir)) dirs.Add(exeDir);
        }
        if (!string.IsNullOrWhiteSpace(request.InstallDirectory) && Directory.Exists(request.InstallDirectory))
        {
            if (!dirs.Contains(request.InstallDirectory, StringComparer.OrdinalIgnoreCase))
            {
                dirs.Add(request.InstallDirectory);
            }
        }

        var exeStem = Path.GetFileNameWithoutExtension(request.ExecutablePath ?? string.Empty);
        IconCandidate? best = null;

        foreach (var dir in dirs)
        {
            try
            {
                var icoFiles = Directory.EnumerateFiles(dir, "*.ico", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(f =>
                    {
                        var name = Path.GetFileNameWithoutExtension(f);
                        if (name.Equals(exeStem, StringComparison.OrdinalIgnoreCase)) return 3;
                        if (!string.IsNullOrWhiteSpace(request.Title) && name.Contains(request.Title, StringComparison.OrdinalIgnoreCase)) return 2;
                        if (name.Contains("unins", StringComparison.OrdinalIgnoreCase)) return -2;
                        return 1;
                    })
                    .Take(4);

                foreach (var ico in icoFiles)
                {
                    var name = Path.GetFileNameWithoutExtension(ico);
                    if (name.Contains("unins", StringComparison.OrdinalIgnoreCase)) continue;

                    var cand = TryExtractFromIcoFile(ico, "Game .ico");
                    if (cand is not null && (best is null || Math.Max(cand.Width, cand.Height) > Math.Max(best.Width, best.Height)))
                    {
                        best = cand;
                    }
                }
            }
            catch { }
        }

        return best;
    }

    private static IconCandidate? TryExtractFromUninstallDisplayIcon(IconExtractionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.InstallDirectory) && string.IsNullOrWhiteSpace(request.Title))
        {
            return null;
        }

        var normInstall = PathNormalizer.NormalizeKey(request.InstallDirectory);
        var roots = new (RegistryKey Hive, string SubKey)[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach (var (hive, subKeyPath) in roots)
        {
            try
            {
                using var key = hive.OpenSubKey(subKeyPath, writable: false);
                if (key is null) continue;

                foreach (var name in key.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = key.OpenSubKey(name, writable: false);
                        if (appKey is null) continue;

                        var displayName = appKey.GetValue("DisplayName") as string;
                        var installLoc = appKey.GetValue("InstallLocation") as string;
                        var displayIcon = appKey.GetValue("DisplayIcon") as string;
                        if (string.IsNullOrWhiteSpace(displayIcon)) continue;

                        bool matchesDir = !string.IsNullOrEmpty(normInstall) &&
                                          !string.IsNullOrWhiteSpace(installLoc) &&
                                          string.Equals(PathNormalizer.NormalizeKey(installLoc), normInstall, StringComparison.OrdinalIgnoreCase);

                        bool matchesTitle = !string.IsNullOrWhiteSpace(displayName) &&
                                            !string.IsNullOrWhiteSpace(request.Title) &&
                                            string.Equals(displayName.Trim(), request.Title.Trim(), StringComparison.OrdinalIgnoreCase);

                        if (!matchesDir && !matchesTitle) continue;

                        var (iconFile, iconIndex) = ParseDisplayIconValue(displayIcon);
                        if (string.IsNullOrWhiteSpace(iconFile) || !File.Exists(iconFile)) continue;

                        var ext = Path.GetExtension(iconFile);
                        if (ext.Equals(".ico", StringComparison.OrdinalIgnoreCase))
                        {
                            var icoCand = TryExtractFromIcoFile(iconFile, "Uninstall DisplayIcon");
                            if (icoCand is not null) return icoCand;
                        }
                        else if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                                 ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                 ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
                        {
                            using var bmp = new Bitmap(iconFile);
                            var imgCand = TrimAndEncodeBitmap(bmp, "Uninstall DisplayIcon");
                            if (imgCand is not null) return imgCand;
                        }
                        else
                        {
                            var peCand = TryExtractFromPeResources(iconFile, "Uninstall DisplayIcon", Math.Max(0, iconIndex));
                            if (peCand is not null) return peCand;

                            var shellCand = TryExtractViaShellImageFactory(iconFile, "Uninstall DisplayIcon");
                            if (shellCand is not null) return shellCand;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        return null;
    }

    private static IconCandidate? TryExtractFromNearbyShortcut(IconExtractionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.InstallDirectory) || !Directory.Exists(request.InstallDirectory))
        {
            return null;
        }

        try
        {
            foreach (var lnk in Directory.EnumerateFiles(request.InstallDirectory, "*.lnk", SearchOption.TopDirectoryOnly).Take(3))
            {
                var shellCand = TryExtractViaShellImageFactory(lnk, "Shortcut Icon");
                if (shellCand is not null) return shellCand;
            }
        }
        catch { }

        return null;
    }

    private static IconCandidate? TryExtractLegacyWin32(string executablePath)
    {
        IntPtr hIcon = IntPtr.Zero;
        IntPtr hSmall = IntPtr.Zero;
        try
        {
            uint packedSize = (16u << 16) | 256u;
            int hr = SHDefExtractIconW(executablePath, 0, 0, out hIcon, out hSmall, packedSize);
            if (hr == 0 && hIcon != IntPtr.Zero)
            {
                using var icon = Icon.FromHandle(hIcon);
                using var bmp = icon.ToBitmap();
                var cand = TrimAndEncodeBitmap(bmp, "SHDefExtractIcon");
                if (cand is not null) return cand;
            }
        }
        catch { }
        finally
        {
            if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
            if (hSmall != IntPtr.Zero) DestroyIcon(hSmall);
        }

        try
        {
            var large = new IntPtr[1];
            uint extracted = ExtractIconEx(executablePath, 0, large, null, 1);
            if (extracted > 0 && large[0] != IntPtr.Zero)
            {
                try
                {
                    using var icon = Icon.FromHandle(large[0]);
                    using var bmp = icon.ToBitmap();
                    return TrimAndEncodeBitmap(bmp, "ExtractIconEx");
                }
                finally
                {
                    DestroyIcon(large[0]);
                }
            }
        }
        catch { }

        try
        {
            using var associated = Icon.ExtractAssociatedIcon(executablePath);
            if (associated is not null)
            {
                using var bmp = associated.ToBitmap();
                return TrimAndEncodeBitmap(bmp, "AssociatedIcon");
            }
        }
        catch { }

        return null;
    }

    private static (string? FilePath, int IconIndex) ParseDisplayIconValue(string raw)
    {
        var text = raw.Trim();
        int idx = 0;

        if (text.StartsWith('"'))
        {
            int endQuote = text.IndexOf('"', 1);
            if (endQuote > 1)
            {
                var path = text[1..endQuote];
                var rest = text[(endQuote + 1)..].Trim().TrimStart(',');
                int.TryParse(rest, out idx);
                return (Environment.ExpandEnvironmentVariables(path), idx);
            }
        }

        int comma = text.LastIndexOf(',');
        if (comma > 0 && int.TryParse(text[(comma + 1)..].Trim(), out int parsedIdx))
        {
            return (Environment.ExpandEnvironmentVariables(text[..comma].Trim().Trim('"')), parsedIdx);
        }

        return (Environment.ExpandEnvironmentVariables(text.Trim('"')), 0);
    }

    private static byte[]? ReadResourceBytes(IntPtr hModule, IntPtr resType, IntPtr resName)
    {
        var hRes = FindResourceW(hModule, resName, resType);
        if (hRes == IntPtr.Zero) return null;

        uint size = SizeofResource(hModule, hRes);
        if (size == 0 || size > 4 * 1024 * 1024) return null;

        var hData = LoadResource(hModule, hRes);
        if (hData == IntPtr.Zero) return null;

        var ptr = LockResource(hData);
        if (ptr == IntPtr.Zero) return null;

        var buffer = new byte[size];
        Marshal.Copy(ptr, buffer, 0, (int)size);
        return buffer;
    }

    private static bool IsPngBytes(byte[] bytes)
    {
        if (bytes.Length < PngMagic.Length) return false;
        for (int i = 0; i < PngMagic.Length; i++)
        {
            if (bytes[i] != PngMagic[i]) return false;
        }
        return true;
    }
}
