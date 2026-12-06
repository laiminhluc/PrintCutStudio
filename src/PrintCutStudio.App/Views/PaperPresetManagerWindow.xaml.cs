using System.Windows;
using System.Windows.Input;
using PrintCutStudio.App.ViewModels;

namespace PrintCutStudio.App.Views;

public partial class PaperPresetManagerWindow : Window
{
    public PaperPresetManagerWindow(PaperPresetManagerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) =>
        {
            DialogResult = true;
            Close();
        };
    }

    private void OnPresetDoubleClicked(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is PaperPresetManagerViewModel vm && vm.CanSelectAndApply)
        {
            vm.SelectAndApplyCommand.Execute(null);
        }
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = (DataContext as PaperPresetManagerViewModel)?.HasChanges ?? false;
        Close();
    }
}
