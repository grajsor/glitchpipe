using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>Where one key event goes while an RDP tab with `keys = fullScreen` is full screen.</summary>
public enum RdpKeyRoute
{
    Here,
    Remote,
}

/// <summary>
/// The Windows key combinations an RDP session with <c>keys = fullScreen</c>
/// sends to the remote desktop while its tab is full screen (PLAN.md 3.13).
/// </summary>
public static class RdpKeyRouting
{
    public const int VkLWin = 0x5B;
    public const int VkRWin = 0x5C;
    public const int VkTab = 0x09;
    public const int VkEscape = 0x1B;
    public const int VkSpace = 0x20;
    public const int VkDelete = 0x2E;
    public const int VkL = 0x4C;

    /// <summary>
    /// Whether the key with <paramref name="vk"/> and the held modifiers is a
    /// Windows combination sent remote: the Windows key alone or with any
    /// other key, Alt+Tab/Alt+Shift+Tab, Alt+Esc, Ctrl+Esc and Alt+Space.
    /// Never Ctrl+Alt+Del or Win+L.
    /// </summary>
    public static bool IsSent(int vk, bool altDown, bool ctrlDown, bool winDown)
    {
        if (vk == VkDelete && ctrlDown && altDown)
        {
            return false; // Ctrl+Alt+Del is Windows' secure key sequence
        }

        if (vk == VkL && winDown)
        {
            return false; // Win+L locks this PC
        }

        if (vk is VkLWin or VkRWin)
        {
            return true; // Win alone
        }

        if (winDown)
        {
            return true; // Win with any other key
        }

        if (altDown && vk is VkTab or VkEscape or VkSpace)
        {
            return true; // Alt+Tab, Alt+Shift+Tab, Alt+Esc, Alt+Space
        }

        return ctrlDown && vk == VkEscape; // Ctrl+Esc
    }

    /// <summary>Where a key event goes: remote for the combinations above, here otherwise.</summary>
    public static RdpKeyRoute Route(int vk, bool down, bool altDown, bool ctrlDown, bool winDown)
    {
        _ = down;
        return IsSent(vk, altDown, ctrlDown, winDown) ? RdpKeyRoute.Remote : RdpKeyRoute.Here;
    }

    internal static bool IsAlt(int vk) => vk is 0x12 or 0xA4 or 0xA5;

    internal static bool IsCtrl(int vk) => vk is 0x11 or 0xA2 or 0xA3;

    internal static bool IsWin(int vk) => vk is VkLWin or VkRWin;

    internal static bool IsShift(int vk) => vk is 0x10 or 0xA0 or 0xA1;

    internal static string Name(int vk) => vk switch
    {
        VkLWin => "LWin",
        VkRWin => "RWin",
        0x12 or 0xA4 => "Alt",
        0xA5 => "RAlt",
        0x11 or 0xA2 => "Ctrl",
        0xA3 => "RCtrl",
        0x10 or 0xA0 => "Shift",
        0xA1 => "RShift",
        0x09 => "Tab",
        0x1B => "Esc",
        0x20 => "Space",
        0x2E => "Delete",
        0x0D => "Enter",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        _ => vk.ToString("X2", CultureInfo.InvariantCulture),
    };

    internal static bool TryParseName(string name, out int vk)
    {
        string upper = name.ToUpperInvariant();
        switch (upper)
        {
            case "LWIN":
            case "WIN":
                vk = VkLWin;
                return true;
            case "RWIN":
                vk = VkRWin;
                return true;
            case "ALT":
            case "LALT":
                vk = 0xA4;
                return true;
            case "RALT":
                vk = 0xA5;
                return true;
            case "CTRL":
            case "LCTRL":
            case "LCONTROL":
            case "CONTROL":
                vk = 0xA2;
                return true;
            case "RCTRL":
            case "RCONTROL":
                vk = 0xA3;
                return true;
            case "SHIFT":
            case "LSHIFT":
                vk = 0xA0;
                return true;
            case "RSHIFT":
                vk = 0xA1;
                return true;
            case "TAB":
                vk = VkTab;
                return true;
            case "ESC":
            case "ESCAPE":
                vk = VkEscape;
                return true;
            case "SPACE":
                vk = VkSpace;
                return true;
            case "DELETE":
            case "DEL":
                vk = VkDelete;
                return true;
            case "ENTER":
            case "RETURN":
                vk = 0x0D;
                return true;
            case "INSERT":
            case "INS":
                vk = 0x2D;
                return true;
            case "HOME":
                vk = 0x24;
                return true;
            case "END":
                vk = 0x23;
                return true;
            case "PAGEUP":
            case "PGUP":
                vk = 0x21;
                return true;
            case "PAGEDOWN":
            case "PGDN":
                vk = 0x22;
                return true;
            case "LEFT":
                vk = 0x25;
                return true;
            case "UP":
                vk = 0x26;
                return true;
            case "RIGHT":
                vk = 0x27;
                return true;
            case "DOWN":
                vk = 0x28;
                return true;
        }

        if (name.Length == 1 && char.IsLetterOrDigit(name[0]))
        {
            vk = char.ToUpperInvariant(name[0]);
            return true;
        }

        if (upper.Length is >= 2 and <= 3 && upper[0] == 'F' &&
            int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int function) &&
            function is >= 1 and <= 24)
        {
            vk = 0x6F + function;
            return true;
        }

        vk = 0;
        return false;
    }

    internal static (ushort ScanCode, bool Extended) ScanAndExtended(int vk)
    {
        uint scan = MapVirtualKey((uint)vk, 0);
        bool extended = vk is
            VkLWin or VkRWin or
            0xA5 or 0xA3 or
            0x2D or 0x2E or 0x24 or 0x23 or 0x21 or 0x22 or
            0x25 or 0x26 or 0x27 or 0x28 or
            0x90 or 0x2C or 0x6F;
        return ((ushort)scan, extended);
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);
}

/// <summary>
/// The app's own low-level keyboard hook for an RDP tab with
/// <c>keys = fullScreen</c> (PLAN.md 3.13). It is installed while the tab is
/// full screen, connected and has the keyboard; the combinations in
/// <see cref="RdpKeyRouting"/> are swallowed here and sent to the remote
/// desktop with the control's <c>SendKeys</c>.
/// </summary>
internal sealed class RdpKeyHook
{
    private const int WhKeyboardLowLevel = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint LlkhfExtended = 0x01;

    /// <summary>Windows waits this long for a hook (its default). Then the key goes its own way, and the hook may be dropped.</summary>
    private const int PassedByAfterMs = 300;

    /// <summary>A key that is held repeats within a second.</summary>
    private const int OwnKeyQuietMs = 2000;

    private readonly Window _window;
    private readonly Action _onFullScreenKey;
    private readonly Func<IReadOnlyList<(ushort ScanCode, bool Extended, bool Up)>, bool> _send;
    private readonly Action _lockHere;
    private readonly KeyboardHookProc _proc;
    private readonly DispatcherTimer? _seamTimer;
    private readonly string? _seamPath;
    private readonly Dictionary<int, HeldKey> _held = [];
    private readonly List<int> _heldOrder = [];
    private IntPtr _hook;
    private bool _active;
    private long _answeredAt;
    private long _ownKeyAt;
    private long _seamOffset;
    private string _seamPartial = string.Empty;

    public RdpKeyHook(
        Window window,
        Action onFullScreenKey,
        Func<IReadOnlyList<(ushort ScanCode, bool Extended, bool Up)>, bool> send,
        Action lockHere)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(onFullScreenKey);
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(lockHere);
        _window = window;
        _onFullScreenKey = onFullScreenKey;
        _send = send;
        _lockHere = lockHere;
        _proc = OnKeyboardHook;
        _seamPath = Environment.GetEnvironmentVariable("SSH_RDP_KEYS_SEAM") is { Length: > 0 } seam ? seam : null;
        if (_seamPath is not null)
        {
            _seamTimer = new DispatcherTimer(DispatcherPriority.Input, window.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(50),
            };
            _seamTimer.Tick += (_, _) => PollSeam();
            _seamTimer.Start();
        }
    }

    public bool IsActive => _active;

    public void Start()
    {
        if (_active)
        {
            return;
        }

        ClearHeld();
        _answeredAt = Environment.TickCount64;
        _hook = SetWindowsHookExW(WhKeyboardLowLevel, _proc, GetModuleHandleW(null), 0);
        if (_hook == IntPtr.Zero)
        {
            RdpTrace.Write("keys hook failed");
            return;
        }

        _active = true;
        RdpTrace.Write("keys hook on");
    }

    /// <summary>The window's timer, ten times a second: a hook that Windows may have passed by, and dropped, starts afresh.</summary>
    public void Tick()
    {
        if (_active && PassedBy())
        {
            Stop("window was busy");
            Start();
        }
    }

    /// <summary>
    /// True when this thread was busy for so long that Windows may have let keys go by: a release among them would leave its
    /// key held for good, so none counts as held any more, and those sent to the remote desktop are released there.
    /// </summary>
    private bool PassedBy()
    {
        long now = Environment.TickCount64;
        bool passed = now - _answeredAt >= PassedByAfterMs;
        _answeredAt = now;
        if (passed)
        {
            foreach (int vk in _heldOrder.AsEnumerable().Reverse().Where(held => _held[held].Remote))
            {
                QueueSend(_held[vk].ScanCode, _held[vk].Extended, up: true, RdpKeyRouting.Name(vk));
            }

            ClearHeld();
        }

        return passed;
    }

    /// <summary>
    /// Windows' own desktop (the lock screen, Ctrl+Alt+Del, a UAC prompt) has the keyboard: the hook sees no key there, and
    /// not the release of one that was held before.
    /// </summary>
    internal static bool AnotherDesktopHasKeyboard()
    {
        IntPtr desktop = OpenInputDesktop(0, false, DesktopReadObjects);
        if (desktop != IntPtr.Zero)
        {
            _ = CloseDesktop(desktop);
            return false;
        }

        return Marshal.GetLastWin32Error() == ErrorAccessDenied;
    }

    /// <summary>The routing without <c>SetWindowsHookExW</c>, for tests: a real hook would take the desktop's keyboard.</summary>
    internal void StartWithoutHook()
    {
        ClearHeld();
        _active = true;
    }

    /// <summary>Locks this PC, as Win+L does (PLAN.md 3.13).</summary>
    internal static void LockThisPc() => _ = LockWorkStation();

    public void Stop(string reason)
    {
        if (!_active)
        {
            return;
        }

        FlushHeldRemote();
        _active = false;
        if (_hook != IntPtr.Zero)
        {
            _ = UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        RdpTrace.Write($"keys hook off {reason}");
    }

    public void Close()
    {
        _seamTimer?.Stop();
        if (_active)
        {
            Stop("window closed");
        }

        if (_hook != IntPtr.Zero)
        {
            _ = UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private IntPtr OnKeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0)
        {
            return CallNextHookEx(_hook, code, wParam, lParam);
        }

        int message = (int)wParam.ToInt64();
        bool? down = message switch
        {
            WmKeyDown or WmSysKeyDown => true,
            WmKeyUp or WmSysKeyUp => false,
            _ => null,
        };
        if (down is null)
        {
            return CallNextHookEx(_hook, code, wParam, lParam);
        }

        KbdLlHookStruct data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
        int vk = (int)data.VkCode;
        bool extended = (data.Flags & LlkhfExtended) != 0;
        _ = PassedBy();
        bool swallow = ProcessKey(vk, down.Value, (ushort)data.ScanCode, extended);
        return swallow ? (IntPtr)1 : CallNextHookEx(_hook, code, wParam, lParam);
    }

    /// <summary>
    /// The one path both the low-level hook and the <c>SSH_RDP_KEYS_SEAM</c>
    /// file feed: true means swallow the key here (it went remote or is an app
    /// key handled here); false passes it through.
    /// </summary>
    internal bool ProcessKey(int vk, bool down, ushort scanCode, bool extended)
    {
        if (!_active)
        {
            return false;
        }

        if (Environment.TickCount64 - _ownKeyAt >= OwnKeyQuietMs)
        {
            // Win and L of a Win+L among them: they are let go on the lock screen, where no hook sees it.
            foreach (int gone in _heldOrder.Where(held => _held[held].Own).ToArray())
            {
                RemoveHeld(gone);
            }
        }

        bool altDown = false;
        bool ctrlDown = false;
        bool winDown = false;
        bool shiftDown = false;
        foreach (int heldVk in _heldOrder)
        {
            altDown |= RdpKeyRouting.IsAlt(heldVk);
            ctrlDown |= RdpKeyRouting.IsCtrl(heldVk);
            winDown |= RdpKeyRouting.IsWin(heldVk);
            shiftDown |= RdpKeyRouting.IsShift(heldVk);
        }

        ModifierKeys modifiers = ModifierKeys.None;
        if (altDown)
        {
            modifiers |= ModifierKeys.Alt;
        }

        if (ctrlDown)
        {
            modifiers |= ModifierKeys.Control;
        }

        if (winDown)
        {
            modifiers |= ModifierKeys.Windows;
        }

        if (shiftDown)
        {
            modifiers |= ModifierKeys.Shift;
        }

        bool hasExisting = _held.TryGetValue(vk, out HeldKey existingValue);
        HeldKey? existing = hasExisting ? existingValue : null;
        if (down && existing is null &&
            AppSettings.Current.KeyMap.Matches(KeyCommand.FullScreen, vk, modifiers))
        {
            _held[vk] = new HeldKey(scanCode, extended, Remote: false, ReachedRemote: false, Own: true);
            _heldOrder.Add(vk);
            _ownKeyAt = Environment.TickCount64;
            _ = _window.Dispatcher.BeginInvoke(DispatcherPriority.Input, _onFullScreenKey);
            return true;
        }

        if (existing is { Own: true })
        {
            _ownKeyAt = Environment.TickCount64;
            if (!down)
            {
                RemoveHeld(vk);
            }

            return true;
        }

        if (down && existing is null && vk == RdpKeyRouting.VkL && winDown)
        {
            // Win+L locks this PC (D30). The keys sent with SendKeys are released
            // remotely (a Ctrl press first, so a lone Win opens no Start menu) and
            // swallowed here until released; keys that reached the remote through
            // the control keep passing, or their releases never get there.
            int[] sentRemote = [.. _heldOrder.Where(held => _held[held].Remote)];
            List<(ushort ScanCode, bool Extended, bool Up, string Name)> releases = [];
            if (sentRemote.Any(RdpKeyRouting.IsWin))
            {
                (ushort ctrlScan, bool ctrlExtended) = RdpKeyRouting.ScanAndExtended(0xA2);
                releases.Add((ctrlScan, ctrlExtended, false, "Ctrl"));
                releases.Add((ctrlScan, ctrlExtended, true, "Ctrl"));
            }

            foreach (int heldVk in sentRemote.Reverse())
            {
                HeldKey key = _held[heldVk];
                releases.Add((key.ScanCode, key.Extended, true, RdpKeyRouting.Name(heldVk)));
                _held[heldVk] = key with { Remote = false, ReachedRemote = false, Own = true };
            }

            _held[vk] = new HeldKey(scanCode, extended, Remote: false, ReachedRemote: false, Own: true);
            _heldOrder.Add(vk);
            _ownKeyAt = Environment.TickCount64;

            // One operation, not gated on _active as QueueSend is: a Stop before it
            // runs (the lock taking the front) must not leave Win held remotely.
            _ = _window.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                foreach ((ushort releaseScan, bool releaseExtended, bool up, string name) in releases)
                {
                    SendNow(releaseScan, releaseExtended, up, name);
                }

                _lockHere();
            });
            return true;
        }

        bool remote;
        if (existing is { } known)
        {
            remote = known.Remote;
        }
        else if (down)
        {
            remote = RdpKeyRouting.Route(vk, down: true, altDown, ctrlDown, winDown) == RdpKeyRoute.Remote;
        }
        else
        {
            // A release the hook never saw pressed (Win+1 brought the app forward
            // with Win still down) belongs to this PC: swallowed, Windows would
            // keep Win held, and the next `l` locks the PC (review F038).
            remote = false;
        }

        if (!remote)
        {
            if (down)
            {
                if (existing is null)
                {
                    _heldOrder.Add(vk);
                }

                _held[vk] = new HeldKey(scanCode, extended, Remote: false, ReachedRemote: true, Own: false);
            }
            else
            {
                RemoveHeld(vk);
            }

            return false;
        }

        if (down)
        {
            if (existing is null)
            {
                _heldOrder.Add(vk);
            }

            _held[vk] = new HeldKey(scanCode, extended, Remote: true, ReachedRemote: true, Own: false);
        }

        string names = string.Join(" ", _heldOrder.Select(RdpKeyRouting.Name));
        if (names.Length == 0)
        {
            names = RdpKeyRouting.Name(vk);
        }

        if (down)
        {
            QueueSend(scanCode, extended, up: false, names);
        }
        else
        {
            QueueSend(scanCode, extended, up: true, names);
            RemoveHeld(vk);
        }

        return true;
    }

    private void ClearHeld()
    {
        _held.Clear();
        _heldOrder.Clear();
    }

    private void RemoveHeld(int vk)
    {
        _held.Remove(vk);
        _heldOrder.Remove(vk);
    }

    private void QueueSend(ushort scanCode, bool extended, bool up, string names) =>
        _ = _window.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            // A release goes out even after the hook stopped: it was taken
            // from the held list, and dropping it leaves the key down on the
            // remote (review F063). Only a press waits for an active hook.
            if (!_active && !up)
            {
                return;
            }

            SendNow(scanCode, extended, up, names);
        });

    private void SendNow(ushort scanCode, bool extended, bool up, string names)
    {
        bool sent = _send([(scanCode, extended, up)]);
        RdpTrace.Write(sent ? $"keys sent {names}" : $"keys not sent {names}");
    }

    private void FlushHeldRemote()
    {
        foreach (int vk in _heldOrder.AsEnumerable().Reverse().ToArray())
        {
            if (_held.TryGetValue(vk, out HeldKey key) && key.ReachedRemote)
            {
                SendNow(key.ScanCode, key.Extended, up: true, RdpKeyRouting.Name(vk));
            }
        }

        _held.Clear();
        _heldOrder.Clear();
    }

    private void PollSeam()
    {
        if (_seamPath is null || !File.Exists(_seamPath))
        {
            return;
        }

        try
        {
            using var stream = new FileStream(_seamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < _seamOffset)
            {
                _seamOffset = 0;
                _seamPartial = string.Empty;
            }

            stream.Seek(_seamOffset, SeekOrigin.Begin);
            byte[] bytes = new byte[stream.Length - _seamOffset];
            int read = stream.Read(bytes, 0, bytes.Length);
            _seamOffset += read;
            if (read == 0)
            {
                return;
            }

            string text = _seamPartial + Encoding.UTF8.GetString(bytes, 0, read);
            _seamPartial = string.Empty;
            while (true)
            {
                int newline = text.IndexOf('\n');
                if (newline < 0)
                {
                    _seamPartial = text;
                    break;
                }

                string line = text[..newline].TrimEnd('\r');
                text = text[(newline + 1)..];
                FeedSeamLine(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The seam is a test aid; a file being rewritten must not break the app.
        }
    }

    private void FeedSeamLine(string line)
    {
        string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !RdpKeyRouting.TryParseName(parts[0], out int vk))
        {
            return;
        }

        bool? down = parts[1].Equals("down", StringComparison.OrdinalIgnoreCase)
            ? true
            : parts[1].Equals("up", StringComparison.OrdinalIgnoreCase) ? false : null;
        if (down is null)
        {
            return;
        }

        (ushort scanCode, bool extended) = RdpKeyRouting.ScanAndExtended(vk);
        _ = ProcessKey(vk, down.Value, scanCode, extended);
    }

    private readonly record struct HeldKey(ushort ScanCode, bool Extended, bool Remote, bool ReachedRemote, bool Own);

    private delegate IntPtr KeyboardHookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int hook, KeyboardHookProc callback, IntPtr module, uint thread);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    private const uint DesktopReadObjects = 0x0001;
    private const int ErrorAccessDenied = 5;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);
}
