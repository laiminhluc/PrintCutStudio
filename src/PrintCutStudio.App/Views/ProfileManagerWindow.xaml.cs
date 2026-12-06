using System.Windows;
using System.Windows.Input;
using PrintCutStudio.App.ViewModels;

namespace PrintCutStudio.App.Views;

public partial class ProfileManagerWindow : Window
{
    public ProfileManagerWindow(ProfileManagerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestCloseApplied += (_, _) =>
        {
            DialogResult = true;
            Close();
        };
    }

    private void OnProfileDoubleClicked(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ProfileManagerViewModel vm && vm.HasSelectedProfile)
            vm.SelectAndApplyCommand.Execute(null);
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = (DataContext as ProfileManagerViewModel)?.HasChangesSaved ?? false;
        Close();
    }
}
