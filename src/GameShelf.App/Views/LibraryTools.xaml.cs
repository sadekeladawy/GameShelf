using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using GameShelf.App.ViewModels;
using GameShelf.Core.Data;
using Microsoft.Win32;

namespace GameShelf.App.Views;

public partial class LibraryTools : Window
{
    private readonly MainViewModel _vm;
    private string? _file;
    private bool _busy;
    public LibraryTools(MainViewModel vm, int page)
    {
        InitializeComponent();
        _vm = vm;
        Active.Text = "Current profile · " + LocalProfiles.CurrentName;
        ProfileList.ItemsSource = LocalProfiles.List().ToList();
        ProfileList.SelectedItem = LocalProfiles.CurrentName;
        Closing += (_, e) => e.Cancel = _busy;
        BuildLayout();
        new[] { Home, Health, Profiles, Transfer }[page].IsChecked = true;
    }

    private void SelectPage(object sender, RoutedEventArgs e)
    {
        int i = int.Parse((string)((RadioButton)sender).Tag);
        for (int j = 0; j < Pages.Children.Count; j++) Pages.Children[j].Visibility = i == j ? Visibility.Visible : Visibility.Collapsed;
        Status.Text = "";
        if (i == 1) Check(sender, e);
    }
    private async Task Run(Func<Task> work)
    {
        if (_busy) return;
        try { _busy = true; IsEnabled = false; Status.Text = "Working…"; await work(); }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { IsEnabled = true; _busy = false; }
    }
    private async Task Save()
    {
        await Run(async () => { await _vm.SavePreferencesAsync(); Status.Text = "Saved for this profile"; });
    }
    private void BuildLayout()
    {
        LayoutRows.Children.Clear();
        var prefs = _vm.Layout;
        Resume.IsChecked = !prefs.Hidden.Contains("Resume");
        Separate.IsChecked = prefs.SeparateCopies;
        foreach (string label in prefs.Order)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            foreach (int delta in new[] { 1, -1 })
            {
                var b = new Button
                {
                    Content = delta == 1 ? "Down" : "Up",
                    Style = (Style)FindResource("SecondaryButtonStyle"),
                    Width = 76,
                    Margin = new Thickness(6, 0, 0, 0),
                    IsEnabled = prefs.Order.IndexOf(label) + delta >= 0 && prefs.Order.IndexOf(label) + delta < prefs.Order.Count
                };
                b.Click += async (_, _) =>
                {
                    int index = prefs.Order.IndexOf(label);
                    prefs.Order.RemoveAt(index);
                    prefs.Order.Insert(index + delta, label);
                    BuildLayout();
                    await Save();
                };
                DockPanel.SetDock(b, Dock.Right); row.Children.Add(b);
            }
            var check = new CheckBox
            {
                Content = label,
                IsChecked = !prefs.Hidden.Contains(label),
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)FindResource("ToggleSwitchStyle")
            };
            check.Click += async (_, _) =>
            {
                if (check.IsChecked == true) prefs.Hidden.Remove(label); else prefs.Hidden.Add(label);
                await Save();
            };
            row.Children.Add(check); LayoutRows.Children.Add(row);
        }
    }
    private async void UpdateCheck(object sender, RoutedEventArgs e)
    {
        if (Resume.IsChecked == true) _vm.Layout.Hidden.Remove("Resume"); else _vm.Layout.Hidden.Add("Resume");
        _vm.Layout.SeparateCopies = Separate.IsChecked == true;
        await Save();
    }
    private async void Check(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        Issues.Children.Clear();
        var rows = await _vm.CheckLibraryAsync();
        HealthSummary.Text = $"{_vm.AllGamesSnapshot.Count} installations · {rows.Count} {(rows.Count == 1 ? "item" : "items")} to review";
        foreach (var issue in rows)
        {
            var b = new Button
            {
                Style = (Style)FindResource("SecondaryButtonStyle"),
                Margin = new Thickness(0, 0, 0, 6),
                Content = new TextBlock { Text = issue.Title + "   ·   " + issue.Category + "\n" + issue.Detail, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 610 },
                ToolTip = issue.Detail,
                HorizontalContentAlignment = HorizontalAlignment.Left
            };
            b.Click += (_, _) => { Close(); _vm.OpenGameDetailsById(issue.GameId); _vm.DetailsTab = issue.Tab; };
            Issues.Children.Add(b);
        }
        Status.Text = rows.Count == 0 ? "No issues found" : "Checks complete";
    });

    private void Switch(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_vm.IsAnyGameRunning || _vm.HasPendingLaunch || _vm.IsScanning || _vm.IsSaveVaultBusy)
                throw new InvalidOperationException("Wait for games, scans and backups to finish.");
            string name = NewName.Text.Trim().Length > 0 ? NewName.Text.Trim() : ProfileList.SelectedItem as string ?? "Default";
            string path = LocalProfiles.PathFor(name);
            if (LocalProfiles.CurrentPath.Equals(path, StringComparison.OrdinalIgnoreCase)) return;
            if (MessageBox.Show(this, "Restart GameShelf with profile “" + name + "”?", "Switch profile", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            var old = LocalProfiles.CurrentName;
            LocalProfiles.Select(name);
            try
            {
                Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "--after", Environment.ProcessId.ToString() }, UseShellExecute = false });
            }
            catch { LocalProfiles.Select(old); throw; }
            Application.Current.Shutdown();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    private async void Export(object sender, RoutedEventArgs e)
    {
        if (_vm.IsAnyGameRunning || _vm.HasPendingLaunch || _vm.IsSaveVaultBusy || _vm.IsScanning)
        { Status.Text = "Finish games, scans and backups before exporting."; return; }
        var pick = new SaveFileDialog { FileName = $"GameShelf-{LocalProfiles.CurrentName}-{DateTime.Now:yyyyMMdd-HHmmss}", DefaultExt = ".gshelf", Filter = "GameShelf library|*.gshelf" };
        if (pick.ShowDialog(this) != true) return;
        bool saves = IncludeSaves.IsChecked == true;
        await Run(async () =>
        {
            var summary = await Task.Run(() => LibraryTransfer.Export(_vm.Settings.Paths, pick.FileName, saves));
            Status.Text = $"Exported {summary.Games} games and {summary.Snapshots} verified snapshots. Legacy or invalid backups are excluded.";
        });
    }
    private void Preview(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFileDialog { Filter = "GameShelf library|*.gshelf" };
        if (pick.ShowDialog(this) != true) return;
        try
        {
            var summary = LibraryTransfer.Preview(pick.FileName);
            _file = pick.FileName;
            PreviewBox.Visibility = Visibility.Visible;
            Folders.Text = string.Join("\n", summary.Folders.Select(p => (Directory.Exists(p) ? "Found · " : "Missing · ") + p));
            Status.Text = $"{summary.Games} games · {summary.Snapshots} saves · {summary.Folders.Count(p => !Directory.Exists(p))} missing folders";
        }
        catch (Exception ex) { _file = null; PreviewBox.Visibility = Visibility.Collapsed; Status.Text = ex.Message; }
    }
    private async void Import(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var name = ImportName.Text.Trim();
        string target = LocalProfiles.PathFor(name);
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pair in Mappings.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts.Any(p => !Path.IsPathFullyQualified(p))) throw new IOException("Use full paths separated by =");
            roots.Add(parts[0], parts[1]);
        }
        await Task.Run(() => LibraryTransfer.ImportAsync(_file!, target, roots));
        ProfileList.ItemsSource = LocalProfiles.List().ToList();
        ProfileList.SelectedItem = name;
        NewName.Clear();
        Profiles.IsChecked = true;
        Status.Text = "Imported. Switch profiles to open the new library.";
    });
    private void Done(object sender, RoutedEventArgs e) => Close();
}
