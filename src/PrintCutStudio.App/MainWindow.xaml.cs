using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using PrintCutStudio.App.Models;
using PrintCutStudio.App.ViewModels;

namespace PrintCutStudio.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        _viewModel.CanvasRefreshRequested += (_, _) => CanvasControl.InvalidateCanvas();
        _viewModel.CanvasFitRequested += (_, _) => CanvasControl.FitToPage();
        Loaded += (_, _) => CanvasControl.FitToPage();
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closing += OnMainWindowClosing;
        Closed += (_, _) => _viewModel.Dispose();
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        CommitFocusedTextBox();
        if (!_viewModel.ConfirmCloseAllTabs())
            e.Cancel = true;
    }

    private void OnDocumentTabMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is WorkspaceDocumentTab tab)
        {
            CommitFocusedTextBox();
            _viewModel.SelectTabCommand.Execute(tab);
        }
    }

    private void OnDocumentTabClosePreviewMouseDown(object sender, MouseButtonEventArgs e)
        => CommitFocusedTextBox();

    private void OnDocumentTabsPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta * 0.6);
            e.Handled = true;
        }
    }

    private static void CommitFocusedTextBox()
    {
        if (Keyboard.FocusedElement is TextBox tb)
            BindingOperations.GetBindingExpression(tb, TextBox.TextProperty)?.UpdateSource();
    }

    private void OnFitCanvasClick(object sender, RoutedEventArgs e)
        => CanvasControl.FitToPage();

    private void OnZoomInClick(object sender, RoutedEventArgs e)
        => CanvasControl.ZoomBy(1.25);

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
        => CanvasControl.ZoomBy(0.8);

    private void OnCutColorSwatchClick(object sender, RoutedEventArgs e)
        => CutColorToggleBtn.IsChecked = false;

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Shift)) == ModifierKeys.None)
        {
            // Never hijack Ctrl+V while typing inside a TextBox, PasswordBox, or editable ComboBox
            if (Keyboard.FocusedElement is TextBoxBase or PasswordBox)
                return;

            e.Handled = true;
            CommitFocusedTextBox();
            _viewModel.PasteFromClipboardCommand.Execute(null);
        }
    }

    private void OnExitMenuClick(object sender, RoutedEventArgs e)
        => Close();

    private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Any(MainViewModel.IsSupportedDropFile))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnWindowPreviewDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Any(MainViewModel.IsSupportedDropFile))
        {
            e.Handled = true;
            CommitFocusedTextBox();
            _viewModel.HandleDroppedFiles(files);
        }
    }
}
