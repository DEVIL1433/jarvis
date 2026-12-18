using Microsoft.UI.Xaml;

namespace Jarvis.App;

public partial class App : Application
{
    Window? _window;
    public App()
    {
        UnhandledException += (s, e) => { JarvisCore.Log("unhandled: " + e.Exception); e.Handled = true; };
        JarvisCore.Log("app ctor start");
        try { InitializeComponent(); JarvisCore.Log("app xaml ok"); }
        catch (Exception ex) { JarvisCore.Log("app xaml FAIL: " + ex); throw; }
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        JarvisCore.Log("onlaunched start");
        try
        {
            _window = new MainWindow();
            JarvisCore.Log("mainwindow created");
            _window.Activate();
            JarvisCore.Log("window activated");
        }
        catch (Exception ex) { JarvisCore.Log("onlaunched FAIL: " + ex); throw; }
    }
}
