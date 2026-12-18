using System.IO;
using System.Text.RegularExpressions;

namespace Ssh.Tests;

/// <summary>
/// Removes what earlier runs left on this PC: a killed run skips its own
/// cleanup, and every <c>dotnet build</c> or <c>dotnet test</c> leaves one
/// empty folder in the temp folder (the SDK's, seen with 11.0.101). Only what
/// nothing has written to for a day goes, so a run in progress keeps its files.
/// </summary>
internal static partial class Leftovers
{
    private static readonly TimeSpan Age = TimeSpan.FromDays(1);

    /// <summary>Folders the tests share: each entry in them is one test's or one run's.</summary>
    private static readonly string[] Shared = ["ssh-acceptance", "ssh-live-tests", "ssh-knownhosts-tests", "ssh-local-files"];

    /// <summary>Never fails a run: what cannot go now is tried again by the next one.</summary>
    public static void Sweep()
    {
        DateTime before = DateTime.UtcNow - Age;
        var temp = new DirectoryInfo(Path.GetTempPath());
        Try(() =>
        {
            foreach (FileSystemInfo entry in temp.EnumerateFileSystemInfos().Where(entry => entry.LastWriteTimeUtc < before))
            {
                if (entry.Name is "ssh-bench" or "ssh-winrdp" || Ours().IsMatch(entry.Name))
                {
                    Delete(entry, recursive: true);
                }
                else if (entry is DirectoryInfo && SdkFolder().IsMatch(entry.Name))
                {
                    // Any program may use such a name: only an empty folder goes.
                    Delete(entry, recursive: false);
                }
            }
        });

        foreach (string name in Shared)
        {
            Try(() =>
            {
                foreach (FileSystemInfo entry in new DirectoryInfo(Path.Combine(temp.FullName, name)).EnumerateFileSystemInfos()
                    .Where(entry => entry.LastWriteTimeUtc < before))
                {
                    Delete(entry, recursive: true);
                }
            });
        }

        AppDriver.DeleteCredentials("ssh-test-", before);
    }

    private static void Delete(FileSystemInfo entry, bool recursive) => Try(() =>
    {
        if (entry is DirectoryInfo directory)
        {
            directory.Delete(recursive);
        }
        else
        {
            entry.Delete();
        }
    });

    private static void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use, not empty or already gone.
        }
    }

    /// <summary>ssh-settings-&lt;guid&gt;.json, ssh-layout-&lt;guid&gt;, ssh-local-&lt;random&gt;: the names the tests make.</summary>
    [GeneratedRegex(@"^(ssh|shh|fkshh)-[a-z-]+-([0-9a-f]{32}(\.[a-z.]+)?|[a-z0-9]{8}\.[a-z0-9]{3})$", RegexOptions.CultureInvariant)]
    private static partial Regex Ours();

    [GeneratedRegex(@"^[a-z0-9]{8}\.[a-z0-9]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex SdkFolder();
}
