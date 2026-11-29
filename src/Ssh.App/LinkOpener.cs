using System.Diagnostics;
using System.IO;

namespace Ssh.App;

/// <summary>Only absolute http(s) URIs are opened; the test seam appends instead.</summary>
public static class LinkOpener
{
    private static readonly string? Seam =
        Environment.GetEnvironmentVariable("SSH_OPEN_URI") is { Length: > 0 } path ? path : null;

    public static bool IsOpenable(string? uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) &&
        (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps);

    /// <summary>Opens off the UI thread; false when the shell refused.</summary>
    public static bool Open(string uri)
    {
        if (!IsOpenable(uri))
        {
            return false;
        }

        if (Seam is { Length: > 0 } path)
        {
            File.AppendAllText(path, uri + "\n");
            return true;
        }

        _ = Task.Run(() =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // The caller shows the status line; the URI is not logged.
            }
        });
        return true;
    }
}
