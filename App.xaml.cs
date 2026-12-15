using Microsoft.UI.Xaml;

namespace LegionCtl;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        if (Program.StartMinimized)
        {
            _window.StartInBackgroundTray();
        }
        else
        {
            _window.InitializeAndActivate();
        }
    }
}
