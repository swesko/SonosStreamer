using System.Windows;

namespace SonosStreamer.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Show unexpected errors instead of silently closing.
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "Sonos Streamer", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
        base.OnStartup(e);
    }
}
