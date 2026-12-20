using System.Windows;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;

namespace GameShelf.App.Views;

public partial class AddEditGameDialog : Window
{
    public AddEditGameDialog(GameEditorViewModel viewModel, bool isDarkTheme)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestClose += (_, result) =>
        {
            DialogResult = result;
            Close();
        };

        SourceInitialized += (_, _) => WindowThemeHelper.ApplyWindowChromeDarkMode(this, isDarkTheme);
    }
}
