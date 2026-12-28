using System.IO;

namespace Ssh.App;

/// <summary>
/// KiTTY's saved sessions (PLAN.md 4.3): PuTTY's with extra fields, from <c>HKCU\Software\9bis.com\KiTTY\Sessions</c>
/// or a portable copy's <c>Sessions</c> folder. Read only; passwords, commands and scripts are not imported.
/// </summary>
public static class KittyImport
{
    public const string SessionsKey = @"Software\9bis.com\KiTTY\Sessions";

    /// <summary>The <c>ProxySelection</c> of a session that uses no proxy from KiTTY's own list.</summary>
    private const string OwnProxy = "- Session defined proxy -";

    /// <summary>The HKCU key to read; tests replace it with <c>SSH_KITTY_SESSIONS</c>.</summary>
    public static string ConfiguredKey =>
        Environment.GetEnvironmentVariable("SSH_KITTY_SESSIONS") is { Length: > 0 } key ? key : SessionsKey;

    /// <summary>Reads the registry, or the portable copy in <paramref name="folder"/>.</summary>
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

    /// <summary>A portable copy has one file per session. Its folders are real folders or, as in the registry, a value.</summary>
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
                return; // a session's file may have any name, so this may be another program's file
            }

            // With browsedirectory=no all files are side by side, and only their Folder line says where they belong.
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

    /// <summary>File names are coded as registry names are. KiTTY can be told to end them in <c>.ktx</c>.</summary>
    private static string NameOf(string relativePath)
    {
        string file = Path.GetFileName(relativePath);
        return PuttyImport.DecodeName(file.EndsWith(".ktx", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file);
    }

    /// <summary>Reads <c>HostName\web%201\</c> lines, the value coded like a name; skips other lines.</summary>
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

    /// <summary>Reads PuTTY's values and KiTTY's folder, and notes what else the session would do.</summary>
    public static ImportCandidate Parse(string name, IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(values);
        bool Has(string value) => PuttyImport.Text(values, value).Trim().Length > 0;

        // A proxy chosen from KiTTY's own list replaces the session's.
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
