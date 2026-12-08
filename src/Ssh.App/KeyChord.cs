using System.Globalization;
using System.Windows.Input;

namespace Ssh.App;

/// <summary>
/// A key with its modifiers, written as Windows Terminal writes one:
/// <c>Ctrl+Alt+Shift+Key</c> (PLAN.md 5). The sessions drawer's key is one
/// (<see cref="AppSettings.DrawerKey"/>, <c>Shift+Tab</c> by default).
/// </summary>
public sealed record KeyChord(ModifierKeys Modifiers, Key Key)
{
    /// <summary>The drawer's key when the setting is not changed.</summary>
    public const string DefaultDrawer = "Shift+Tab";

    private const ModifierKeys Used = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;

    /// <summary>The app's own keys (PLAN.md 6, 7): a chord may not take one of them.</summary>
    private static readonly KeyChord[] Taken =
    [
        new(ModifierKeys.Control, Key.Tab),
        new(ModifierKeys.Control | ModifierKeys.Shift, Key.Tab),
        new(ModifierKeys.Control | ModifierKeys.Shift, Key.T),
        new(ModifierKeys.Control | ModifierKeys.Shift, Key.W),
        new(ModifierKeys.Control | ModifierKeys.Shift, Key.D),
        new(ModifierKeys.Control | ModifierKeys.Shift, Key.F),
        new(ModifierKeys.Control | ModifierKeys.Shift, Key.C),
        new(ModifierKeys.Control | ModifierKeys.Shift, Key.V),
        new(ModifierKeys.Control | ModifierKeys.Shift, Key.PageUp),
        new(ModifierKeys.Control | ModifierKeys.Shift, Key.PageDown),
        new(ModifierKeys.Shift, Key.Insert),
        new(ModifierKeys.Control, Key.D0),
        new(ModifierKeys.Control, Key.NumPad0),
        new(ModifierKeys.Control, Key.OemPlus),
        new(ModifierKeys.Control, Key.OemMinus),
        new(ModifierKeys.Control, Key.Add),
        new(ModifierKeys.Control, Key.Subtract),
        new(ModifierKeys.Control, Key.C),
        new(ModifierKeys.Control, Key.F),
    ];

    /// <summary>Reads <c>Ctrl+Shift+O</c>; false for anything else, a chord no key can make included.</summary>
    public static bool TryParse(string? text, out KeyChord chord)
    {
        chord = new KeyChord(ModifierKeys.None, Key.None);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string[] parts = text.Split('+', StringSplitOptions.TrimEntries);
        ModifierKeys modifiers = ModifierKeys.None;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            ModifierKeys modifier = parts[i].ToUpperInvariant() switch
            {
                "CTRL" => ModifierKeys.Control,
                "ALT" => ModifierKeys.Alt,
                "SHIFT" => ModifierKeys.Shift,
                _ => ModifierKeys.None,
            };
            if (modifier == ModifierKeys.None || (modifiers & modifier) != 0)
            {
                return false;
            }

            modifiers |= modifier;
        }

        if (KeyOf(parts[^1]) is not { } key)
        {
            return false;
        }

        chord = new KeyChord(modifiers, key);
        return true;
    }

    /// <summary>What a chord cannot be, as the Settings line says it; null when it is a fine key.</summary>
    public static string? Problem(KeyChord chord)
    {
        ArgumentNullException.ThrowIfNull(chord);
        if (chord.Key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System)
        {
            return "sessions key: press a key with its modifiers";
        }

        bool function = chord.Key is >= Key.F1 and <= Key.F24;
        bool ctrlOrAlt = (chord.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0;
        if (!function && !ctrlOrAlt && !(chord.Modifiers == ModifierKeys.Shift && chord.Key == Key.Tab))
        {
            return "sessions key: needs Ctrl or Alt (Shift+Tab and the F keys need none), or it would take typing";
        }

        if (Taken.Contains(chord) ||
            (chord.Modifiers == ModifierKeys.Alt && chord.Key is >= Key.D1 and <= Key.D9))
        {
            return $"sessions key: {chord} is already the app's";
        }

        return null;
    }

    /// <summary>The key WPF reports, with the modifiers held now (the Windows key never counts).</summary>
    public bool Matches(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        return key == Key && (Keyboard.Modifiers & Used) == Modifiers;
    }

    /// <summary>A terminal's WM_KEYDOWN: its virtual key with the modifiers held now.</summary>
    public bool Matches(int virtualKey, ModifierKeys modifiers) =>
        KeyInterop.KeyFromVirtualKey(virtualKey) == Key && (modifiers & Used) == Modifiers;

    /// <summary>The chord a key press makes, for the Settings field; null for a modifier alone.</summary>
    public static KeyChord? From(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or
            Key.LWin or Key.RWin or Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
        {
            return null;
        }

        return new KeyChord(Keyboard.Modifiers & Used, key);
    }

    public override string ToString()
    {
        string text = string.Empty;
        if ((Modifiers & ModifierKeys.Control) != 0)
        {
            text += "Ctrl+";
        }

        if ((Modifiers & ModifierKeys.Alt) != 0)
        {
            text += "Alt+";
        }

        if ((Modifiers & ModifierKeys.Shift) != 0)
        {
            text += "Shift+";
        }

        return text + NameOf(Key);
    }

    /// <summary>A digit is <c>1</c>, not <c>D1</c>; every other key is WPF's own name.</summary>
    private static string NameOf(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(CultureInfo.InvariantCulture),
        Key.Return => "Enter",
        Key.Prior => "PageUp",
        Key.Next => "PageDown",
        _ => key.ToString(),
    };

    private static Key? KeyOf(string name)
    {
        if (name.Length == 1 && char.IsAsciiDigit(name[0]))
        {
            return Key.D0 + (name[0] - '0');
        }

        if (name.Length == 0 || char.IsAsciiDigit(name[0]) ||
            !Enum.TryParse(name, ignoreCase: true, out Key key) || !Enum.IsDefined(key))
        {
            return null;
        }

        return key;
    }
}
