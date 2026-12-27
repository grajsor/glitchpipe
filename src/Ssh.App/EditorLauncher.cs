using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>How a file is opened when Settings names no editor (PLAN.md 7.1).</summary>
public enum EditorAction
{
    /// <summary>Windows' app for the type; Notepad when it has none.</summary>
    Default,

    /// <summary>The type's own <c>edit</c> action: a type Windows would otherwise run.</summary>
    Edit,

    /// <summary>Notepad: a type Windows would run, with no <c>edit</c> action, a name without an extension, or a page that would open in a browser.</summary>
    Notepad,
}

/// <summary>
/// Starts the editor a server file opens in (PLAN.md 5, 7.1): the program from
/// Settings, else Windows' app for the type, and Notepad when Windows has none.
/// A type Windows would run (a script, a program, a shortcut) is never opened
/// that way: its <c>edit</c> action is used, or Notepad, and a web page is not
/// shown in a browser. With
/// <c>SSH_OPEN_EDITOR</c> set the call is written to that file instead and
/// nothing starts, so a test sees exactly what the app asked for.
/// </summary>
public static class EditorLauncher
{
    /// <summary>
    /// The test seam: <c>&lt;editor&gt;\t&lt;path&gt;</c> per call, one per line;
    /// without an editor the first word is <c>(default)</c>, <c>(edit)</c> or
    /// <c>(notepad)</c>.
    /// </summary>
    public const string SeamVariable = "SSH_OPEN_EDITOR";

    /// <summary>Windows' "no association" for a shell execute of a file.</summary>
    private const int NoAssociation = 1155;

    /// <summary>Opens <paramref name="path"/>; a failure is reported to this caller's <paramref name="failed"/> on the UI thread.</summary>
    public static void Open(string path, Action<string>? failed = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (Environment.GetEnvironmentVariable(SeamVariable) is { Length: > 0 } seam)
        {
            string editor = AppSettings.Current.Editor.Trim();
            string word = editor.Length > 0
                ? editor
                : ActionFor(path) switch
                {
                    EditorAction.Edit => "(edit)",
                    EditorAction.Notepad => "(notepad)",
                    _ => "(default)",
                };
            File.AppendAllText(seam, $"{word}\t{path}\n");
            return;
        }

        _ = Task.Run(() => Start(path, failed));
    }

    /// <summary>Opens <paramref name="path"/> in the viewer program, as its one argument (PLAN.md 5, 7.1).</summary>
    public static void OpenViewer(string program, string path, Action<string>? failed = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(program);
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (Environment.GetEnvironmentVariable(SeamVariable) is { Length: > 0 } seam)
        {
            File.AppendAllText(seam, $"{program}\t{path}\n");
            return;
        }

        _ = Task.Run(() => StartViewer(program, path, failed));
    }

    /// <summary>
    /// The program that Settings names. A bare name is looked for where installed programs are: Windows' folders, the
    /// PATH and Windows' own list of programs (<c>App Paths</c>). Windows itself would look in the current folder and in
    /// the app's first, and those can be a download folder. As typed when it is in none of them.
    /// </summary>
    internal static string Find(string program) =>
        program.Length == 0 || program.IndexOfAny(['\\', '/', ':', '"']) >= 0 ? program
        : LocalShell.Resolve(program, extensions: [".com", ".exe", ".bat", ".cmd"]) ?? Listed(program) ?? program;

    private static string? Listed(string program)
    {
        string key = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{(Path.HasExtension(program) ? program : program + ".exe")}";
        try
        {
            foreach (RegistryKey root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using RegistryKey? found = root.OpenSubKey(key);
                if (found?.GetValue(null) is string path && path.Trim().Trim('"') is var file && Path.IsPathFullyQualified(file) && File.Exists(file))
                {
                    return file;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Then Windows finds it, or says that it does not.
        }

        return null;
    }

    /// <summary>cmd.exe expands <c>%…%</c> even inside quotes: a batch program never gets such a name. A lone <c>%</c> stays as it is, unless the batch file itself could take it for an argument (<c>%1</c>, <c>%~</c>).</summary>
    private static void RefuseForBatch(string program, string path)
    {
        if (IsBatch(program) && path.IndexOf('%', StringComparison.Ordinal) is int at and >= 0 &&
            (path.IndexOf('%', at + 1) >= 0 || (at + 1 < path.Length && (path[at + 1] == '~' || char.IsAsciiDigit(path[at + 1])))))
        {
            throw new InvalidOperationException("a file name with % is not passed to a batch file");
        }
    }

    /// <summary>Whether Windows runs this program through cmd.exe, which reads its command line again.</summary>
    internal static bool IsBatch(string program)
    {
        string extension = Path.GetExtension(program.Trim().Trim('"'));
        return extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The viewer with the file as its one argument, quoted as the editor's is: a batch
    /// viewer runs through cmd.exe, where a server's `&amp;` in a bare name was a command (review F013).
    /// </summary>
    internal static ProcessStartInfo ViewerStart(string program, string path)
    {
        RefuseForBatch(program, path);
        return new ProcessStartInfo(program, $"\"{path}\"") { UseShellExecute = false };
    }

    private static void StartViewer(string program, string path, Action<string>? failed)
    {
        string? failure = null;
        try
        {
            using Process? started = Process.Start(ViewerStart(Find(program), path));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException or System.ComponentModel.Win32Exception)
        {
            failure = $"the viewer did not start: {ex.Message}";
        }

        if (failure is not null && failed is not null && Application.Current is { } app)
        {
            app.Dispatcher.BeginInvoke(() => failed(failure));
        }
    }

    /// <summary>How <paramref name="path"/> opens with no editor set, on this PC.</summary>
    public static EditorAction ActionFor(string path) =>
        OpensInBrowser(path) ? EditorAction.Notepad : ActionFor(path, Runs, HasEditVerb);

    /// <summary>
    /// The rule itself: a type Windows runs is edited, never opened; a name
    /// without an extension opens in Notepad; every other type opens as
    /// Windows has it.
    /// </summary>
    public static EditorAction ActionFor(string path, Func<string, bool> runs, Func<string, bool> hasEditVerb)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(hasEditVerb);
        string extension = Path.GetExtension(path);
        if (extension.Length == 0 || extension.Any(char.IsWhiteSpace))
        {
            // Windows sees no extension here, a space ends one for it, and
            // would look for a program of that name (README.cmd) first.
            return EditorAction.Notepad;
        }

        if (!runs(extension))
        {
            return EditorAction.Default;
        }

        return hasEditVerb(path) ? EditorAction.Edit : EditorAction.Notepad;
    }

    /// <summary>
    /// Scripts for an interpreter: Windows does not list them as dangerous, but
    /// Git for Windows, python.org or a JRE make "open" run them (review F006).
    /// </summary>
    private static readonly string[] InterpreterScripts =
    [
        ".sh", ".bash", ".zsh", ".ksh", ".csh", ".py", ".pyw", ".pyz", ".pyzw", ".pl", ".pm", ".rb", ".rbw",
        ".pyc", ".pyo", ".wlua", ".phar", ".a3x",
        ".php", ".jar", ".jnlp", ".ps1", ".psm1", ".psd1", ".tcl", ".lua", ".awk", ".r", ".ahk", ".au3", ".scpt",
    ];

    /// <summary>
    /// Types that connect, install or set something when they are opened, and that
    /// Windows does not list as dangerous either: remote sessions, app packages,
    /// troubleshooters, themes, add-ins, and searches and queries that can lead to a server elsewhere.
    /// </summary>
    private static readonly string[] ActsWhenOpened =
    [
        ".rdp", ".ica", ".msrcincident", ".application", ".xbap", ".msix", ".msixbundle", ".appx", ".appxbundle", ".appinstaller",
        ".winget", ".vsix", ".wsb", ".diagcab", ".diagcfg", ".diagpkg", ".themepack", ".deskthemepack",
        ".search-ms", ".searchconnector-ms", ".osdx", ".pbk", ".vsto", ".xll", ".wll", ".iqy", ".oqy", ".dqy", ".rqy",
    ];

    /// <summary>
    /// Whether opening a file of this type runs it: a type in <c>PATHEXT</c>,
    /// one Windows itself lists as dangerous to open (programs, scripts,
    /// shortcuts, installers), a script for an interpreter, or one that
    /// connects, installs or sets something.
    /// </summary>
    public static bool Runs(string extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        string[] pathExt = (Environment.GetEnvironmentVariable("PATHEXT") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return pathExt.Contains(extension, StringComparer.OrdinalIgnoreCase) ||
            InterpreterScripts.Contains(extension, StringComparer.OrdinalIgnoreCase) ||
            ActsWhenOpened.Contains(extension, StringComparer.OrdinalIgnoreCase) ||
            AssocIsDangerous(extension);
    }

    /// <summary>Types a browser shows, and nobody can edit there.</summary>
    private static readonly string[] Pages = [".html", ".htm", ".xhtml", ".shtml", ".mht", ".mhtml", ".svg", ".xml"];

    /// <summary>What can have one of <see cref="Pages"/> though another program is the default for the web.</summary>
    private static readonly string[] Browsers =
        ["msedge.exe", "chrome.exe", "firefox.exe", "iexplore.exe", "brave.exe", "opera.exe", "vivaldi.exe"];

    /// <summary>
    /// A web page, drawing or .xml that Windows opens in a browser; an editor somebody chose for the type stays. Its <c>edit</c>
    /// action is not asked for: that can be a word processor's, which writes the page anew in its own way.
    /// </summary>
    private static bool OpensInBrowser(string path)
    {
        string extension = Path.GetExtension(path);
        return Pages.Contains(extension, StringComparer.OrdinalIgnoreCase) &&
            ProgramFor(extension) is { } program &&
            (string.Equals(program, ProgramFor("http"), StringComparison.OrdinalIgnoreCase) ||
                Browsers.Contains(Path.GetFileName(program), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The program Windows opens a type or a link with, or for an app of the Store its id; null when there is none.</summary>
    private static string? ProgramFor(string association)
    {
        foreach (int what in new[] { AssociatedProgram, AssociatedApp })
        {
            char[] found = new char[1024];
            int length = found.Length;
            if (AssocQueryStringW(0, what, association, null, found, ref length) == 0 && length > 1)
            {
                return new string(found, 0, length - 1);
            }
        }

        return null;
    }

    private static bool HasEditVerb(string path)
    {
        try
        {
            return new ProcessStartInfo(path).Verbs.Contains("edit", StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Starts it off the UI thread; a failure is reported back on the UI thread.</summary>
    private static void Start(string path, Action<string>? failed)
    {
        string editor = Find(AppSettings.Current.Editor.Trim());
        string? failure = null;
        try
        {
            if (editor.Length > 0)
            {
                RefuseForBatch(editor, path);
                using Process? started = Process.Start(new ProcessStartInfo(editor, $"\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                StartDefault(path);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            failure = ex.Message;
        }

        if (failure is not null && failed is not null && Application.Current is { } app)
        {
            app.Dispatcher.BeginInvoke(() => failed(failure));
        }
    }

    private static void StartDefault(string path)
    {
        switch (ActionFor(path))
        {
            case EditorAction.Edit:
                try
                {
                    using Process? started = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "edit" });
                }
                catch (Win32Exception)
                {
                    // The edit action is listed but does not start: Notepad, never "open".
                    StartNotepad(path);
                }

                return;
            case EditorAction.Notepad:
                StartNotepad(path);
                return;
        }

        try
        {
            using Process? started = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == NoAssociation)
        {
            // Windows says it has no app for the type: Notepad opens anything.
            StartNotepad(path);
        }
    }

    private static void StartNotepad(string path)
    {
        // By full path: a bare name is looked for in the current folder first.
        // Where only the Store's Notepad is installed, Windows finds it by name.
        string notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        using Process? started = Process.Start(new ProcessStartInfo(File.Exists(notepad) ? notepad : "notepad.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssocIsDangerous(string association);

    /// <summary>ASSOCSTR_EXECUTABLE and ASSOCSTR_APPID.</summary>
    private const int AssociatedProgram = 2;
    private const int AssociatedApp = 21;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, int what, string association, string? verb, [Out] char[] found, ref int length);
}
