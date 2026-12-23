namespace Ssh.App;

/// <summary>
/// What is done to a name's permissions (PLAN.md 7.1): the bits to set, the bits
/// to clear, and which of the nine go to what is inside a selected folder. A bit
/// in neither is left as the server has it.
/// </summary>
internal readonly record struct PermissionChange(int Set, int Clear, int Inside)
{
    /// <summary>The nine bits of <c>rwxrwxrwx</c>.</summary>
    public const int Nine = 0x1FF;

    /// <summary>The set-user, set-group and sticky bits: the first of four digits.</summary>
    public const int Special = 0xE00;

    /// <summary>The three <c>run</c> bits.</summary>
    public const int Run = 0x49;

    /// <summary>The mode a name gets that has <paramref name="mode"/> now.</summary>
    public int NewMode(int mode, bool folder, bool selected)
    {
        int reach = selected ? Nine | Special : ReachInside(folder);
        return (mode & ~(Clear & reach)) | (Set & reach);
    }

    /// <summary>The bits that change inside a selected folder: a file there keeps its <c>run</c>.</summary>
    public int ReachInside(bool folder) => Inside & (folder ? Nine : Nine & ~Run);

    /// <summary>The mode's octal digits as a decimal number, as SSH.NET takes it: 0644 is 644.</summary>
    public static short Digits(int mode) =>
        (short)((((mode >> 9) & 7) * 1000) + (((mode >> 6) & 7) * 100) + (((mode >> 3) & 7) * 10) + (mode & 7));
}

/// <summary>
/// The dialog's nine boxes and its number, which follow each other (PLAN.md 7.1).
/// A box is on, off, or neither when the selected names differ in it.
/// </summary>
internal sealed class PermissionBoxes
{
    private readonly int _was;
    private readonly int _wasMixed;
    private int _now;
    private int _mixed;

    /// <summary>The bits the user set, by a box or by the number.</summary>
    private int _touched;

    /// <summary>A number was typed: it says all nine, also for what is inside a folder.</summary>
    private bool _typed;

    /// <summary>The first of four typed digits; null: those bits stay as they are on each name.</summary>
    private int? _special;

    /// <param name="permissions">The selected names' <c>rwxr-xr-x</c>, from the listing.</param>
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

    /// <summary>A click: a box that is neither goes on, then on and off.</summary>
    public void Click(int bit)
    {
        _now = IsOn(bit) == true ? _now & ~bit : _now | bit;
        _mixed &= ~bit;
        _touched |= bit;
    }

    /// <summary>Three octal digits, or the four that were typed; empty while a box is neither.</summary>
    public string Number =>
        _mixed != 0 ? string.Empty
        : (_special is { } special ? Convert.ToString(special, 8) : string.Empty) + Convert.ToString(_now, 8).PadLeft(3, '0');

    /// <summary>
    /// Takes a typed number, which sets all nine; false when it is none. Empty is
    /// right while a box is neither: it changes nothing.
    /// </summary>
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

    /// <summary>The same, as it was when the dialog opened.</summary>
    public string Was => Text(_was, _wasMixed);

    /// <summary>The bits that are not as they were.</summary>
    private int Changed => _touched & (_wasMixed | (_now ^ _was));

    /// <summary>
    /// Something is to be done: a box is not as it was, four digits were typed, or a
    /// number was typed and goes to what is <paramref name="inside"/> the folders too.
    /// </summary>
    public bool HasChange(bool inside) => Changed != 0 || _special is not null || (inside && _typed);

    public PermissionChange Change
    {
        get
        {
            // Four digits set the first three bits as well.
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
