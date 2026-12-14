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
    }

    public event Action? CloseRequested;

    public event Action? UpdateRequested;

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
            var link = new Hyperlink
            {
                Foreground = (Brush)FindResource("Ok"),
                TextDecorations = null,
                Focusable = true,
                Cursor = Cursors.Hand,
                ToolTip = tooltip,
            };
            link.Inlines.Add(new Run(text));
            AutomationProperties.SetAutomationId(link, "AboutUpdateLink");
            AutomationProperties.SetName(link, text);
            AutomationProperties.SetHelpText(link, detail ?? string.Empty);
            link.Click += (_, _) => UpdateRequested?.Invoke();
            link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
            link.MouseLeave += (_, _) => link.TextDecorations = null;
            link.KeyDown += (_, e) =>
            {
                if (e.Key is Key.Enter or Key.Space)
                {
                    e.Handled = true;
                    UpdateRequested?.Invoke();
                }
            };
            AboutVersionNote.Inlines.Add(link);
            return;
        }

        string colour = kind switch
        {
            VersionNoteKind.UpToDate => "Acc",
            VersionNoteKind.Link => "Ok",
            VersionNoteKind.Warning => "Warn",
            _ => "Dim",
        };
        AboutVersionNote.Foreground = (Brush)FindResource(colour);
        if (text.Length > 0)
        {
            AboutVersionNote.Inlines.Add(new Run(text));
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private static string ExeFacts()
    {
        string? path = Environment.ProcessPath;
        if (path is null || !File.Exists(path))
        {
            return "Ssh.App.exe";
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
