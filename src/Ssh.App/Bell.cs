using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ssh.App;

/// <summary>What a bell from the remote does (PLAN.md 5).</summary>
public enum Bell
{
    Off,
    Flash,
    Beep,
    FlashAndBeep,
}

/// <summary>
/// The bell's actions: a white flash over the terminal, a short generated tone,
/// the taskbar button when the app is behind another window, and the test trace
/// (PLAN.md 6/7). Flash and beep are throttled to one each per 500 ms; the beep
/// also waits for its tone to finish.
/// </summary>
public static class BellSignal
{
    private const int ThrottleMilliseconds = 500;
    private const int SampleRate = 44100;

    private static readonly Lock Gate = new();
    private static readonly string? TracePath = Environment.GetEnvironmentVariable("SSH_BELL_TRACE");
    private static long _lastFlash;
    private static long _lastBeep;
    /// <summary>
    /// The windows whose taskbar button this app set flashing, and when that
    /// flash ends by itself (its count × the system's blink rate). It also ends
    /// when the window comes forward; until then a new bell does not flash it
    /// again (vetting I-6, R45-10).
    /// </summary>
    private static readonly Dictionary<Window, long> TaskbarFlashing = [];

    /// <summary>The flash's count: FLASHW_TIMERNOFG flashes until the window comes forward.</summary>
    private const uint TaskbarFlashCount = uint.MaxValue;
    private static byte[]? _tone;
    private static int _toneHertz;
    private static int _toneMilliseconds;
    // PlaySound(SND_MEMORY | SND_ASYNC) reads its buffer after the call
    // returns, so the WAV lives in a pinned array: the GC can never move it
    // under winmm's thread (vetting I-3).
    private static byte[]? _toneBuffer;
    private static int _playerHertz;
    private static int _playerMilliseconds;

    /// <summary>
    /// Does the setting's actions for one bell: the mark is the tab's own (the
    /// caller sets <see cref="SessionView.HasBell"/>); the flash only for the
    /// active tab, the beep whichever tab rang, the taskbar when the window is
    /// not in front. With <c>SSH_BELL_TRACE</c> each action is appended to that
    /// file and no sound is played.
    /// </summary>
    public static void Ring(Window window, SessionView tab, bool active)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(tab);

        if (!active)
        {
            Trace(tab, "mark");
        }

        Bell setting = AppSettings.Current.Bell;
        int hertz = AppSettings.Current.BellToneHertz;
        int milliseconds = AppSettings.Current.BellToneMilliseconds;
        if (setting == Bell.Off)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (setting is Bell.Flash or Bell.FlashAndBeep && active &&
            window.WindowState != WindowState.Minimized && Take(ref _lastFlash, now, ThrottleMilliseconds))
        {
            Flash(tab);
            Trace(tab, "flash");
        }

        if (setting is Bell.Beep or Bell.FlashAndBeep &&
            Take(ref _lastBeep, now, Math.Max(ThrottleMilliseconds, milliseconds)))
        {
            Play(hertz, milliseconds);
            Trace(tab, $"beep {hertz} Hz {milliseconds} ms");
        }

        if (!IsForeground(window) && !TaskbarStillFlashing(window, now) && FlashTaskbar(window))
        {
            TaskbarFlashing[window] = now + (long)Math.Min((double)TaskbarFlashCount * GetCaretBlinkTime(), long.MaxValue / 4.0);
            window.Activated -= TaskbarFlashStopped;
            window.Activated += TaskbarFlashStopped;
            Trace(tab, "taskbar");
        }
    }

    private static bool TaskbarStillFlashing(Window window, long now) =>
        TaskbarFlashing.TryGetValue(window, out long until) && now < until;

    /// <summary>The window came forward: FLASHW_TIMERNOFG has stopped its flash.</summary>
    private static void TaskbarFlashStopped(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            window.Activated -= TaskbarFlashStopped;
            TaskbarFlashing.Remove(window);
        }
    }

    /// <summary>The 16-bit mono WAV for that pitch and length, built again when the pair changes.</summary>
    internal static byte[] Tone(int hertz, int milliseconds)
    {
        lock (Gate)
        {
            if (_tone is { } cached && _toneHertz == hertz && _toneMilliseconds == milliseconds)
            {
                return cached;
            }

            const int fade = SampleRate * 5 / 1000;
            int samples = SampleRate * milliseconds / 1000;
            int dataLength = samples * 2;
            var wav = new byte[44 + dataLength];
            Span<byte> span = wav;
            "RIFF"u8.CopyTo(span);
            BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + dataLength);
            "WAVE"u8.CopyTo(span[8..]);
            "fmt "u8.CopyTo(span[12..]);
            BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
            BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1); // PCM
            BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1); // mono
            BinaryPrimitives.WriteInt32LittleEndian(span[24..], SampleRate);
            BinaryPrimitives.WriteInt32LittleEndian(span[28..], SampleRate * 2);
            BinaryPrimitives.WriteInt16LittleEndian(span[32..], 2);
            BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
            "data"u8.CopyTo(span[36..]);
            BinaryPrimitives.WriteInt32LittleEndian(span[40..], dataLength);
            for (int i = 0; i < samples; i++)
            {
                double envelope = i < fade ? (double)i / fade
                    : i >= samples - fade ? (double)(samples - 1 - i) / fade
                    : 1.0;
                short value = (short)(Math.Sin(2 * Math.PI * hertz * i / SampleRate) * 16383 * envelope);
                BinaryPrimitives.WriteInt16LittleEndian(span[(44 + (i * 2))..], value);
            }

            _tone = wav;
            _toneHertz = hertz;
            _toneMilliseconds = milliseconds;
            return wav;
        }
    }

    private static bool Take(ref long last, long now, int throttleMilliseconds)
    {
        lock (Gate)
        {
            if (now - last < throttleMilliseconds)
            {
                return false;
            }

            last = now;
            return true;
        }
    }

    /// <summary>
    /// Sounds the settings page's tone (not throttled), or with
    /// <c>SSH_BELL_TRACE</c> records what would have sounded.
    /// </summary>
    public static void PlayTone(int hertz, int milliseconds)
    {
        if (TracePath is not null)
        {
            AppendTrace($"bell settings · play {hertz} Hz {milliseconds} ms");
            return;
        }

        Play(hertz, milliseconds);
    }

    /// <summary>A white 25 % popup over the terminal for 120 ms: its own window, over the HWND.</summary>
    private static void Flash(SessionView tab)
    {
        FrameworkElement area = tab.BellArea;
        if (area.ActualWidth <= 0 || area.ActualHeight <= 0)
        {
            return;
        }

        var popup = new Popup
        {
            PlacementTarget = area,
            Placement = PlacementMode.Relative,
            AllowsTransparency = true,
            StaysOpen = true,
            IsHitTestVisible = false,
            Child = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)),
                IsHitTestVisible = false,
            },
        };
        popup.Width = area.ActualWidth;
        popup.Height = area.ActualHeight;
        popup.IsOpen = true;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            popup.IsOpen = false;
        };
        timer.Start();
    }

    private static void Play(int hertz, int milliseconds)
    {
        if (TracePath is not null)
        {
            return; // tests never beep
        }

        try
        {
            if (_toneBuffer is null || _playerHertz != hertz || _playerMilliseconds != milliseconds)
            {
                // Stop the sound before the buffer it reads from is replaced.
                _ = PlaySound(null, IntPtr.Zero, 0);
                byte[] wav = Tone(hertz, milliseconds);
                byte[] pinned = GC.AllocateArray<byte>(wav.Length, pinned: true);
                wav.CopyTo(pinned, 0);
                _toneBuffer = pinned;
                _playerHertz = hertz;
                _playerMilliseconds = milliseconds;
            }

            _ = PlaySound(_toneBuffer, IntPtr.Zero, SndMemory | SndAsync | SndNoDefault);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // No audio device or no WAV support: the bell stays silent.
        }
    }

    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndMemory = 0x0004;

    [DllImport("winmm.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(byte[]? data, IntPtr module, uint flags);

    /// <summary>Starts the taskbar button's flash; false when the window has no handle yet.</summary>
    private static bool FlashTaskbar(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var info = new FlashWindowInfo
        {
            Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
            Window = hwnd,
            Flags = FlashWindowTray | FlashWindowTimerNoForeground,
            Count = TaskbarFlashCount,
            Timeout = 0, // the system's cursor blink rate
        };
        _ = FlashWindowEx(ref info);
        return true;
    }

    private static bool IsForeground(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        return hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd;
    }

    private static void Trace(SessionView tab, string action) =>
        AppendTrace($"bell {tab.TabTitle} · {action}");

    private static void AppendTrace(string line)
    {
        if (TracePath is not { Length: > 0 } path)
        {
            return;
        }

        try
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The trace is a test seam; a full or missing file must not break the bell.
        }
    }

    private const uint FlashWindowTray = 0x00000002;
    private const uint FlashWindowTimerNoForeground = 0x0000000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWindowInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    private static extern uint GetCaretBlinkTime();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashWindowInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
}

/// <summary>Reads an unknown or wrong-typed bell as flash, keeping the rest of the file.</summary>
public sealed class BellConverter : JsonConverter<Bell>
{
    public override Bell Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? text = reader.GetString();
            if (Enum.TryParse(text, ignoreCase: true, out Bell bell) && Enum.IsDefined(bell))
            {
                return bell;
            }
        }
        else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int number) &&
                 Enum.IsDefined(typeof(Bell), number))
        {
            return (Bell)number;
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return Bell.Flash;
    }

    public override void Write(Utf8JsonWriter writer, Bell value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value switch
        {
            Bell.Off => "off",
            Bell.Beep => "beep",
            Bell.FlashAndBeep => "flashAndBeep",
            _ => "flash",
        });
    }
}
