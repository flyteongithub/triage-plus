using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using TriagePlus.App.Views;
using TriagePlus.App.Windows;
using Velopack;

namespace TriagePlus.App;

public partial class App : Application
{
    private const string NoElevateFlag = "--no-elevate";

    protected override async void OnStartup(StartupEventArgs e)
    {
        // Velopack runs the exe with special arguments while installing, updating and uninstalling; this handles them and exits.
        VelopackApp.Build().SetArgs(e.Args).Run();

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

        // The exe asks for admin itself rather than through its manifest, so the installer and updater can start it normally.
        if (!Native.IsAdministrator() && !e.Args.Contains(NoElevateFlag) && RelaunchElevated(e.Args))
        {
            Shutdown();
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        if (!Native.IsAdministrator())
        {
            MessageBox.Show(
                window,
                "Triage+ isn't running as administrator, so event log exports, drive health, TPM, BitLocker, Defender, DISM and temperatures will be missing.\n\nRight-click Triage+ and choose \"Run as administrator\" for a full report.",
                "Triage+",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        await window.ViewModel.StartupChecksAsync(window);
    }

    private static bool RelaunchElevated(string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (var a in args)
            {
                info.ArgumentList.Add(a);
            }

            Process.Start(info);
            return true;
        }
        catch (Win32Exception)
        {
            // UAC declined: carry on without admin and say what's missing.
            return false;
        }
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "Triage+", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
