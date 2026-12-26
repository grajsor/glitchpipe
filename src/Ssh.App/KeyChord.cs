using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>
/// A key with its modifiers, written as Windows Terminal writes one:
/// <c>Ctrl+Alt+Shift+Key</c> (PLAN.md 5). <see cref="Key.None"/> with
/// modifiers is the modifiers alone (<c>go to tab 1–9</c>'s key, <c>Alt</c>);
/// without them it is <see cref="None"/>, a command with no key (<c>none</c>).
/// What a command may use is <see cref="KeyMap.Problem"/>'s.
/// </summary>
public sealed record KeyChord(ModifierKeys Modifiers, Key Key)
{
    /// <summary>The modifiers a chord can have; the Windows key never counts.</summary>
    public const ModifierKeys Used = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;

    /// <summary>No key: the command is not on the keyboard (written <c>none</c>).</summary>
    public static KeyChord None { get; } = new(ModifierKeys.None, Key.None);

    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone => Key == Key.None && Modifiers == ModifierKeys.None;

    /// <summary>Reads <c>Ctrl+Shift+O</c>, modifiers alone (<c>Alt</c>) or <c>none</c>; false for anything else.</summary>
    public static bool TryParse(string? text, out KeyChord chord)
    {
        chord = None;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (string.Equals(text.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string[] parts = text.Split('+', StringSplitOptions.TrimEntries);
        ModifierKeys modifiers = ModifierKeys.None;
        Key key = Key.None;
        for (int i = 0; i < parts.Length; i++)
        {
            ModifierKeys modifier = ModifierOf(parts[i]);
            if (modifier != ModifierKeys.None)
            {
                if ((modifiers & modifier) != 0)
                {
                    return false;
                }

                modifiers |= modifier;
                continue;
            }

            if (i != parts.Length - 1 || KeyOf(parts[i]) is not { } named)
            {
                return false;
            }

            key = named;
        }

        if (key == Key.None && modifiers == ModifierKeys.None)
        {
            return false;
        }

        chord = new KeyChord(modifiers, key);
        return true;
    }

    /// <summary>The key WPF reports, with the modifiers held now.</summary>
    public bool Matches(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        return Key != Key.None && key == Key && (Keyboard.Modifiers & Used) == Modifiers;
    }

    /// <summary>A WM_KEYDOWN's virtual key with the modifiers held now.</summary>
    public bool Matches(int virtualKey, ModifierKeys modifiers) =>
        Key != Key.None && KeyInterop.KeyFromVirtualKey(virtualKey) == Key && (modifiers & Used) == Modifiers;

    /// <summary>The chord a key press makes, for a Settings field; null for a modifier alone.</summary>
    public static KeyChord? From(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        return IsModifierKey(key) || key is Key.None or Key.ImeProcessed or Key.DeadCharProcessed
            ? null
            : new KeyChord(Keyboard.Modifiers & Used, key);
    }

    /// <summary>
    /// What a chord with Ctrl+Alt, which is AltGr to Windows, types on this
    /// thread's keyboard layout, a dead key's sign too; null for nothing or
    /// without Ctrl+Alt.
    /// </summary>
    public string? AltGrText()
    {
        const ModifierKeys AltGr = ModifierKeys.Control | ModifierKeys.Alt;
        if ((Modifiers & AltGr) != AltGr)
        {
            return null;
        }

        byte[] held = new byte[256];
        held[VkControl] = held[VkMenu] = 0x80;
        held[VkShift] = (Modifiers & ModifierKeys.Shift) != 0 ? (byte)0x80 : (byte)0;
        uint virtualKey = (uint)KeyInterop.VirtualKeyFromKey(Key);
        IntPtr layout = GetKeyboardLayout(0);
        char[] typed = new char[8];
        int length = ToUnicodeEx(virtualKey, MapVirtualKeyEx(virtualKey, 0, layout), held, typed, typed.Length, KeepState, layout);
        string text = new(typed, 0, Math.Min(Math.Abs(length), typed.Length)); // below 0: a dead key, its sign in the buffer
        return text.Length == 0 || text.Any(char.IsControl) ? null : text;
    }

    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;

    /// <summary>ToUnicodeEx leaves the keyboard's state alone: a dead key typed before still waits for its letter.</summary>
    private const uint KeepState = 4;

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint thread);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyExW")]
    private static extern uint MapVirtualKeyEx(uint code, uint mapType, IntPtr layout);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint virtualKey, uint scanCode, byte[] keyState, [Out] char[] buffer, int size, uint flags, IntPtr layout);

    /// <summary>Ctrl, Alt, Shift or the Windows key on its own.</summary>
    public static bool IsModifierKey(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or
            Key.LWin or Key.RWin or Key.System;

    public override string ToString()
    {
        if (IsNone)
        {
            return "none";
        }

        var parts = new List<string>();
        if ((Modifiers & ModifierKeys.Control) != 0)
        {
            parts.Add("Ctrl");
        }

        if ((Modifiers & ModifierKeys.Alt) != 0)
        {
            parts.Add("Alt");
        }

        if ((Modifiers & ModifierKeys.Shift) != 0)
        {
            parts.Add("Shift");
        }

        if (Key != Key.None)
        {
            parts.Add(NameOf(Key));
        }

        return string.Join('+', parts);
    }

    /// <summary>
    /// As the app shows it: a number pad's sign as it is printed on the key, <c>Num +</c>.
    /// <see cref="ToString"/> is what settings.json has.
    /// </summary>
    public string Shown => Key switch
    {
        Key.Add => WithSign('+'),
        Key.Subtract => WithSign('-'),
        Key.Multiply => WithSign('*'),
        Key.Divide => WithSign('/'),
        _ => ToString(),
    };

    private string WithSign(char sign) => $"{ToString()[..^NameOf(Key).Length]}Num {sign}";

    private static ModifierKeys ModifierOf(string part) => part.ToUpperInvariant() switch
    {
        "CTRL" => ModifierKeys.Control,
        "ALT" => ModifierKeys.Alt,
        "SHIFT" => ModifierKeys.Shift,
        _ => ModifierKeys.None,
    };

    /// <summary>
    /// A digit is <c>1</c>, not <c>D1</c>; the main row's plus and minus are
    /// <c>Plus</c> and <c>Minus</c>; Backspace is <c>Backspace</c>; every other
    /// key is WPF's own name.
    /// </summary>
    private static string NameOf(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(CultureInfo.InvariantCulture),
        Key.Back => "Backspace",
        Key.Return => "Enter",
        Key.Prior => "PageUp",
        Key.Next => "PageDown",
        Key.OemPlus => "Plus",
        Key.OemMinus => "Minus",
        _ => key.ToString(),
    };

    private static Key? KeyOf(string name)
    {
        if (name.Length == 1 && char.IsAsciiDigit(name[0]))
        {
            return Key.D0 + (name[0] - '0');
        }

        switch (name.ToUpperInvariant())
        {
            case "PLUS":
                return Key.OemPlus;
            case "MINUS":
                return Key.OemMinus;
            case "BACKSPACE":
                return Key.Back;
        }

        if (name.Length == 0 || char.IsAsciiDigit(name[0]) ||
            !Enum.TryParse(name, ignoreCase: true, out Key key) || !Enum.IsDefined(key) || key == Key.None)
        {
            return null;
        }

        return key;
    }
}
