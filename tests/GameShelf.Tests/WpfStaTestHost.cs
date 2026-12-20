using System.Windows;
using System.Windows.Threading;
using Xunit;

namespace GameShelf.Tests;

[CollectionDefinition("WPF UI", DisableParallelization = true)]
public sealed class WpfUiCollectionDefinition;

/// <summary>
/// Hosts a single persistent STA thread and WPF Application instance for the test AppDomain
/// so all WPF UI tests execute safely without cross-thread Application shutdown conflicts.
/// </summary>
public static class WpfStaTestHost
{
    private static readonly object InitLock = new();
    private static Dispatcher? _dispatcher;

    public static void Run(Action action)
    {
        EnsureStarted();
        Exception? captured = null;

        _dispatcher!.Invoke(() =>
        {
            try
            {
                ResetAppResources();
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });

        if (captured is not null)
        {
            throw new Exception("WPF STA test failed: " + captured.Message, captured);
        }
    }

    public static void Pump(int ms = 120)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void EnsureStarted()
    {
        if (_dispatcher is not null) return;

        lock (InitLock)
        {
            if (_dispatcher is not null) return;

            using var ready = new ManualResetEventSlim(false);
            var thread = new Thread(() =>
            {
                _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
                _ = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                _dispatcher = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "GameShelf.WpfTestSta"
            };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
        }
    }

    private static void ResetAppResources()
    {
        var app = Application.Current;
        if (app is null) return;

        var merged = new ResourceDictionary();
        merged.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/GameShelf;component/Themes/Theme.xaml", UriKind.Absolute) });
        merged.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/GameShelf;component/Themes/Accent.Coral.xaml", UriKind.Absolute) });
        merged.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/GameShelf;component/Themes/Controls.xaml", UriKind.Absolute) });
        merged["BoolToVisibility"] = new GameShelf.App.Converters.BoolToVisibilityConverter();
        merged["InverseBoolToVisibility"] = new GameShelf.App.Converters.BoolToVisibilityConverter { Invert = true };
        merged["InverseBool"] = new GameShelf.App.Converters.InverseBoolConverter();
        merged["NonEmptyToVisibility"] = new GameShelf.App.Converters.NullOrEmptyToVisibilityConverter();
        merged["EmptyToVisibility"] = new GameShelf.App.Converters.NullOrEmptyToVisibilityConverter { Invert = true };
        merged["EnumEqualsBool"] = new GameShelf.App.Converters.EnumEqualsBoolConverter();
        merged["NegateDouble"] = new GameShelf.App.Converters.NegateDoubleConverter();
        app.Resources = merged;
    }
}
