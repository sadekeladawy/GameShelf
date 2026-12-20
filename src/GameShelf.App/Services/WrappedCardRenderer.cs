using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameShelf.Core.Models;

namespace GameShelf.App.Services;

/// <summary>
/// Renders a crisp, frosted dark-glass "GameShelf Wrapped" shareable recap PNG off-screen using native WPF
/// RenderTargetBitmap + PngBitmapEncoder (zero third-party libraries). Immediately releases all bitmap
/// references upon completion so RAM stays low.
/// </summary>
public static class WrappedCardRenderer
{
    public const int WidescreenWidth = 1200;
    public const int WidescreenHeight = 675;
    public const int PortraitWidth = 1080;
    public const int PortraitHeight = 1350;

    public static void RenderToPngFile(WrappedSummaryData data, bool portrait, string outputPngPath)
    {
        ArgumentNullException.ThrowIfNull(data);
        var rtb = RenderBitmap(data, portrait);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));

        var dir = Path.GetDirectoryName(outputPngPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        using var fs = new FileStream(outputPngPath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);
    }

    public static void RenderToClipboard(WrappedSummaryData data, bool portrait)
    {
        ArgumentNullException.ThrowIfNull(data);
        var rtb = RenderBitmap(data, portrait);
        Clipboard.SetImage(rtb);
    }

    public static RenderTargetBitmap RenderBitmap(WrappedSummaryData data, bool portrait)
    {
        int width = portrait ? PortraitWidth : WidescreenWidth;
        int height = portrait ? PortraitHeight : WidescreenHeight;

        var root = BuildVisual(data, width, height, portrait);
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        rtb.Freeze();
        return rtb;
    }

    private static FrameworkElement BuildVisual(WrappedSummaryData data, int width, int height, bool portrait)
    {
        var accent = Color.FromRgb(0xFF, 0x8A, 0x5C);
        var accentBrush = Freeze(new SolidColorBrush(accent));
        var textPrimary = Freeze(new SolidColorBrush(Color.FromRgb(0xED, 0xED, 0xED)));
        var textSecondary = Freeze(new SolidColorBrush(Color.FromRgb(0xA1, 0xA1, 0xA6)));
        var textMuted = Freeze(new SolidColorBrush(Color.FromRgb(0x85, 0x85, 0x8B)));
        var cardBg = Freeze(new SolidColorBrush(Color.FromArgb(0xC8, 0x1B, 0x1B, 0x1E)));
        var cardBorder = Freeze(new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)));
        var displayFont = new FontFamily("Segoe UI Variable Display, Segoe UI");
        var bodyFont = new FontFamily("Segoe UI Variable Text, Segoe UI");
        var monoFont = new FontFamily("Cascadia Mono, Consolas, Courier New");

        var root = new Grid
        {
            Width = width,
            Height = height,
            Background = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x12)))
        };

        // Optional atmospheric featured screenshot backdrop (soft low opacity)
        if (!string.IsNullOrWhiteSpace(data.FeaturedScreenshotPath) && File.Exists(data.FeaturedScreenshotPath))
        {
            var bgBmp = LoadFrozenBitmap(data.FeaturedScreenshotPath, width);
            if (bgBmp is not null)
            {
                root.Children.Add(new Image
                {
                    Source = bgBmp,
                    Stretch = Stretch.UniformToFill,
                    Opacity = 0.20
                });
            }
        }

        // Clean neutral slate readability scrim (no decorative glow blobs)
        root.Children.Add(new Border
        {
            Background = Freeze(new LinearGradientBrush(
                Color.FromArgb(0x80, 0x10, 0x10, 0x12),
                Color.FromArgb(0xEA, 0x10, 0x10, 0x12),
                new Point(0, 0),
                new Point(0, 1)))
        });

        // Main neutral graphite frame
        var frame = new Border
        {
            Margin = new Thickness(portrait ? 48 : 44),
            Padding = new Thickness(portrait ? 44 : 40, portrait ? 40 : 32, portrait ? 44 : 40, portrait ? 36 : 28),
            CornerRadius = new CornerRadius(16),
            Background = Freeze(new SolidColorBrush(Color.FromArgb(0xCC, 0x16, 0x16, 0x18))),
            BorderBrush = cardBorder,
            BorderThickness = new Thickness(1)
        };

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 1. Header with signature 2px vertical accent rule
        var header = new Border
        {
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(16, 2, 0, 2)
        };
        var headerStack = new StackPanel();
        headerStack.Children.Add(new TextBlock
        {
            Text = "GameShelf recap",
            FontFamily = bodyFont,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = textMuted
        });
        headerStack.Children.Add(new TextBlock
        {
            Text = data.PeriodTitle,
            FontFamily = displayFont,
            FontSize = portrait ? 48 : 40,
            FontWeight = FontWeights.SemiBold,
            Foreground = textPrimary,
            Margin = new Thickness(0, 4, 0, 0)
        });
        headerStack.Children.Add(new TextBlock
        {
            Text = data.DateRangeSubtitle,
            FontFamily = bodyFont,
            FontSize = portrait ? 18 : 15,
            Foreground = textSecondary,
            Margin = new Thickness(0, 4, 0, 0)
        });
        header.Child = headerStack;
        Grid.SetRow(header, 0);
        layout.Children.Add(header);

        // 2. KPI Strip (4 Neutral Stat Tiles with tabular monospace numerals)
        var kpiGrid = new Grid { Margin = new Thickness(0, portrait ? 32 : 24, 0, portrait ? 32 : 24) };
        if (portrait)
        {
            kpiGrid.ColumnDefinitions.Add(new ColumnDefinition());
            kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            kpiGrid.ColumnDefinitions.Add(new ColumnDefinition());
            kpiGrid.RowDefinitions.Add(new RowDefinition());
            kpiGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
            kpiGrid.RowDefinitions.Add(new RowDefinition());

            PlaceTile(kpiGrid, BuildKpiTile("Total playtime", data.TotalHoursText, accentBrush, cardBg, cardBorder, textMuted, monoFont, bodyFont, portrait), 0, 0);
            PlaceTile(kpiGrid, BuildKpiTile("Sessions", data.SessionCount.ToString(), textPrimary, cardBg, cardBorder, textMuted, monoFont, bodyFont, portrait), 0, 2);
            PlaceTile(kpiGrid, BuildKpiTile("Longest streak", $"{data.LongestStreakDays} {(data.LongestStreakDays == 1 ? "day" : "days")}", textPrimary, cardBg, cardBorder, textMuted, monoFont, bodyFont, portrait), 2, 0);
            PlaceTile(kpiGrid, BuildKpiTile("Games beaten", data.GamesBeatenCount.ToString(), textPrimary, cardBg, cardBorder, textMuted, monoFont, bodyFont, portrait), 2, 2);
        }
        else
        {
            for (int c = 0; c < 4; c++)
            {
                if (c > 0) kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
                kpiGrid.ColumnDefinitions.Add(new ColumnDefinition());
            }
            PlaceTile(kpiGrid, BuildKpiTile("Total playtime", data.TotalHoursText, accentBrush, cardBg, cardBorder, textMuted, monoFont, bodyFont, portrait), 0, 0);
            PlaceTile(kpiGrid, BuildKpiTile("Sessions", data.SessionCount.ToString(), textPrimary, cardBg, cardBorder, textMuted, monoFont, bodyFont, portrait), 0, 2);
            PlaceTile(kpiGrid, BuildKpiTile("Longest streak", $"{data.LongestStreakDays} {(data.LongestStreakDays == 1 ? "day" : "days")}", textPrimary, cardBg, cardBorder, textMuted, monoFont, bodyFont, portrait), 0, 4);
            PlaceTile(kpiGrid, BuildKpiTile("Games beaten", data.GamesBeatenCount.ToString(), textPrimary, cardBg, cardBorder, textMuted, monoFont, bodyFont, portrait), 0, 6);
        }
        Grid.SetRow(kpiGrid, 1);
        layout.Children.Add(kpiGrid);

        // 3. Top 3 Games Showcase
        var topPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        topPanel.Children.Add(new TextBlock
        {
            Text = "Top games",
            FontFamily = bodyFont,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = textMuted,
            Margin = new Thickness(0, 0, 0, 12)
        });

        if (data.TopGames.Count == 0)
        {
            topPanel.Children.Add(new TextBlock
            {
                Text = "Play games through GameShelf to build your recap",
                FontFamily = bodyFont,
                FontSize = 16,
                Foreground = textSecondary
            });
        }
        else if (portrait)
        {
            foreach (var game in data.TopGames)
            {
                topPanel.Children.Add(BuildPortraitGameRow(game, textMuted, cardBg, cardBorder, textPrimary, textSecondary, displayFont, monoFont));
            }
        }
        else
        {
            var topGrid = new Grid();
            for (int i = 0; i < data.TopGames.Count; i++)
            {
                if (i > 0) topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
                topGrid.ColumnDefinitions.Add(new ColumnDefinition());
                var card = BuildLandscapeGameCard(data.TopGames[i], textMuted, cardBg, cardBorder, textPrimary, textSecondary, displayFont, monoFont);
                Grid.SetColumn(card, i * 2);
                topGrid.Children.Add(card);
            }
            topPanel.Children.Add(topGrid);
        }

        Grid.SetRow(topPanel, 2);
        layout.Children.Add(topPanel);

        // 4. Footer Watermark
        var footer = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        footer.Children.Add(new TextBlock
        {
            Text = $"{data.GamesPlayedCount} {(data.GamesPlayedCount == 1 ? "game" : "games")} played",
            FontFamily = monoFont,
            FontSize = 13,
            Foreground = textMuted,
            VerticalAlignment = VerticalAlignment.Center
        });
        footer.Children.Add(new TextBlock
        {
            Text = "GameShelf",
            FontFamily = displayFont,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = textSecondary,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetRow(footer, 3);
        layout.Children.Add(footer);

        frame.Child = layout;
        root.Children.Add(frame);
        return root;
    }

    private static Border BuildKpiTile(
        string label,
        string value,
        Brush valueBrush,
        Brush cardBg,
        Brush cardBorder,
        Brush mutedBrush,
        FontFamily displayFont,
        FontFamily bodyFont,
        bool portrait)
    {
        return new Border
        {
            Background = cardBg,
            BorderBrush = cardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(portrait ? 20 : 16, portrait ? 16 : 14, portrait ? 20 : 16, portrait ? 16 : 14),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock
                    {
                        Text = label,
                        FontFamily = bodyFont,
                        FontSize = 12,
                        FontWeight = FontWeights.Medium,
                        Foreground = mutedBrush
                    },
                    new TextBlock
                    {
                        Text = value,
                        FontFamily = displayFont,
                        FontSize = portrait ? 30 : 26,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = valueBrush,
                        Margin = new Thickness(0, 6, 0, 0)
                    }
                }
            }
        };
    }

    private static Border BuildLandscapeGameCard(
        WrappedTopGameEntry entry,
        Brush accentBrush,
        Brush cardBg,
        Brush cardBorder,
        Brush textPrimary,
        Brush textSecondary,
        FontFamily displayFont,
        FontFamily bodyFont)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cover = BuildCoverThumbnail(entry.CoverImagePath, entry.Title, 84, 126, textSecondary, displayFont);
        Grid.SetColumn(cover, 0);
        grid.Children.Add(cover);

        var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(new TextBlock
        {
            Text = $"#{entry.Rank}",
            FontFamily = displayFont,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = accentBrush
        });
        meta.Children.Add(new TextBlock
        {
            Text = entry.Title,
            FontFamily = displayFont,
            FontSize = 19,
            FontWeight = FontWeights.SemiBold,
            Foreground = textPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 52,
            Margin = new Thickness(0, 4, 0, 0)
        });
        meta.Children.Add(new TextBlock
        {
            Text = entry.DurationText,
            FontFamily = bodyFont,
            FontSize = 14,
            Foreground = textSecondary,
            Margin = new Thickness(0, 6, 0, 0)
        });
        Grid.SetColumn(meta, 2);
        grid.Children.Add(meta);

        return new Border
        {
            Background = cardBg,
            BorderBrush = cardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16),
            Child = grid
        };
    }

    private static Border BuildPortraitGameRow(
        WrappedTopGameEntry entry,
        Brush accentBrush,
        Brush cardBg,
        Brush cardBorder,
        Brush textPrimary,
        Brush textSecondary,
        FontFamily displayFont,
        FontFamily bodyFont)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var rankTb = new TextBlock
        {
            Text = $"#{entry.Rank}",
            FontFamily = displayFont,
            FontSize = 26,
            FontWeight = FontWeights.Bold,
            Foreground = accentBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(rankTb, 0);
        grid.Children.Add(rankTb);

        var cover = BuildCoverThumbnail(entry.CoverImagePath, entry.Title, 88, 132, textSecondary, displayFont);
        Grid.SetColumn(cover, 1);
        grid.Children.Add(cover);

        var titleTb = new TextBlock
        {
            Text = entry.Title,
            FontFamily = displayFont,
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            Foreground = textPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleTb, 3);
        grid.Children.Add(titleTb);

        var durTb = new TextBlock
        {
            Text = entry.DurationText,
            FontFamily = bodyFont,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = textSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 0, 0)
        };
        Grid.SetColumn(durTb, 4);
        grid.Children.Add(durTb);

        return new Border
        {
            Background = cardBg,
            BorderBrush = cardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(20, 16, 22, 16),
            Margin = new Thickness(0, 0, 0, 16),
            Child = grid
        };
    }

    private static Border BuildCoverThumbnail(string? coverPath, string title, int w, int h, Brush fallbackText, FontFamily displayFont)
    {
        var border = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(10),
            Background = Freeze(new SolidColorBrush(Color.FromRgb(0x28, 0x22, 0x33))),
            ClipToBounds = true
        };

        var bmp = !string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath)
            ? LoadFrozenBitmap(coverPath, w * 2)
            : null;

        if (bmp is not null)
        {
            border.Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
        }
        else
        {
            border.Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(title) ? "G" : title[..1].ToUpperInvariant(),
                FontFamily = displayFont,
                FontSize = 28,
                FontWeight = FontWeights.Bold,
                Foreground = fallbackText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        return border;
    }

    private static BitmapImage? LoadFrozenBitmap(string path, int decodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = Math.Max(64, decodeWidth);
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void PlaceTile(Grid grid, UIElement el, int row, int col)
    {
        Grid.SetRow(el, row);
        Grid.SetColumn(el, col);
        grid.Children.Add(el);
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze) freezable.Freeze();
        return freezable;
    }
}
