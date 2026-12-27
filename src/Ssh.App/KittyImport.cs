using System.IO;

namespace Ssh.App;

/// <summary>
/// KiTTY's saved sessions (PLAN.md 4.3): PuTTY's, with fields of its own, from
/// <c>HKCU\Software\9bis.com\KiTTY\Sessions</c> or the <c>Sessions</c> folder of a portable copy. Only read: its
/// passwords are not taken, and none of its commands and scripts.
/// </summary>
public static class KittyImport
{
    public const string SessionsKey = @"Software\9bis.com\KiTTY\Sessions";

    /// <summary>What a session without a named proxy of KiTTY's own list has in <c>ProxySelection</c>.</summary>
    private const string OwnProxy = "- Session defined proxy -";

    /// <summary>The key under HKCU to read; <c>SSH_KITTY_SESSIONS</c> replaces it for tests.</summary>
    public static string ConfiguredKey =>
        Environment.GetEnvironmentVariable("SSH_KITTY_SESSIONS") is { Length: > 0 } key ? key : SessionsKey;

    /// <summary>The registry's sessions, or those of the portable copy in <paramref name="folder"/>.</summary>
    public static ImportResult Load(string? folder = null)
    {
        if (folder is not null)
        {
            return LoadFolder(folder);
        }

        List<ImportCandidate> candidates = [.. PuttyImport.ReadRegistry(ConfiguredKey).Select(stored => stored.ToCandidate(Parse))];
        return new ImportResult(
            candidates,
            candidates.Count == 0 ? ["no KiTTY sessions found · choose a portable copy's folder with Browse…"] : []);
    }

    /// <summary>A portable copy keeps each session in a file, and its folders are folders or, as in the registry, a value.</summary>
    private static ImportResult LoadFolder(string folder)
    {
        string sessions = Path.Combine(folder, "Sessions");
        if (!Directory.Exists(sessions) && Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)).Equals("Sessions", StringComparison.OrdinalIgnoreCase))
        {
            sessions = folder;
        }

        if (!Directory.Exists(sessions))
        {
            return new ImportResult([], [$"no KiTTY sessions in {folder}"]);
        }

        var candidates = new List<ImportCandidate>();
        bool skipped = SecureCrtImport.ReadFiles(sessions, "*", IsNotASession, file => RdpFileImport.TextOf(File.ReadAllBytes(file)), (relative, text, error) =>
        {
            string name = NameOf(relative);
            Dictionary<string, object?> values = ReadValues(text ?? string.Empty);
            if (error is null && values.Count == 0)
            {
                return; // any name will do for a session's file, so another program's file may lie there
            }

            // With browsedirectory=no all files lie side by side, and only the Folder line in each says where it belongs.
            if (Path.GetDirectoryName(relative) is { Length: > 0 } directory)
            {
                values["Folder"] = PuttyImport.DecodeName(directory);
            }

            candidates.Add(new PuttyImport.Stored(name, values, error).ToCandidate(Parse));
        });
        var notes = new List<string> { candidates.Count == 0 ? $"no KiTTY sessions in {folder}" : $"from {folder}" };
        if (skipped)
        {
            notes.Add("some KiTTY files could not be read · skipped");
        }

        return new ImportResult(candidates, notes);
    }

    private static bool IsNotASession(string relativePath) => NameOf(relativePath) == "Default Settings";

    /// <summary>The file's name, coded as in the registry; <c>.ktx</c> is the ending KiTTY can be told to give its files.</summary>
    private static string NameOf(string relativePath)
    {
        string file = Path.GetFileName(relativePath);
        return PuttyImport.DecodeName(file.EndsWith(".ktx", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file);
    }

    /// <summary><c>HostName\web%201\</c> lines, the value coded as a name is; any other line is skipped.</summary>
    private static Dictionary<string, object?> ReadValues(string text)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            int slash = line.IndexOf('\\', StringComparison.Ordinal);
            if (slash > 0 && slash < line.Length - 1 && line.EndsWith('\\'))
            {
                string key = line[..slash];
                values.TryAdd(key, PuttyImport.Kept(key, PuttyImport.DecodeName(line[(slash + 1)..^1])));
            }
        }

        return values;
    }

    /// <summary>One KiTTY session: PuTTY's values, KiTTY's folder, and a word for what else it would do.</summary>
    public static ImportCandidate Parse(string name, IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(values);
        bool Has(string value) => PuttyImport.Text(values, value).Trim().Length > 0;

        // One chosen from KiTTY's own list goes before the session's.
        string selected = PuttyImport.Text(values, "ProxySelection", OwnProxy).Trim();
        bool ownProxy = selected.Length == 0 || selected == OwnProxy;
        ImportCandidate candidate = PuttyImport.Parse(
            name,
            ownProxy ? values : new Dictionary<string, object?>(values, StringComparer.OrdinalIgnoreCase) { ["ProxyMethod"] = 0 },
            [
                ("stored password", Has("Password")),
                ("automatic command", Has("Autocommand")),
                ("command before closing", Has("AutocommandOut")),
                ("logon script", Has("ScriptfileContent") || Has("Scriptfile") || Has("ScriptFileName")),
                ("text sent when idle", Has("AntiIdle")),
                ("port knocking", Has("PortKnocking")),
            ]);
        var notes = new List<string>(candidate.Notes);
        if (!ownProxy && selected != "- No proxy -")
        {
            notes.Add($"proxy {selected} not imported");
        }

        string folder = PuttyImport.Text(values, "Folder").Trim();
        return candidate with
        {
            // Default is KiTTY's word for no folder.
            Session = candidate.Session with { Folder = folder == "Default" ? string.Empty : SecureCrtImport.FolderOf(folder, notes) },
            Notes = notes,
        };
    }
}
