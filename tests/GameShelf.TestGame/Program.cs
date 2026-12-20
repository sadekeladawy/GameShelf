using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace GameShelf.TestGame;

// A local, bounded child process for real launch and playtime integration tests.
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--background")
        {
            Thread.Sleep(2800);
            return;
        }
        var window = new Window { Title = "GameShelf test session", Height = 180, Width = 320 };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        window.ContentRendered += (_, _) => window.Activate();
        timer.Tick += (_, _) => window.Close();
        timer.Start();
        new Application().Run(window);
    }
}
