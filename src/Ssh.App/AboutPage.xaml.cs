using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>The About box: the app's name, who made it, the build and facts about the exe.</summary>
public partial class AboutPage : UserControl
{
    public AboutPage(string updateState)
    {
        InitializeComponent();
        AboutMadeBy.Text = "Gryzor / Skid Row";
        AboutVersion.Text = AppVersion.Current();
        AboutUpdate.Text = updateState;
        AboutBuilt.Text = AppVersion.BuildTime();
        AboutExe.Text = ExeFacts();
        AboutRuntime.Text = RuntimeFacts();
        AboutRunning.Text = RunningFacts();
    }

    public event Action? CloseRequested;

    /// <summary>Updates the line under the version as a check finishes (PLAN.md Updates).</summary>
    public void SetUpdateState(string updateState) => AboutUpdate.Text = updateState;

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
