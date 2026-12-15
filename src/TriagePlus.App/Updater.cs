using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using TriagePlus.App.Collection;

namespace TriagePlus.App;

/// <summary>A newer release on GitHub: its version, the installer for this PC and the release page.</summary>
internal sealed record UpdateInfo(Version Version, string? InstallerUrl, string PageUrl);

/// <summary>
/// Checks GitHub for a newer release. Installed copies (TriagePlus-Setup) download the new installer and run it silently;
/// the portable exe only shows that a new version is out.
/// </summary>
internal static class Updater
{
    private const string LatestRelease = "https://api.github.com/repos/flyteongithub/triage-plus/releases/latest";

    private const string SettingsKey = @"HKEY_LOCAL_MACHINE\Software\flyte\Triage+";

    /// <summary>Installed by TriagePlus-Setup: Inno Setup leaves its uninstaller next to the exe.</summary>
    public static bool IsInstalled => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    /// <summary>The installer's "Check for updates when Triage+ opens" option. Portable copies always check.</summary>
    public static bool CheckOnLaunch => !IsInstalled || Registry.GetValue(SettingsKey, "CheckUpdates", 1) is not 0;

    public static string Arch => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    public static Version Current => Version.TryParse(ReportRunner.Version.Split('-', '+')[0], out var v) ? v : new Version(0, 0);

    /// <summary>The newer release, or null when this is the latest or GitHub can't be reached.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken token = default)
    {
        try
        {
            using var http = Client(TimeSpan.FromSeconds(15));
            var release = await http.GetFromJsonAsync<Release>(LatestRelease, token);
            if (release is null || !Version.TryParse(release.Tag.TrimStart('v', 'V'), out var latest) || latest <= Current)
            {
                return null;
            }

            var installer = release.Assets.FirstOrDefault(a => a.Name.Equals($"TriagePlus-Setup-{Arch}.exe", StringComparison.OrdinalIgnoreCase));
            return new UpdateInfo(latest, installer?.Url, release.Page);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Downloads the installer and runs it silently; it closes Triage+, updates it and opens it again.</summary>
    public static async Task InstallAsync(UpdateInfo update, Action<int> progress, CancellationToken token = default)
    {
        if (update.InstallerUrl is null)
        {
            throw new InvalidOperationException("This release has no installer for this PC.");
        }

        var path = Path.Combine(Path.GetTempPath(), $"TriagePlus-Setup-{update.Version}-{Arch}.exe");
        using (var http = Client(TimeSpan.FromMinutes(10)))
        using (var response = await http.GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, token))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            await using var source = await response.Content.ReadAsStreamAsync(token);
            await using var file = File.Create(path);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, token)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), token);
                done += read;
                if (total > 0)
                {
                    progress((int)(done * 100 / total));
                }
            }
        }

        Process.Start(new ProcessStartInfo(path, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /relaunch=1") { UseShellExecute = true });
    }

    private static HttpClient Client(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"TriagePlus/{ReportRunner.Version}");
        return http;
    }

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string Tag,
        [property: JsonPropertyName("html_url")] string Page,
        [property: JsonPropertyName("assets")] List<Asset> Assets);

    private sealed record Asset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string Url);
}
