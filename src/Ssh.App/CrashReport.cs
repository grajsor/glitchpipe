using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Ssh.App;

/// <summary>A crash report with the exception only: no session, environment or window data.</summary>
public static class CrashReport
{
    public static string DirectoryPath
    {
        get
        {
            string? overridden = Environment.GetEnvironmentVariable("SSH_CRASH_DIR");
            return string.IsNullOrWhiteSpace(overridden)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ssh")
                : overridden;
        }
    }

    public static string Write(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Directory.CreateDirectory(DirectoryPath);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string path = Path.Combine(DirectoryPath, $"crash-{stamp}.txt");
        for (int copy = 2; File.Exists(path); copy++)
        {
            path = Path.Combine(DirectoryPath, $"crash-{stamp}-{copy}.txt");
        }

        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
        string text =
            $"version: {version}\n" +
            $"os: {RuntimeInformation.OSDescription}\n" +
            $"utc: {DateTime.UtcNow:O}\n" +
            $"exception: {Describe(exception)}\n";
        SafeFile.WriteAllText(path, text);
        return path;
    }

    public static string? Newest()
    {
        try
        {
            return Directory.Exists(DirectoryPath)
                ? Directory.EnumerateFiles(DirectoryPath, "crash-*.txt")
                    .OrderByDescending(path => path, StringComparer.Ordinal)
                    .FirstOrDefault()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Describe(Exception exception)
    {
        var text = new System.Text.StringBuilder();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            _ = text.Append(current.GetType().FullName).Append(": ").AppendLine(current.Message);
            _ = text.AppendLine(current.StackTrace);
            if (current.InnerException is not null)
            {
                _ = text.AppendLine("--- inner ---");
            }
        }

        return text.ToString();
    }
}
