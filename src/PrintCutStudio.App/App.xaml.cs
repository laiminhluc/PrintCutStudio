using System.Windows;
using PrintCutStudio.App.Controls;

namespace PrintCutStudio.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        InputBehaviors.InstallGlobalEnterCommit();
    }
}
