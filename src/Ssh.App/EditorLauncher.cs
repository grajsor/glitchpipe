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

    /// <summary>The type's own <c>edit</c> action.</summary>
    Edit,

    /// <summary>
    /// For a type Windows would run that has no <c>edit</c> action, a name without an extension and a page a browser
    /// would open.
    /// </summary>
    Notepad,
}

/// <summary>
/// Opens a server file in the editor from Settings, else in Windows' app for the type, else in Notepad (PLAN.md 5,
/// 7.1). A script, program or shortcut is never run (it gets its <c>edit</c> action or Notepad), and a web page is not
/// opened in a browser. With <c>SSH_OPEN_EDITOR</c> set, the call is only written to that file, for tests.
/// </summary>
public static class EditorLauncher
{
    /// <summary>
    /// For tests: one <c>&lt;editor&gt;\t&lt;path&gt;</c> line per call. With no editor set, the first word is
    /// <c>(default)</c>, <c>(edit)</c> or <c>(notepad)</c>.
    /// </summary>
    public const string SeamVariable = "SSH_OPEN_EDITOR";

    /// <summary>The error for a file type with no app.</summary>
    private const int NoAssociation = 1155;

    /// <summary>A failure goes to <paramref name="failed"/>, on the UI thread.</summary>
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

    /// <summary>The file is the viewer's one argument (PLAN.md 5, 7.1).</summary>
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
    /// Finds Settings' program. A bare name is looked for only where installed programs are (Windows' folders, the
    /// PATH, <c>App Paths</c>): Windows would first look in the current folder and the app's, which can be a download
    /// folder. A path, or a name not found, stays as typed.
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

    /// <summary>
    /// cmd.exe expands <c>%…%</c> even inside quotes, so a batch program never gets such a name. A lone <c>%</c> is
    /// allowed unless it can read as an argument (<c>%1</c>, <c>%~</c>).
    /// </summary>
    private static void RefuseForBatch(string program, string path)
    {
        if (IsBatch(program) && path.IndexOf('%', StringComparison.Ordinal) is int at and >= 0 &&
            (path.IndexOf('%', at + 1) >= 0 || (at + 1 < path.Length && (path[at + 1] == '~' || char.IsAsciiDigit(path[at + 1])))))
        {
            throw new InvalidOperationException("a file name with % is not passed to a batch file");
        }
    }

    /// <summary>Windows runs batch files through cmd.exe, which reads the command line again.</summary>
    internal static bool IsBatch(string program)
    {
        string extension = Path.GetExtension(program.Trim().Trim('"'));
        return extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The file is quoted: in a batch viewer, a <c>&amp;</c> in a server's file name would otherwise run a command.</summary>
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

    /// <summary>A type Windows runs is edited, never opened. A name without an extension opens in Notepad.</summary>
    public static EditorAction ActionFor(string path, Func<string, bool> runs, Func<string, bool> hasEditVerb)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(hasEditVerb);
        string extension = Path.GetExtension(path);
        if (extension.Length == 0 || extension.Any(char.IsWhiteSpace))
        {
            // To Windows this name has no extension (a space ends one), so it would first look for a program such as
            // README.cmd.
            return EditorAction.Notepad;
        }

        if (!runs(extension))
        {
            return EditorAction.Default;
        }

        return hasEditVerb(path) ? EditorAction.Edit : EditorAction.Notepad;
    }

    /// <summary>
    /// Scripts for an interpreter. Windows does not list them as dangerous, but with Git for Windows, python.org or a
    /// JRE, "open" runs them.
    /// </summary>
    private static readonly string[] InterpreterScripts =
    [
        ".sh", ".bash", ".zsh", ".ksh", ".csh", ".py", ".pyw", ".pyz", ".pyzw", ".pl", ".pm", ".rb", ".rbw",
        ".pyc", ".pyo", ".wlua", ".phar", ".a3x",
        ".php", ".jar", ".jnlp", ".ps1", ".psm1", ".psd1", ".tcl", ".lua", ".awk", ".r", ".ahk", ".au3", ".scpt",
    ];

    /// <summary>
    /// Types that connect, install or set something when opened, and that Windows does not list as dangerous: remote
    /// sessions, app packages, troubleshooters, themes, add-ins, and searches and queries that can lead to a server
    /// elsewhere.
    /// </summary>
    private static readonly string[] ActsWhenOpened =
    [
        ".rdp", ".ica", ".msrcincident", ".application", ".xbap", ".msix", ".msixbundle", ".appx", ".appxbundle", ".appinstaller",
        ".winget", ".vsix", ".wsb", ".diagcab", ".diagcfg", ".diagpkg", ".themepack", ".deskthemepack",
        ".search-ms", ".searchconnector-ms", ".osdx", ".pbk", ".vsto", ".xll", ".wll", ".iqy", ".oqy", ".dqy", ".rqy",
    ];

    /// <summary>
    /// True when opening this type runs, connects, installs or sets something: <c>PATHEXT</c>, Windows' dangerous types
    /// (programs, scripts, shortcuts, installers) and the two lists above.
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

    /// <summary>A browser shows these types but cannot edit them.</summary>
    private static readonly string[] Pages = [".html", ".htm", ".xhtml", ".shtml", ".mht", ".mhtml", ".svg", ".xml"];

    /// <summary>A browser can be the program for one of <see cref="Pages"/> even when it is not the default for the web.</summary>
    private static readonly string[] Browsers =
        ["msedge.exe", "chrome.exe", "firefox.exe", "iexplore.exe", "brave.exe", "opera.exe", "vivaldi.exe"];

    /// <summary>
    /// A web page, drawing or .xml that Windows opens in a browser. An editor somebody chose for the type stays. The
    /// <c>edit</c> action is not used: it can be a word processor's, which rewrites the page.
    /// </summary>
    private static bool OpensInBrowser(string path)
    {
        string extension = Path.GetExtension(path);
        return Pages.Contains(extension, StringComparer.OrdinalIgnoreCase) &&
            ProgramFor(extension) is { } program &&
            (string.Equals(program, ProgramFor("http"), StringComparison.OrdinalIgnoreCase) ||
                Browsers.Contains(Path.GetFileName(program), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The program for a type or link, or a Store app's id. Null when there is none.</summary>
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
                    // The edit action is listed but does not start: use Notepad, never "open".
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
            StartNotepad(path);
        }
    }

    private static void StartNotepad(string path)
    {
        // A full path, as a bare name is looked for in the current folder first. If there is only the Store's Notepad,
        // Windows finds it by name.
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
