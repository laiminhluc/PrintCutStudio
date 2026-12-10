using System.Windows;
using System.Windows.Media.Imaging;
using PrintCutStudio.App.Controls;
using PrintCutStudio.App.Services;

namespace PrintCutStudio.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Restore saved Light/Dark theme BEFORE base.OnStartup creates StartupUri (MainWindow + MainViewModel)
        ThemeManager.ApplyTheme(ThemeManager.LoadSavedIsDark());
        base.OnStartup(e);
        InputBehaviors.InstallGlobalEnterCommit();

        // Create after base.OnStartup so the WPF pack:// URI scheme is guaranteed registered
        var appIcon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/AppIcon.ico", UriKind.Absolute));
        appIcon.Freeze();

        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window w && w.Icon == null)
                    w.Icon = appIcon;
            }));
    }
}
