using System.Windows;
using PrintCutStudio.App.ViewModels;

namespace PrintCutStudio.App.Views;

public partial class ExportPdfDialog : Window
{
    public ExportPdfDialog(ExportPdfViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnExportClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
