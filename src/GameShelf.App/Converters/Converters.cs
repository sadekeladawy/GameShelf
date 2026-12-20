using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using GameShelf.Core.Models;

namespace GameShelf.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool visible = value is Visibility v && v == Visibility.Visible;
        return Invert ? !visible : visible;
    }
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : false;
}

public sealed class NullOrEmptyToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        bool hasValue = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            int i => i > 0,
            _ => true
        };

        if (Invert) hasValue = !hasValue;
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class EnumEqualsBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is null) return false;
        return string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && parameter is not null)
        {
            return Enum.Parse(targetType, parameter.ToString()!, ignoreCase: true);
        }

        return Binding.DoNothing;
    }
}

public sealed class NegateDoubleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double d ? -d : 0.0;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double d ? -d : 0.0;
}

public static class GameFormatting
{
    public static string FormatPlatform(GamePlatform platform) => platform switch
    {
        GamePlatform.Steam => "Steam",
        GamePlatform.Epic => "Epic",
        GamePlatform.Gog => "GOG",
        GamePlatform.Ea => "EA",
        GamePlatform.Ubisoft => "Ubisoft",
        GamePlatform.Xbox => "Xbox",
        GamePlatform.BattleNet => "Battle.net",
        GamePlatform.Rockstar => "Rockstar",
        GamePlatform.Manual => "Manual",
        GamePlatform.Other => "Other",
        _ => "Folder scan"
    };

    public static string FormatPlaytime(long totalSeconds)
    {
        if (totalSeconds <= 0) return "Never played";
        return GameShelf.Core.Services.PlaytimeStatsService.FormatCompactDuration(totalSeconds);
    }

    public static string FormatDurationCompact(long totalSeconds) =>
        GameShelf.Core.Services.PlaytimeStatsService.FormatCompactDuration(totalSeconds);

    public static string FormatLastPlayed(DateTime? lastPlayedUtc)
    {
        if (!lastPlayedUtc.HasValue) return "Never";

        var local = lastPlayedUtc.Value.ToLocalTime();
        var today = DateTime.Now.Date;
        var days = (today - local.Date).Days;

        return days switch
        {
            <= 0 => "Today",
            1 => "Yesterday",
            < 7 => $"{days} days ago",
            _ => local.ToString("MMM d, yyyy", CultureInfo.CurrentCulture)
        };
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
    }

    public static string MakeMonogram(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "G";

        var words = title.Split([' ', '-', '_', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2)
        {
            return $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}";
        }

        var trimmed = title.Trim();
        return trimmed.Length >= 2
            ? trimmed[..2].ToUpperInvariant()
            : trimmed.ToUpperInvariant();
    }

    public static bool CheckExecutableExists(Game game)
    {
        if (!string.IsNullOrWhiteSpace(game.ExecutablePath))
        {
            return File.Exists(game.ExecutablePath);
        }

        if (!string.IsNullOrWhiteSpace(game.LaunchUri) &&
            !string.IsNullOrWhiteSpace(game.InstallDirectory))
        {
            return Directory.Exists(game.InstallDirectory);
        }

        return false;
    }
}
