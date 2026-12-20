using System.Windows.Controls;
using System.Windows;
using GameShelf.Core.Data;
using GameShelf.App.ViewModels;

namespace GameShelf.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        ProfileName.Text = "Profile · " + LocalProfiles.CurrentName;
        Category.Items.Add("All settings");
        foreach (var h in Sections.Children.OfType<TextBlock>()) Category.Items.Add(h.Text);
        Category.SelectedIndex = 0;
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is SettingsViewModel old) old.SweepRequested -= OpenSweep;
            if (e.NewValue is SettingsViewModel vm) vm.SweepRequested += OpenSweep;
        };
    }
    private void OpenSweep()
    {
        Search.Clear();
        Category.SelectedItem = "Focus sweep";
        Dispatcher.InvokeAsync(() => FocusSweepSettingsCard.BringIntoView());
    }
    private void OpenTools(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        if (owner?.DataContext is MainViewModel vm && sender is Button { Tag: string tab })
            new LibraryTools(vm, int.Parse(tab)) { Owner = owner }.ShowDialog();
    }
    private static IEnumerable<string> Labels(DependencyObject obj)
    {
        if (obj is TextBlock text) yield return text.Text;
        if (obj is ContentControl { Content: string c }) yield return c;
        foreach (var child in LogicalTreeHelper.GetChildren(obj).OfType<DependencyObject>())
            foreach (var label in Labels(child)) yield return label;
    }
    private void FilterSettings(object sender, RoutedEventArgs e)
    {
        if (Sections == null || Category == null || Search == null) return;
        if (sender == Search && Search.Text.Length > 0) Category.SelectedIndex = 0;
        Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var parts = Search.Text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var blocks = Sections.Children.OfType<FrameworkElement>().ToList();
        int visible = 0;
        for (int i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is not TextBlock h) continue;
            int next = i + 1;
            while (next < blocks.Count && blocks[next] is not TextBlock) next++;
            var section = blocks.GetRange(i, next - i);
            bool show = Category.SelectedIndex <= 0 || (string?)Category.SelectedItem == h.Text;
            if (parts.Length > 0)
            {
                var terms = string.Join(" ", section.SelectMany(Labels));
                show &= parts.All(p => terms.Contains(p, StringComparison.CurrentCultureIgnoreCase));
            }
            foreach (var b in section) b.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) visible++;
        }
        if (blocks.FirstOrDefault() is StackPanel top && top.Children[1] is TextBlock hint)
            hint.Text = visible == 0 ? "No matches. Try a shorter search." : "Find a preference, manage profiles or check your library";
        Scroller.ScrollToTop();
    }

    private void OnHotkeyRecorded(object? sender, EventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.NotifyHotkeyChangedFromControl();
        }
    }
}
