using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Interop;

namespace Ssh.App;

// The traces the tests and a fault hunt switch on (TOOLING.md, diagnostics).
public partial class SessionView
{
    private static void TraceClipboardWrite(int length, string why)
    {
        if (Environment.GetEnvironmentVariable("SSH_CLIPBOARD_TRACE") is not { Length: > 0 } path)
        {
            return;
        }

        try
        {
            File.AppendAllText(path, $"{DateTime.UtcNow:O} length={length} why={why}\n");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static readonly string? PressTracePath =
        Environment.GetEnvironmentVariable("SSH_PRESS_TRACE") is { Length: > 0 } path ? path : null;

    /// <summary>
    /// One line for every mouse message the terminal filter sees when
    /// <c>SSH_PRESS_TRACE</c> is set: the window class and parent chain that
    /// produced it, message times, extra info, and whether our own PostPick
    /// claimed it. It names the producer of a late press (2026-11-28).
    /// </summary>
    private static void TracePress(MSG msg, bool picked)
    {
        if (PressTracePath is null)
        {
            return;
        }

        var chain = new System.Text.StringBuilder();
        for (IntPtr hwnd = msg.hwnd; hwnd != IntPtr.Zero; hwnd = GetParent(hwnd))
        {
            if (chain.Length > 0)
            {
                chain.Append(" <- ");
            }

            chain.Append(CultureInfo.InvariantCulture, $"0x{hwnd:X} '{ClassName(hwnd)}'");
        }

        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} win={GetTickCount()} time={msg.time} msg=0x{msg.message:X4} w={(long)msg.wParam} l={(long)msg.lParam} extra=0x{(long)GetMessageExtraInfo():X} picked={picked} pid={Environment.ProcessId} chain={chain}");
        try
        {
            File.AppendAllText(PressTracePath, line + "\n");
        }
        catch (IOException)
        {
            // A trace that cannot be written must not break the terminal.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static readonly string? HoverTracePath =
        Environment.GetEnvironmentVariable("SSH_HOVER_TRACE") is { Length: > 0 } path ? path : null;

    /// <summary>One line for each WM_SETCURSOR decision, so a posted-message test can read it.</summary>
    private static void TraceHover(string line)
    {
        if (HoverTracePath is null)
        {
            return;
        }

        try
        {
            File.AppendAllText(HoverTracePath, line + "\n");
        }
        catch (IOException)
        {
            // A trace that cannot be written must not break the terminal.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static readonly string? KeyTracePath =
        Environment.GetEnvironmentVariable("SSH_KEY_TRACE") is { Length: > 0 } keyTrace ? keyTrace : null;

    /// <summary>
    /// One line for each key or char message the terminal filter sees, with the
    /// app's decision and the control's scroll position before and after it.
    /// Text is never logged; a char is a code point only when it is a control
    /// character.
    /// </summary>
    private static void TraceTerminalKey(string source, MSG msg, string decision, int before, int after)
    {
        if (KeyTracePath is null || LoginPrompt.HiddenOpen > 0)
        {
            return;
        }

        string kind = msg.message switch
        {
            WmKeyDown => "keydown",
            WmKeyUp => "keyup",
            WmChar => "char",
            WmSysKeyDown => "syskeydown",
            WmSysKeyUp => "syskeyup",
            WmSysChar => "syschar",
            _ => $"msg=0x{msg.message:X4}",
        };
        string what = kind is "char" or "syschar"
            ? ((int)(long)msg.wParam) switch
            {
                int c when c < 0x20 => $"char=0x{c:X2}",
                _ => "char=printable",
            }
            : $"key=0x{(long)msg.wParam:X2}";
        AppendKeyTrace(string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} {source} {kind} {what} decision={decision} scrolled={before}->{after} hwnd=0x{msg.hwnd:X}"));
    }

    private static void TraceWpfKey(KeyEventArgs e, string decision, int before, int after)
    {
        if (KeyTracePath is null || LoginPrompt.HiddenOpen > 0)
        {
            return;
        }

        AppendKeyTrace(string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} wpf key={e.Key} decision={decision} scrolled={before}->{after}"));
    }

    private void TracePaste(string decision, int length)
    {
        // A paste into a hidden question is a password: not even its length (review F060).
        if (KeyTracePath is null || LoginPrompt.HiddenOpen > 0)
        {
            return;
        }

        AppendKeyTrace(string.Create(
            CultureInfo.InvariantCulture,
            $"{DateTime.Now:O} paste decision={decision} length={length} scrolled={ScrolledBack()}"));
    }

    private static void AppendKeyTrace(string line) => KeyTraceFile.Append(KeyTracePath!, line);

    private static string ClassName(IntPtr hwnd)
    {
        var name = new char[256];
        int length = GetClassName(hwnd, name, name.Length);
        return new string(name, 0, Math.Max(0, length));
    }

    /// <summary>The mouse-up decision, after the copy if any; the click-drift test waits for it.</summary>
    private static void TraceGesture(string text)
    {
        if (PressTracePath is null)
        {
            return;
        }

        try
        {
            File.AppendAllText(PressTracePath, $"{DateTime.Now:O} gesture {text}\n");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
