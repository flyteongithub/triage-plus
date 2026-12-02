using System.Diagnostics;
using System.Text;

namespace TriagePlus.App.Windows;

internal sealed record ToolResult(int ExitCode, string Output, bool TimedOut)
{
    public bool Ok => !TimedOut && ExitCode == 0;
}

/// <summary>Runs Windows' own command-line tools and captures what they print.</summary>
internal static class Tool
{
    private static readonly Lazy<Encoding> Oem = new(() =>
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(Native.OemCodePage());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.UTF8;
        }
    });

    public static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    public static async Task<ToolResult> RunAsync(
        string file,
        string arguments,
        TimeSpan timeout,
        CancellationToken ct,
        Encoding? encoding = null)
    {
        var path = Path.IsPathRooted(file) ? file : System32(file);
        if (!File.Exists(path))
        {
            return new ToolResult(-1, $"{Path.GetFileName(path)} isn't on this PC.", false);
        }

        var info = new ProcessStartInfo(path, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = encoding ?? Oem.Value,
            StandardErrorEncoding = encoding ?? Oem.Value,
            WorkingDirectory = Environment.SystemDirectory,
        };

        using var process = new Process { StartInfo = info };
        process.Start();
        process.StandardInput.Close();

        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }

            ct.ThrowIfCancellationRequested();
        }

        var output = (await stdout) + (await stderr);
        return new ToolResult(timedOut ? -1 : process.ExitCode, Clean(output), timedOut);
    }

    /// <summary>sfc and a few others write UTF-16 even when redirected; strip the stray NULs and progress lines.</summary>
    public static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var line in text.Replace("\0", string.Empty).Replace("\r\n", "\n").Split('\n'))
        {
            // Progress bars rewrite the same line with \r; keep only the final state.
            var last = line.Split('\r').LastOrDefault(l => l.Trim().Length > 0) ?? string.Empty;
            sb.AppendLine(last.TrimEnd());
        }

        return sb.ToString().Trim();
    }
}
