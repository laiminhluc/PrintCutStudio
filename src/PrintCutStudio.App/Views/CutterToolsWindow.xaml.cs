using System.Windows;
using PrintCutStudio.App.ViewModels;

namespace PrintCutStudio.App.Views;

public partial class CutterToolsWindow : Window
{
    public CutterToolsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
        => Close();
}
