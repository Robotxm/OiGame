using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OiGame.App;

public partial class App : Application
{
    private MainWindow? _window;
    private readonly bool _autoStart;
    internal static Style SecondaryTextStyle => (Style)Current.Resources["SecondaryTextStyle"];
    internal static TextBlock CardTitle(string text) => new()
    { Text = text, Style = (Style)Current.Resources["CardTitleStyle"] };

    public App(bool autoStart)
    {
        _autoStart = autoStart;
        InitializeComponent();
        UnhandledException += (_, e) => DiagnosticsLog.Write("Unhandled", e.Exception.ToString());
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        await _window.LaunchAsync(_autoStart);
    }

    internal void ActivateMainWindow() => _window?.BringToFront();
}
