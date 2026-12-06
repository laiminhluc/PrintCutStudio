using System.Windows;
using PrintCutStudio.App.ViewModels;

namespace PrintCutStudio.App.Views;

public partial class ImportProfileFromPltWindow : Window
{
    public ImportProfileFromPltWindow(ImportProfileFromPltViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestCloseSuccess += (_, _) =>
        {
            DialogResult = true;
            Close();
        };
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
