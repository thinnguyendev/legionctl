using System.Windows;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace LegionCtl;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var sysTheme = ApplicationThemeManager.GetSystemTheme();
        var appTheme = sysTheme is SystemTheme.Light or SystemTheme.Sunrise or SystemTheme.Glow
            ? ApplicationTheme.Light
            : ApplicationTheme.Dark;

        ApplicationThemeManager.Apply(appTheme, WindowBackdropType.Mica, true);

        var mainWin = new MainWindow();
        MainWindow = mainWin;

        if (Program.StartMinimized)
        {
            mainWin.StartInBackgroundTray();
        }
        else
        {
            mainWin.Show();
        }
    }
}
