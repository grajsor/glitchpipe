using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Ssh.App;

/// <summary>
/// An <c>ssh://</c> link that Windows handed to the app (PLAN.md 3.17). Any web page can offer one, so it holds a user, a
/// host and a port and nothing else: <see cref="Refusal"/> says why it is not opened, null when it may be asked about.
/// </summary>
public sealed partial record SshLink(string User, string Host, int Port, string? Refusal = null)
{
    /// <summary>The app's switch in front of a link. Everything behind it is the link's, whatever it looks like.</summary>
    public const string Switch = "--link";

    private const string Password = "the link holds a password · not opened";
    private const string More = "the link holds more than user, host and port · not opened";

    // Plain ASCII, so that no letter of another alphabet passes for a Latin one, and nothing is decoded: a % is refused.
    // Neither user nor host begins with a -, as ssh has it.
    [GeneratedRegex(
        @"\A(?:(?<user>[A-Za-z0-9_][A-Za-z0-9._+-]{0,63})@)?(?<host>[A-Za-z0-9][A-Za-z0-9._-]{0,252}|\[[0-9A-Fa-f:.]{2,45}\])(?::(?<port>[0-9]{1,5}))?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Place();

    /// <summary>The words behind <see cref="Switch"/>. A quote in a link makes several of it, and those are no link.</summary>
    public static SshLink Parse(IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        const string scheme = "ssh://";
        if (words.Count != 1 || !words[0].StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return Refused(More);
        }

        string rest = words[0][scheme.Length..];
        int end = rest.AsSpan().IndexOfAny('/', '?', '#');
        string place = end < 0 ? rest : rest[..end];
        int at = place.LastIndexOf('@');
        if (at >= 0 && place.AsSpan(0, at).Contains(':'))
        {
            return Refused(Password);
        }

        // A lone / behind the host says nothing: some programs put it there.
        if ((end >= 0 && rest[end..] != "/") || Place().Match(place) is not { Success: true } match)
        {
            return Refused(More);
        }

        string host = match.Groups["host"].Value.Trim('[', ']');
        int port = 22;
        if ((match.Groups["host"].Value.StartsWith('[') &&
                !(IPAddress.TryParse(host, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetworkV6)) ||
            (match.Groups["port"] is { Success: true } typed &&
                (port = int.Parse(typed.Value, NumberStyles.None, CultureInfo.InvariantCulture)) is < 1 or > 65535))
        {
            return Refused(More);
        }

        return new SshLink(match.Groups["user"].Value, host, port);
    }

    private static SshLink Refused(string why) => new(string.Empty, string.Empty, 0, why);

    /// <summary>The one saved session with exactly this user, host and port; null with none, or with several.</summary>
    internal SavedSession? SessionIn(IReadOnlyList<SavedSession> sessions)
    {
        SavedSession[] same =
        [
            .. sessions.Where(session =>
                session.Protocol == SessionProtocol.Ssh &&
                session.Port == Port &&
                string.Equals(session.User, User, StringComparison.Ordinal) &&
                string.Equals(session.Host, Host, StringComparison.OrdinalIgnoreCase)).Take(2),
        ];
        return same.Length == 1 ? same[0] : null;
    }

    /// <summary>What is asked before anything is looked up or connected.</summary>
    internal string Question(SavedSession? session)
    {
        string host = Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]" : Host;
        string where = (User.Length > 0 ? $"{User}@{host}" : host) +
            (Port == 22 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $", port {Port}"));
        return session is null ? $"a link wants to connect to {where}" : $"a link wants to open {session.Name} ({where})";
    }
}

/// <summary>
/// The app as one that opens <c>ssh://</c> links (PLAN.md 3.17): three places under HKCU, which are also all that is
/// remembered about it. Written and removed only from Settings. Windows lets the user alone choose the app for links, so
/// this only offers it.
/// </summary>
internal static partial class LinkRegistration
{
    private const string ProgId = "GlitchPipe.ssh";
    private const string AppName = "GlitchPipe";
    private const string AppKey = @"Software\GlitchPipe";
    private const string CapabilitiesKey = AppKey + @"\Capabilities";
    private const string ClassKey = @"Software\Classes\" + ProgId;
    private const string AppsKey = @"Software\RegisteredApplications";

    /// <summary>
    /// A key under HKCU that stands for HKCU itself, for tests and trials: the three places are then under it, and
    /// Windows is neither asked nor told anything.
    /// </summary>
    private static string? Seam => Environment.GetEnvironmentVariable("SSH_LINK_REGISTRY") is { Length: > 0 } root ? root : null;

    private static string Under(string key) => Seam is { } root ? $@"{root}\{key}" : key;

    private static string ThisExe => Environment.ProcessPath ?? string.Empty;

    /// <summary>The exe that is offered for the links, this one or another copy; null when none is.</summary>
    public static string? Exe()
    {
        try
        {
            using RegistryKey? apps = Registry.CurrentUser.OpenSubKey(Under(AppsKey), writable: false);
            using RegistryKey? command = Registry.CurrentUser.OpenSubKey(Under(ClassKey + @"\shell\open\command"), writable: false);
            return apps?.GetValue(AppName) is string && command?.GetValue(null) is string line && line.Split('"') is [_, { Length: > 0 } exe, ..]
                ? exe
                : null;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            return null;
        }
    }

    public static bool IsThisExe(string? exe) => string.Equals(exe, ThisExe, StringComparison.OrdinalIgnoreCase);

    /// <summary>The user has chosen the app for these links in Windows.</summary>
    public static bool IsChosen()
    {
        if (Seam is not null)
        {
            using RegistryKey? choice = Registry.CurrentUser.OpenSubKey(
                Under(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\ssh\UserChoice"), writable: false);
            return choice?.GetValue("ProgId") is ProgId;
        }

        const uint isProtocol = 0x1000; // ASSOCF_IS_PROTOCOL
        const int progId = 20; // ASSOCSTR_PROGID
        char[] name = new char[260];
        uint length = (uint)name.Length;
        return AssocQueryStringW(isProtocol, progId, "ssh", null, name, ref length) == 0 &&
            new string(name).TrimEnd('\0') == ProgId;
    }

    /// <summary>Offers this exe for the links, in the place of another copy; what went wrong, or null.</summary>
    public static string? Add()
    {
        string exe = ThisExe;
        if (exe.Contains('%', StringComparison.Ordinal))
        {
            return "a folder with a % in its name cannot be used for links · move the app"; // Windows would put parts of the link there
        }

        try
        {
            // First, as Delete begins with it too: when this place is refused, nothing has been written yet.
            using (RegistryKey apps = Registry.CurrentUser.CreateSubKey(Under(AppsKey)))
            {
                apps.SetValue(AppName, Under(CapabilitiesKey));
            }

            using (RegistryKey type = Registry.CurrentUser.CreateSubKey(Under(ClassKey)))
            {
                type.SetValue(null, "ssh:// link");
                type.SetValue("URL Protocol", string.Empty);
                using RegistryKey icon = type.CreateSubKey("DefaultIcon");
                icon.SetValue(null, $"\"{exe}\",0");
                using RegistryKey command = type.CreateSubKey(@"shell\open\command");
                command.SetValue(null, $"\"{exe}\" {SshLink.Switch} \"%1\"");
            }

            using (RegistryKey capabilities = Registry.CurrentUser.CreateSubKey(Under(CapabilitiesKey)))
            {
                capabilities.SetValue("ApplicationName", AppName);
                capabilities.SetValue("ApplicationDescription", "SSH and remote desktop client");
                using RegistryKey links = capabilities.CreateSubKey("UrlAssociations");
                links.SetValue("ssh", ProgId);
            }

            TellWindows();
            return null;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            try
            {
                Delete(); // never half of it
            }
            catch (Exception again) when (IsRefusal(again))
            {
                // The first refusal is told.
            }

            return $"ssh:// links could not be set: {ex.Message}";
        }
    }

    /// <summary>Takes away what <see cref="Add"/> wrote, unless another copy has the links by now; what went wrong, or null.</summary>
    public static string? Remove()
    {
        if (!IsThisExe(Exe()))
        {
            return null;
        }

        try
        {
            Delete();
            TellWindows();
            return null;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            return $"ssh:// links could not be taken back: {ex.Message}";
        }
    }

    private static void Delete()
    {
        using (RegistryKey? apps = Registry.CurrentUser.OpenSubKey(Under(AppsKey), writable: true))
        {
            apps?.DeleteValue(AppName, throwOnMissingValue: false);
        }

        Registry.CurrentUser.DeleteSubKeyTree(Under(CapabilitiesKey), throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(Under(ClassKey), throwOnMissingSubKey: false);

        // The key around the second place came with it; it goes when nothing else is in it.
        bool empty;
        using (RegistryKey? app = Registry.CurrentUser.OpenSubKey(Under(AppKey), writable: false))
        {
            empty = app is { SubKeyCount: 0, ValueCount: 0 };
        }

        if (empty)
        {
            Registry.CurrentUser.DeleteSubKey(Under(AppKey), throwOnMissingSubKey: false);
        }
    }

    /// <summary>What is said when <see cref="OpenWindowsPageAsync"/> could not open the page.</summary>
    public const string NoWindowsPage = "Windows' page did not open · Windows Settings, Apps, Default apps";

    /// <summary>Windows' page where the user chooses the app for these links; false when it did not open.</summary>
    public static Task<bool> OpenWindowsPageAsync() => Seam is not null
        ? Task.FromResult(true)
        : Task.Run(() =>
        {
            try
            {
                using Process? started = Process.Start(
                    new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=" + AppName) { UseShellExecute = true });
                return true;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return false;
            }
        });

    private static bool IsRefusal(Exception ex) =>
        ex is UnauthorizedAccessException or SecurityException or IOException or InvalidOperationException;

    private static void TellWindows()
    {
        if (Seam is null)
        {
            SHChangeNotify(0x08000000, 0, 0, 0); // SHCNE_ASSOCCHANGED
        }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(uint flags, int what, string about, string? extra, [Out] char[] found, ref uint length);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int change, uint flags, nint first, nint second);
}
