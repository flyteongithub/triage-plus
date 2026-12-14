using Velopack;
using Velopack.Sources;

namespace TriagePlus.App;

/// <summary>
/// Updates for installed copies (Setup.exe, via Velopack). The portable .exe never updates itself.
/// Releases come from GitHub: CI attaches the Velopack packages when a release is published.
/// </summary>
internal static class Updater
{
    private const string Repo = "https://github.com/flyteongithub/triage-plus";

    private static UpdateManager? manager;

    private static UpdateManager Manager => manager ??= new UpdateManager(new GithubSource(Repo, null, false));

    public static bool IsInstalled
    {
        get
        {
            try
            {
                return Manager.IsInstalled;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>The newer version on GitHub, or null when there's none, this copy is portable, or GitHub can't be reached.</summary>
    public static async Task<UpdateInfo?> CheckAsync()
    {
        try
        {
            return IsInstalled ? await Manager.CheckForUpdatesAsync() : null;
        }
        catch (Exception)
        {
            // Offline, rate-limited or a release still uploading: try again next launch.
            return null;
        }
    }

    public static async Task DownloadAndRestartAsync(UpdateInfo update, Action<int> progress)
    {
        await Manager.DownloadUpdatesAsync(update, progress);
        Manager.ApplyUpdatesAndRestart(update);
    }
}
