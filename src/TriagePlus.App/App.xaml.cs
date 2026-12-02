using System.Windows;
using System.Windows.Threading;
using TriagePlus.App.Views;
using TriagePlus.App.Windows;

namespace TriagePlus.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        if (e.Args.Any(a => a.Equals(Cli.Flag, StringComparison.OrdinalIgnoreCase)))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Cli.RunAsync(e.Args));
            return;
        }

        if (e.Args is [UiSnapshot.Flag, var folder, ..])
        {
            _ = UiSnapshot.RunAsync(this, folder);
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        // The manifest asks for admin, so this only shows if someone works around it.
        if (!Native.IsAdministrator())
        {
            MessageBox.Show(
                window,
                "Triage+ isn't running as administrator, so event log exports, drive health, TPM, BitLocker, Defender and DISM will be missing.\n\nRight-click Triage+ and choose \"Run as administrator\" for a full report.",
                "Triage+",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "Triage+", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
