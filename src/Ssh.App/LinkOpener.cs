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

    /// <summary>Opens off the UI thread, without waiting.</summary>
    public static bool Open(string uri)
    {
        if (!IsOpenable(uri))
        {
            return false;
        }

        _ = OpenAsync(uri);
        return true;
    }

    /// <summary>Opens off the UI thread; false when the shell refused, so the caller can say so (review F107).</summary>
    public static Task<bool> OpenAsync(string uri)
    {
        if (!IsOpenable(uri))
        {
            return Task.FromResult(false);
        }

        if (Seam is { Length: > 0 } path)
        {
            File.AppendAllText(path, uri + "\n");
            return Task.FromResult(true);
        }

        return Task.Run(() =>
        {
            try
            {
                // The parsed, escaped form, never the server's raw text (review F058).
                using Process? started = Process.Start(new ProcessStartInfo(new Uri(uri).AbsoluteUri) { UseShellExecute = true });
                return true;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // The caller shows the status line; the URI is not logged.
                return false;
            }
        });
    }
}
