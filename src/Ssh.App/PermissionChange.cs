namespace Ssh.App;

/// <summary>
/// A permission change (PLAN.md 7.1): bits to set, bits to clear, and which of the nine reach inside a selected folder.
/// Other bits stay.
/// </summary>
internal readonly record struct PermissionChange(int Set, int Clear, int Inside)
{
    /// <summary>The nine <c>rwxrwxrwx</c> bits.</summary>
    public const int Nine = 0x1FF;

    /// <summary>Set-user, set-group and sticky: the first of four digits.</summary>
    public const int Special = 0xE00;

    public const int Run = 0x49;

    /// <summary>The mode a name gets that has <paramref name="mode"/> now.</summary>
    public int NewMode(int mode, bool folder, bool selected)
    {
        int reach = selected ? Nine | Special : ReachInside(folder);
        return (mode & ~(Clear & reach)) | (Set & reach);
    }

    /// <summary>A file inside keeps its <c>run</c> bits.</summary>
    public int ReachInside(bool folder) => Inside & (folder ? Nine : Nine & ~Run);

    /// <summary>As SSH.NET takes it: mode 0644 is the number 644.</summary>
    public static short Digits(int mode) =>
        (short)((((mode >> 9) & 7) * 1000) + (((mode >> 6) & 7) * 100) + (((mode >> 3) & 7) * 10) + (mode & 7));
}

/// <summary>The dialog's nine boxes and number, kept in step (PLAN.md 7.1). A box is neither on nor off when the names differ.</summary>
internal sealed class PermissionBoxes
{
    private readonly int _was;
    private readonly int _wasMixed;
    private int _now;
    private int _mixed;

    /// <summary>Set by a box or the number.</summary>
    private int _touched;

    /// <summary>A typed number sets all nine, also inside folders.</summary>
    private bool _typed;

    /// <summary>The first of four typed digits; null leaves those bits.</summary>
    private int? _special;

    /// <param name="permissions">Each name's <c>rwxr-xr-x</c>, from the listing.</param>
    public PermissionBoxes(IEnumerable<string> permissions)
    {
        int all = PermissionChange.Nine;
        int any = 0;
        foreach (string text in permissions)
        {
            int mode = Parse(text);
            all &= mode;
            any |= mode;
        }

        _was = _now = all;
        _wasMixed = _mixed = any & ~all;
    }

    /// <summary>Null: neither on nor off.</summary>
    public bool? IsOn(int bit) => (_mixed & bit) != 0 ? null : (_now & bit) != 0;

    /// <summary>A box that is neither goes on first, then on and off.</summary>
    public void Click(int bit)
    {
        _now = IsOn(bit) == true ? _now & ~bit : _now | bit;
        _mixed &= ~bit;
        _touched |= bit;
    }

    /// <summary>Three octal digits, or the four that were typed. Empty while a box is neither.</summary>
    public string Number =>
        _mixed != 0 ? string.Empty
        : (_special is { } special ? Convert.ToString(special, 8) : string.Empty) + Convert.ToString(_now, 8).PadLeft(3, '0');

    /// <summary>False when not a number. Empty is fine only while a box is neither, and changes nothing.</summary>
    public bool Type(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
        {
            return _mixed != 0;
        }

        if (text.Length is not (3 or 4) || text.Any(digit => digit is < '0' or > '7'))
        {
            return false;
        }

        int mode = Convert.ToInt32(text, 8);
        _now = mode & PermissionChange.Nine;
        _mixed = 0;
        _touched = PermissionChange.Nine;
        _typed = true;
        _special = text.Length == 4 ? mode >> 9 : null;
        return true;
    }

    /// <summary><c>rwxr-xr-x</c>, with a <c>?</c> for a box that is neither.</summary>
    public string Now => Text(_now, _mixed);

    /// <summary>As the dialog opened.</summary>
    public string Was => Text(_was, _wasMixed);

    /// <summary>The bits that are not as they were.</summary>
    private int Changed => _touched & (_wasMixed | (_now ^ _was));

    /// <summary>A box changed, four digits were typed, or a typed number also goes <paramref name="inside"/> the folders.</summary>
    public bool HasChange(bool inside) => Changed != 0 || _special is not null || (inside && _typed);

    public PermissionChange Change
    {
        get
        {
            // Four digits also set the special bits.
            int touched = _touched | (_special is null ? 0 : PermissionChange.Special);
            int value = _now | ((_special ?? 0) << 9);
            return new PermissionChange(value & touched, ~value & touched, _typed ? PermissionChange.Nine : Changed);
        }
    }

    private static int Parse(string text)
    {
        int mode = 0;
        for (int i = 0; i < 9; i++)
        {
            mode = (mode << 1) | (i < text.Length && text[i] != '-' ? 1 : 0);
        }

        return mode;
    }

    private static string Text(int mode, int mixed) => string.Create(9, (mode, mixed), static (text, of) =>
    {
        for (int i = 0; i < 9; i++)
        {
            int bit = 0x100 >> i;
            text[i] = (of.mixed & bit) != 0 ? '?' : (of.mode & bit) != 0 ? "rwx"[i % 3] : '-';
        }
    });
}
