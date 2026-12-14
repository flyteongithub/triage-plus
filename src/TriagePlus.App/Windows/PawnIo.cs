using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace TriagePlus.App.Windows;

/// <summary>
/// PawnIO is the signed kernel driver LibreHardwareMonitor needs for CPU, motherboard and RAM sensors.
/// Triage+ only installs it when the user says yes, after checking the download is signed by its author.
/// </summary>
internal static partial class PawnIo
{
    private const string SetupUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";

    // Signer of PawnIO_setup.exe: CN=namazso.eu, O=namazso.
    private const string Signer = "O=namazso";

    public static bool IsInstalled()
    {
        using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
        using var uninstall = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
        return service is not null || uninstall is not null;
    }

    /// <summary>Asked once per Windows user on installed copies; the main window still offers it afterwards.</summary>
    public static bool Asked
    {
        get => Registry.GetValue(@"HKEY_CURRENT_USER\Software\TriagePlus", "PawnIoAsked", null) is 1;
        set => Registry.SetValue(@"HKEY_CURRENT_USER\Software\TriagePlus", "PawnIoAsked", value ? 1 : 0, RegistryValueKind.DWord);
    }

    public const string Explanation =
        "PawnIO is a free, signed driver that lets Triage+ read CPU, motherboard and RAM temperatures. "
        + "LibreHardwareMonitor and Fan Control use it too.\n\n"
        + "FACEIT anti-cheat blocks PawnIO, so don't install it on PCs used for FACEIT games. "
        + "It can be removed later from Settings > Apps.";

    /// <summary>Downloads the official installer, checks its signature and runs it silently. Returns null on success, or what went wrong.</summary>
    public static async Task<string?> InstallAsync(CancellationToken token = default)
    {
        var path = Path.Combine(Path.GetTempPath(), $"PawnIO_setup_{Guid.NewGuid():N}.exe");
        try
        {
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("TriagePlus");
                await using var source = await http.GetStreamAsync(SetupUrl, token);
                await using var file = File.Create(path);
                await source.CopyToAsync(file, token);
            }

            if (!IsTrusted(path))
            {
                return "The downloaded installer isn't validly signed by PawnIO's author, so it wasn't run.";
            }

            using var process = Process.Start(new ProcessStartInfo(path, "-install -silent") { UseShellExecute = true, Verb = "runas" })!;
            await process.WaitForExitAsync(token);
            return process.ExitCode is 0 or 3010 || IsInstalled() ? null : $"The PawnIO installer exited with code {process.ExitCode}.";
        }
        catch (Win32Exception)
        {
            return "Administrator permission was declined.";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            return $"Couldn't download PawnIO: {ex.Message}";
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }

    private static bool IsTrusted(string path)
    {
        if (VerifySignature(path) != 0)
        {
            return false;
        }

#pragma warning disable SYSLIB0057
        using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
        return cert.Subject.Contains(Signer, StringComparison.OrdinalIgnoreCase);
    }

    // WinVerifyTrust with the standard Authenticode policy: valid signature and a chain to a trusted root.
    private static unsafe int VerifySignature(string path)
    {
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        fixed (char* file = path)
        {
            var fileInfo = new WinTrustFileInfo { Size = (uint)sizeof(WinTrustFileInfo), FilePath = file };
            var data = new WinTrustData
            {
                Size = (uint)sizeof(WinTrustData),
                UiChoice = 2, // none
                UnionChoice = 1, // file
                File = &fileInfo,
                StateAction = 0,
            };
            return WinVerifyTrust(IntPtr.Zero, &action, &data);
        }
    }

    [LibraryImport("wintrust.dll")]
    private static unsafe partial int WinVerifyTrust(IntPtr hwnd, Guid* action, WinTrustData* data);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WinTrustFileInfo
    {
        public uint Size;
        public char* FilePath;
        public IntPtr File;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WinTrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public WinTrustFileInfo* File;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProvFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }
}
