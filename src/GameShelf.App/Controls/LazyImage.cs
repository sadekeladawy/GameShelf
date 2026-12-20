using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GameShelf.App.Services;

namespace GameShelf.App.Controls;

/// <summary>
/// DPI-aware asynchronous lazy image loader backed by ImageCacheService's bounded LRU cache.
/// Automatically multiplies DecodeWidth by the monitor's DPI scale, never decodes or stretches
/// small images above 1x native pixel size on screen, and supports in-place reload via Revision.
/// </summary>
public static class LazyImage
{
    public static ImageCacheService? CacheService { get; set; }

    private static readonly object RegistryLock = new();
    private static readonly List<WeakReference<Image>> TrackedImages = new();
    private static volatile bool _isHibernated;

    public static bool IsHibernated => _isHibernated;

    public static int LiveTrackedImageCount
    {
        get
        {
            lock (RegistryLock)
            {
                int live = 0;
                for (int i = TrackedImages.Count - 1; i >= 0; i--)
                {
                    if (TrackedImages[i].TryGetTarget(out _)) live++;
                    else TrackedImages.RemoveAt(i);
                }
                return live;
            }
        }
    }

    private static void RegisterImage(Image image)
    {
        lock (RegistryLock)
        {
            bool exists = false;
            for (int i = TrackedImages.Count - 1; i >= 0; i--)
            {
                if (!TrackedImages[i].TryGetTarget(out var target))
                {
                    TrackedImages.RemoveAt(i);
                }
                else if (ReferenceEquals(target, image))
                {
                    exists = true;
                }
            }

            if (!exists)
            {
                TrackedImages.Add(new WeakReference<Image>(image));
            }
        }
    }

    /// <summary>
    /// Enters or exits Deep Tray Hibernation for all LazyImage-managed WPF Image controls.
    /// When hibernating: cancels every in-flight decode and sets Image.Source = null so WPF's
    /// MIL/Direct3D texture pipeline immediately releases cached cover/hero/backdrop bitmaps.
    /// When restoring: reloads ONLY live images currently loaded in the active visual tree.
    /// Must be called on the UI thread (or dispatches automatically if called off-thread).
    /// </summary>
    public static int SetHibernated(bool hibernated)
    {
        _isHibernated = hibernated;

        List<Image> snapshot;
        lock (RegistryLock)
        {
            snapshot = new List<Image>(TrackedImages.Count);
            for (int i = TrackedImages.Count - 1; i >= 0; i--)
            {
                if (TrackedImages[i].TryGetTarget(out var img))
                {
                    snapshot.Add(img);
                }
                else
                {
                    TrackedImages.RemoveAt(i);
                }
            }
        }

        int affected = 0;
        foreach (var img in snapshot)
        {
            try
            {
                void Apply()
                {
                    if (hibernated)
                    {
                        var prevCts = GetLoadCts(img);
                        if (prevCts is not null)
                        {
                            try { prevCts.Cancel(); } catch { }
                            prevCts.Dispose();
                            SetLoadCts(img, null);
                        }

                        if (img.Source is not null)
                        {
                            img.BeginAnimation(UIElement.OpacityProperty, null);
                            img.Source = null;
                            affected++;
                        }
                        SetIsLoading(img, false);
                    }
                    else
                    {
                        var path = GetSourcePath(img);
                        if (!string.IsNullOrWhiteSpace(path) && (img.IsLoaded || img.IsVisible))
                        {
                            affected++;
                            ReloadImage(img);
                        }
                    }
                }

                if (img.Dispatcher.CheckAccess())
                {
                    Apply();
                }
                else
                {
                    img.Dispatcher.Invoke(Apply);
                }
            }
            catch
            {
                // Ignore controls owned by disposed/closing windows
            }
        }

        return affected;
    }

    public static readonly DependencyProperty SourcePathProperty =
        DependencyProperty.RegisterAttached(
            "SourcePath",
            typeof(string),
            typeof(LazyImage),
            new PropertyMetadata(null, OnImageSourceInputChanged));

    public static readonly DependencyProperty DecodeWidthProperty =
        DependencyProperty.RegisterAttached(
            "DecodeWidth",
            typeof(int),
            typeof(LazyImage),
            new PropertyMetadata(240));

    public static readonly DependencyProperty RevisionProperty =
        DependencyProperty.RegisterAttached(
            "Revision",
            typeof(int),
            typeof(LazyImage),
            new PropertyMetadata(0, OnImageSourceInputChanged));

    public static readonly DependencyProperty EnforceNativeCapProperty =
        DependencyProperty.RegisterAttached(
            "EnforceNativeCap",
            typeof(bool),
            typeof(LazyImage),
            new PropertyMetadata(true));

    public static readonly DependencyProperty IsLoadingProperty =
        DependencyProperty.RegisterAttached(
            "IsLoading",
            typeof(bool),
            typeof(LazyImage),
            new PropertyMetadata(false));

    private static readonly DependencyProperty LoadCtsProperty =
        DependencyProperty.RegisterAttached(
            "LoadCts",
            typeof(CancellationTokenSource),
            typeof(LazyImage),
            new PropertyMetadata(null));

    public static string? GetSourcePath(DependencyObject obj) => (string?)obj.GetValue(SourcePathProperty);
    public static void SetSourcePath(DependencyObject obj, string? value) => obj.SetValue(SourcePathProperty, value);

    public static int GetDecodeWidth(DependencyObject obj) => (int)obj.GetValue(DecodeWidthProperty);
    public static void SetDecodeWidth(DependencyObject obj, int value) => obj.SetValue(DecodeWidthProperty, value);

    public static int GetRevision(DependencyObject obj) => (int)obj.GetValue(RevisionProperty);
    public static void SetRevision(DependencyObject obj, int value) => obj.SetValue(RevisionProperty, value);

    public static bool GetEnforceNativeCap(DependencyObject obj) => (bool)obj.GetValue(EnforceNativeCapProperty);
    public static void SetEnforceNativeCap(DependencyObject obj, bool value) => obj.SetValue(EnforceNativeCapProperty, value);

    public static bool GetIsLoading(DependencyObject obj) => (bool)obj.GetValue(IsLoadingProperty);
    private static void SetIsLoading(DependencyObject obj, bool value) => obj.SetValue(IsLoadingProperty, value);

    private static CancellationTokenSource? GetLoadCts(DependencyObject obj) => (CancellationTokenSource?)obj.GetValue(LoadCtsProperty);
    private static void SetLoadCts(DependencyObject obj, CancellationTokenSource? value) => obj.SetValue(LoadCtsProperty, value);

    private static void OnImageSourceInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
        {
            return;
        }

        RegisterImage(image);
        ReloadImage(image);
    }

    private static async void ReloadImage(Image image)
    {
        // Cancel any previous in-flight decode for this recycled image container
        var prevCts = GetLoadCts(image);
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch { }
            prevCts.Dispose();
            SetLoadCts(image, null);
        }

        var path = GetSourcePath(image);
        if (string.IsNullOrWhiteSpace(path) || _isHibernated)
        {
            SetIsLoading(image, false);
            image.Source = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                ResetNativeBounds(image);
            }
            return;
        }

        var cache = CacheService;
        if (cache is null)
        {
            SetIsLoading(image, false);
            return;
        }

        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

        // Compute DPI-aware target pixel decode width (quantized to 32px buckets for high LRU cache hit rate across monitors)
        double dpiScale = GetDpiScaleX(image);
        int baseLogicalWidth = Math.Max(32, GetDecodeWidth(image));
        int rawTargetPx = (int)Math.Ceiling(baseLogicalWidth * dpiScale);
        int decodeWidthPx = ((rawTargetPx + 31) / 32) * 32;
        int requestedRevision = GetRevision(image);

        // Synchronous fast-path when already in LRU memory cache (zero flicker on scroll!)
        var cachedEntry = cache.TryGetCachedEntry(path, decodeWidthPx);
        if (cachedEntry is not null)
        {
            ApplyNativeScaleGuard(image, cachedEntry, dpiScale);
            image.BeginAnimation(UIElement.OpacityProperty, null);
            image.Opacity = 1.0;
            image.Source = cachedEntry.Bitmap;
            SetIsLoading(image, false);
            return;
        }

        image.Source = null;
        SetIsLoading(image, true);
        var cts = new CancellationTokenSource();
        SetLoadCts(image, cts);

        try
        {
            var entry = await cache.LoadEntryAsync(path, decodeWidthPx, cts.Token);
            if (cts.IsCancellationRequested ||
                _isHibernated ||
                !string.Equals(GetSourcePath(image), path, StringComparison.Ordinal) ||
                GetRevision(image) != requestedRevision)
            {
                return;
            }

            SetIsLoading(image, false);

            if (entry is not null)
            {
                ApplyNativeScaleGuard(image, entry, dpiScale);
                image.Source = entry.Bitmap;

                if (AnimationHelper.ShouldAnimate)
                {
                    var anim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160))
                    {
                        EasingFunction = AnimationHelper.EaseOut,
                        FillBehavior = FillBehavior.Stop
                    };
                    image.Opacity = 1.0;
                    image.BeginAnimation(UIElement.OpacityProperty, anim);
                }
                else
                {
                    image.BeginAnimation(UIElement.OpacityProperty, null);
                    image.Opacity = 1.0;
                }
            }
            else
            {
                image.Source = null;
                ResetNativeBounds(image);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during rapid scrolling / container recycling
        }
        catch
        {
            if (!cts.IsCancellationRequested)
            {
                SetIsLoading(image, false);
                image.Source = null;
                ResetNativeBounds(image);
            }
        }
    }

    /// <summary>
    /// Rule 1: Never render an image larger than 1x its native pixel size on screen.
    /// Real/generated 600x900 covers exceed card size even at 200% DPI (600px / 2.0 = 300 DIPs),
    /// while any smaller custom image is capped to exact 1x physical pixels without blurry upscaling.
    /// </summary>
    private static void ApplyNativeScaleGuard(Image image, LoadedImageEntry entry, double dpiScale)
    {
        if (!GetEnforceNativeCap(image) || entry.NativePixelWidth <= 0 || entry.NativePixelHeight <= 0)
        {
            ResetNativeBounds(image);
            return;
        }

        double maxDipW = entry.NativePixelWidth / Math.Max(1.0, dpiScale);
        double maxDipH = entry.NativePixelHeight / Math.Max(1.0, dpiScale);

        image.MaxWidth = maxDipW;
        image.MaxHeight = maxDipH;
        image.StretchDirection = StretchDirection.DownOnly;
    }

    private static void ResetNativeBounds(Image image)
    {
        image.ClearValue(FrameworkElement.MaxWidthProperty);
        image.ClearValue(FrameworkElement.MaxHeightProperty);
        image.ClearValue(Image.StretchDirectionProperty);
    }

    private static double GetDpiScaleX(Visual visual)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(visual);
            if (dpi.DpiScaleX > 0.5 && dpi.DpiScaleX <= 4.0)
            {
                return dpi.DpiScaleX;
            }
        }
        catch
        {
            // Fallback when visual is not yet attached to a PresentationSource
        }

        return 1.0;
    }
}
