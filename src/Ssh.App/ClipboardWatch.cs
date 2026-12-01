using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Ssh.App;

/// <summary>
/// <c>SSH_CLIPBOARD_TRACE=&lt;file&gt;</c>: one line for every clipboard change
/// the main window is told about, with the sequence number, the owner window's
/// process and class, and the text's length. The text itself is never written.
/// The app's own writes already appear as <c>length= why=</c> lines
/// (<see cref="SessionView"/>'s TraceClipboardWrite), so together the two say
/// who changed the clipboard and when — the missing evidence when a copy
/// test's clipboard comes back empty (2026-12-01).
/// </summary>
internal static class ClipboardWatch
{
    private const int WmClipboardUpdate = 0x031D;
    private const int ReadAttempts = 5;
    private const int ReadRetryMilliseconds = 10;

    private static string? _path;
    private static HwndSource? _source;
    private static bool _started;

    /// <summary>
    /// Listens on <paramref name="window"/>'s handle. Does nothing without
    /// <c>SSH_CLIPBOARD_TRACE</c>, so an ordinary app registers no listener.
    /// </summary>
    public static void Start(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (_started || Environment.GetEnvironmentVariable("SSH_CLIPBOARD_TRACE") is not { Length: > 0 } path)
        {
            return;
        }

        _path = path;
        _started = true;
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            Attach(handle);
        }
        else
        {
            // The constructor has no handle yet: the source makes one on Show.
            window.SourceInitialized += (_, _) => Attach(new WindowInteropHelper(window).Handle);
        }
    }

    private static void Attach(IntPtr handle)
    {
        if (handle == IntPtr.Zero || _source is not null)
        {
            return;
        }

        if (!AddClipboardFormatListener(handle))
        {
            return;
        }

        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(Hook);
    }

    private static IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // The listener was registered against the main window, so every
        // delivery is that window's: the sequence number and owner say whose
        // write caused it.
        if (msg == WmClipboardUpdate)
        {
            Record();
        }

        return IntPtr.Zero;
    }

    private static void Record()
    {
        if (_path is null)
        {
            return;
        }

        IntPtr owner = GetClipboardOwner();
        int ownerPid = 0;
        string ownerClass = string.Empty;
        if (owner != IntPtr.Zero)
        {
            _ = GetWindowThreadProcessId(owner, out uint processId);
            ownerPid = unchecked((int)processId);
            var name = new char[256];
            int length = GetClassName(owner, name, name.Length);
            if (length > 0)
            {
                ownerClass = new string(name, 0, length);
            }
        }

        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.UtcNow:O} clipboard-change seq={GetClipboardSequenceNumber()} owner-pid={ownerPid} owner-class={ownerClass} text-length={ClipboardTextLength()}");
        try
        {
            File.AppendAllText(_path, line + "\n");
        }
        catch (IOException)
        {
            // A trace that cannot be written must not break the app.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Only the length: the trace never holds the text. Another process can
    /// hold the clipboard for a moment, so a locked read is retried briefly
    /// and then reported as no text (-1).
    /// </summary>
    private static int ClipboardTextLength()
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return Clipboard.ContainsText() ? Clipboard.GetText().Length : -1;
            }
            catch (ExternalException) when (attempt < ReadAttempts)
            {
                Thread.Sleep(ReadRetryMilliseconds);
            }
            catch (ExternalException)
            {
                return -1;
            }
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, char[] name, int maxCount);
}
