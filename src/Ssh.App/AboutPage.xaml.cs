using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>The About box: the app's name, who made it, the build and facts about the exe.</summary>
public partial class AboutPage : UserControl
{
    public AboutPage()
    {
        InitializeComponent();
        AboutMadeBy.Text = "Gryzor / Skid Row";
        AboutVersion.Text = AppVersion.Current();
        AboutBuilt.Text = AppVersion.BuildTime();
        AboutExe.Text = ExeFacts();
        AboutRuntime.Text = RuntimeFacts();
        AboutRunning.Text = RunningFacts();
        _licences = Link("licences", "AboutLicences", "Acc", () => LicencesRequested?.Invoke());
        AboutParts.Inlines.Add(new Run("SSH.NET, Windows Terminal, BouncyCastle, .NET · "));
        AboutParts.Inlines.Add(_licences);
        string[] switches = [.. Switches.Where(name => Environment.GetEnvironmentVariable(name) is { Length: > 0 })];
        if (switches.Length > 0)
        {
            AboutSwitches.Text = $"{string.Join(", ", switches)} · set outside the app, meant for its tests";
            AboutSwitches.Visibility = Visibility.Visible;
            AboutSwitchesLabel.Visibility = Visibility.Visible;
        }

        _ = ShowFaultsAsync();
    }

    /// <summary>The row for the fault reports, if there are any; the folder may be slow, so the window does not wait for it.</summary>
    private async Task ShowFaultsAsync()
    {
        string[] reports = await Task.Run(CrashReport.Faults);
        if (reports.Length == 0)
        {
            return;
        }

        string count = reports.Length == 1 ? "1 fault report" : $"{reports.Length.ToString(CultureInfo.InvariantCulture)} fault reports";
        AboutFaults.Inlines.Add(new Run(count + " · "));
        AboutFaults.Inlines.Add(Link("Open Folder", "AboutFaultsFolder", "Acc", () => ExplorerOpener.SelectFile(reports[^1])));
        AboutFaults.Visibility = Visibility.Visible;
        AboutFaultsLabel.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Every variable that the app reads for its tests, those that say whom it trusts first. Not <c>SSH_AUTH_SOCK</c>, which
    /// is the user's own, nor <c>SSH_UPDATE_FAILED</c>, which the app sets itself.
    /// </summary>
    private static readonly string[] Switches =
    [
        "SSH_KNOWN_HOSTS", "SSH_RDP_KNOWN_HOSTS", "SSH_PUTTY_HOST_KEYS", "SSH_FOLDERS", "SSH_UPDATE_URL", "SSH_UPDATE_KEY",
        "SSH_UPDATE_VERSION", "SSH_KEY_TRACE", "SSH_SETTINGS", "SSH_SESSIONS", "SSH_CREDENTIAL_PREFIX", "SSH_KEY_DIR", "SSH_CONFIG",
        "SSH_BELL_TRACE", "SSH_CLIPBOARD_TRACE", "SSH_CRASH_DIR", "SSH_CREDENTIAL_TRACE", "SSH_DRAG_TRACE", "SSH_ECHO_TRACE",
        "SSH_EDIT_DIR", "SSH_FAVOURITES", "SSH_FILES_HOME", "SSH_HOVER_TRACE", "SSH_INSTANCE_NAME", "SSH_KITTY_SESSIONS",
        "SSH_LINK_REGISTRY", "SSH_LOGIN_PROMPT_SECONDS", "SSH_MAX_SHARED_SHELLS", "SSH_OPEN_EDITOR", "SSH_OPEN_FOLDER",
        "SSH_OPEN_URI", "SSH_PRESS_TRACE", "SSH_PUTTY_SESSIONS", "SSH_RDP_KEYS_SEAM", "SSH_RDP_RECONNECT_ATTEMPTS",
        "SSH_RDP_RESIZE", "SSH_RDP_TRACE", "SSH_READ_KIB", "SSH_RECENT", "SSH_RECENT_SESSIONS", "SSH_RECONNECT_GIVEUP",
        "SSH_RECONNECT_INTERVAL", "SSH_SECURECRT_CONFIG", "SSH_TEST_CRASH", "SSH_TRACE_BINDINGS", "SSH_UPDATE_DELAY_MS",
        "SSH_VIEW_DIR", "SSH_WAKE_BROADCAST", "SSH_WINDOW", "SSH_WINDOWS_THEME", "SSH_WINSCP_SESSIONS",
    ];

    private readonly Hyperlink _licences;

    public event Action? CloseRequested;

    public event Action? UpdateRequested;

    public event Action? LicencesRequested;

    /// <summary>The keyboard back on the link, after the licences.</summary>
    public void FocusLicences() => _ = _licences.Focus();

    /// <summary>The note after the version: plain state, the update link, or a warning.</summary>
    public void SetVersionNote(string text, VersionNoteKind kind, string? detail)
    {
        AboutVersionNote.Inlines.Clear();
        AutomationProperties.SetName(AboutVersionNote, text);
        string? tooltip = string.IsNullOrEmpty(detail) ? null : detail;
        AboutVersionNote.ToolTip = tooltip;
        AutomationProperties.SetHelpText(AboutVersionNote, detail ?? string.Empty);
        if (kind == VersionNoteKind.Link)
        {
            Hyperlink link = Link(text, "AboutUpdateLink", "Ok", () => UpdateRequested?.Invoke());
            link.ToolTip = tooltip;
            AutomationProperties.SetHelpText(link, detail ?? string.Empty);
            AboutVersionNote.Inlines.Add(link);
            return;
        }

        string colour = kind switch
        {
            VersionNoteKind.UpToDate => "Acc",
            VersionNoteKind.Warning => "Warn",
            _ => "Dim",
        };
        AboutVersionNote.Foreground = (Brush)FindResource(colour);
        if (text.Length > 0)
        {
            AboutVersionNote.Inlines.Add(new Run(text));
        }
    }

    private Hyperlink Link(string text, string id, string colour, Action clicked)
    {
        var link = new Hyperlink
        {
            Foreground = (Brush)FindResource(colour),
            TextDecorations = null,
            Focusable = true,
            Cursor = Cursors.Hand,
        };
        link.Inlines.Add(new Run(text));
        AutomationProperties.SetAutomationId(link, id);
        AutomationProperties.SetName(link, text);
        link.Click += (_, _) => clicked();
        link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
        link.MouseLeave += (_, _) => link.TextDecorations = null;
        link.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space)
            {
                e.Handled = true;
                clicked();
            }
        };
        return link;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private static string ExeFacts()
    {
        string? path = Environment.ProcessPath;
        if (path is null || !File.Exists(path))
        {
            return "GlitchPipe.exe";
        }

        long megabytes = new FileInfo(path).Length / (1024 * 1024);
        string bits = Environment.Is64BitProcess ? "64-bit" : "32-bit";
        return $"{Path.GetFileName(path)} · {megabytes.ToString(CultureInfo.InvariantCulture)} MB · {bits}";
    }

    private static string RuntimeFacts()
    {
        int build = Environment.OSVersion.Version.Build;
        string windows = build >= 22000 ? "Windows 11" : "Windows 10";
        return $"{RuntimeInformation.FrameworkDescription} · {windows} ({build.ToString(CultureInfo.InvariantCulture)})";
    }

    private static string RunningFacts()
    {
        using Process process = Process.GetCurrentProcess();
        TimeSpan elapsed = DateTime.Now - process.StartTime;
        long megabytes = process.WorkingSet64 / (1024 * 1024);
        string memory = $"{megabytes.ToString(CultureInfo.InvariantCulture)} MB of memory";
        if (elapsed.TotalHours >= 1)
        {
            int hours = (int)elapsed.TotalHours;
            return $"{hours.ToString(CultureInfo.InvariantCulture)} h {elapsed.Minutes.ToString(CultureInfo.InvariantCulture)} min · {memory}";
        }

        return $"{((int)elapsed.TotalMinutes).ToString(CultureInfo.InvariantCulture)} min · {memory}";
    }
}
