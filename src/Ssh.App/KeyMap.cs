using System.Windows.Input;

namespace Ssh.App;

/// <summary>Every command on the Keyboard page, with a key or none (PLAN.md 5).</summary>
public enum KeyCommand
{
    Sessions,
    SearchCommands,
    NewTab,
    NewWindow,
    CloseTab,
    DuplicateTab,
    NextTab,
    PreviousTab,
    GoToTab,
    MoveTabLeft,
    MoveTabRight,
    FocusGroup,
    MoveTabToGroup,
    Find,
    ScrollPageUp,
    ScrollPageDown,
    Copy,
    Paste,
    PasteAlso,
    ZoomIn,
    ZoomInNumpad,
    ZoomOut,
    ZoomOutNumpad,
    ZoomReset,
    SelectAll,
    MarkText,
    Forwards,
    Files,
    LogToFile,
    ResetTerminal,
    EditSession,
    InputToAllTabs,
    JoinAllTabs,
    ArrangeTabs,
    Settings,
    FullScreen,
    SendCommand,
    DrawerFilter,
    DrawerEdit,
    DrawerDelete,
    FileRename,
    FileView,
    FileEdit,
    FileCopy,
    FileMove,
    FileNewFolder,
    FileDelete,
    FileReload,
    FileMark,
    FileOtherPane,
    FilePanes,
    FileCommandLine,
    FileLeftSide,
    FileRightSide,
    FileSwapSides,
    FileSameFolder,
    FileBack,
    FileForward,
    FileMarkPattern,
    FileUnmarkPattern,
    FileInvertMarks,
    FileFolderSize,
    FileCopyName,
    FileCopyPath,
    FileNameToLine,
    FileNewFile,
    FileFilter,
    FileFavourites,
    FileCompare,
    FilePermissions,
    FileSearch,
    FileSynchronise,
    FileOpenTerminal,
    FindNext,
    FindPrevious,
    PasteBoxPaste,
}

/// <summary>Where a command's key works; an Everywhere key wins over a place's own.</summary>
public enum KeyPlace
{
    Everywhere,
    Drawer,
    FileTab,
    FindBar,
    PasteBox,
}

/// <summary>A command: its place, its name in settings.json, its label on the page, its default key.</summary>
public sealed record KeyCommandInfo(KeyCommand Command, KeyPlace Place, string Name, string Label, KeyChord Default);

/// <summary>The commands in the Keyboard page's order (PLAN.md 5).</summary>
public static class KeyCommands
{
    private static readonly KeyCommandInfo[] List =
    [
        new(KeyCommand.Sessions, KeyPlace.Everywhere, "sessions", "sessions", new(ModifierKeys.Shift, Key.Tab)),
        new(KeyCommand.SearchCommands, KeyPlace.Everywhere, "searchCommands", "search commands", new(ModifierKeys.Control | ModifierKeys.Shift, Key.P)),
        new(KeyCommand.NewTab, KeyPlace.Everywhere, "newTab", "new tab", new(ModifierKeys.Control | ModifierKeys.Shift, Key.T)),
        new(KeyCommand.NewWindow, KeyPlace.Everywhere, "newWindow", "new window", new(ModifierKeys.Control | ModifierKeys.Shift, Key.N)),
        new(KeyCommand.CloseTab, KeyPlace.Everywhere, "closeTab", "close tab", new(ModifierKeys.Control | ModifierKeys.Shift, Key.W)),
        new(KeyCommand.DuplicateTab, KeyPlace.Everywhere, "duplicateTab", "duplicate tab", new(ModifierKeys.Control | ModifierKeys.Shift, Key.D)),
        new(KeyCommand.NextTab, KeyPlace.Everywhere, "nextTab", "next tab", new(ModifierKeys.Control, Key.Tab)),
        new(KeyCommand.PreviousTab, KeyPlace.Everywhere, "previousTab", "previous tab", new(ModifierKeys.Control | ModifierKeys.Shift, Key.Tab)),
        new(KeyCommand.GoToTab, KeyPlace.Everywhere, "goToTab", "go to tab 1–9", new(ModifierKeys.Alt, Key.None)),
        new(KeyCommand.MoveTabLeft, KeyPlace.Everywhere, "moveTabLeft", "move tab left", new(ModifierKeys.Control | ModifierKeys.Shift, Key.PageUp)),
        new(KeyCommand.MoveTabRight, KeyPlace.Everywhere, "moveTabRight", "move tab right", new(ModifierKeys.Control | ModifierKeys.Shift, Key.PageDown)),
        new(KeyCommand.FocusGroup, KeyPlace.Everywhere, "focusGroup", "focus group (arrows)", new(ModifierKeys.Control | ModifierKeys.Alt, Key.None)),
        new(KeyCommand.MoveTabToGroup, KeyPlace.Everywhere, "moveTabToGroup", "move tab to group (arrows)", new(ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift, Key.None)),
        new(KeyCommand.Find, KeyPlace.Everywhere, "find", "find", new(ModifierKeys.Control | ModifierKeys.Shift, Key.F)),
        new(KeyCommand.ScrollPageUp, KeyPlace.Everywhere, "scrollPageUp", "scroll page up", new(ModifierKeys.Shift, Key.PageUp)),
        new(KeyCommand.ScrollPageDown, KeyPlace.Everywhere, "scrollPageDown", "scroll page down", new(ModifierKeys.Shift, Key.PageDown)),
        new(KeyCommand.Copy, KeyPlace.Everywhere, "copy", "copy", new(ModifierKeys.Control | ModifierKeys.Shift, Key.C)),
        new(KeyCommand.Paste, KeyPlace.Everywhere, "paste", "paste", new(ModifierKeys.Control | ModifierKeys.Shift, Key.V)),
        new(KeyCommand.PasteAlso, KeyPlace.Everywhere, "pasteAlso", "second paste", new(ModifierKeys.Shift, Key.Insert)),
        new(KeyCommand.ZoomIn, KeyPlace.Everywhere, "zoomIn", "zoom in", new(ModifierKeys.Control, Key.OemPlus)),
        new(KeyCommand.ZoomInNumpad, KeyPlace.Everywhere, "zoomInNumpad", "zoom in, numpad", new(ModifierKeys.Control, Key.Add)),
        new(KeyCommand.ZoomOut, KeyPlace.Everywhere, "zoomOut", "zoom out", new(ModifierKeys.Control, Key.OemMinus)),
        new(KeyCommand.ZoomOutNumpad, KeyPlace.Everywhere, "zoomOutNumpad", "zoom out, numpad", new(ModifierKeys.Control, Key.Subtract)),
        new(KeyCommand.ZoomReset, KeyPlace.Everywhere, "zoomReset", "zoom back", new(ModifierKeys.Control, Key.D0)),
        new(KeyCommand.SelectAll, KeyPlace.Everywhere, "selectAll", "select all", KeyChord.None),
        new(KeyCommand.MarkText, KeyPlace.Everywhere, "markText", "mark text", new(ModifierKeys.Control | ModifierKeys.Shift, Key.M)),
        new(KeyCommand.Forwards, KeyPlace.Everywhere, "forwards", "forwards", KeyChord.None),
        new(KeyCommand.Files, KeyPlace.Everywhere, "files", "files (sftp)", KeyChord.None),
        new(KeyCommand.LogToFile, KeyPlace.Everywhere, "logToFile", "log to file", KeyChord.None),
        new(KeyCommand.ResetTerminal, KeyPlace.Everywhere, "resetTerminal", "reset screen", KeyChord.None),
        new(KeyCommand.EditSession, KeyPlace.Everywhere, "editSession", "edit session", KeyChord.None),
        new(KeyCommand.InputToAllTabs, KeyPlace.Everywhere, "inputToAllTabs", "send to all tabs", KeyChord.None),
        new(KeyCommand.JoinAllTabs, KeyPlace.Everywhere, "joinAllTabs", "join all tabs", KeyChord.None),
        new(KeyCommand.ArrangeTabs, KeyPlace.Everywhere, "arrangeTabs", "arrange tabs", KeyChord.None),
        new(KeyCommand.Settings, KeyPlace.Everywhere, "settings", "settings", KeyChord.None),
        new(KeyCommand.FullScreen, KeyPlace.Everywhere, "fullScreen", "full screen", KeyChord.None),
        new(KeyCommand.SendCommand, KeyPlace.Everywhere, "sendCommand", "send command", KeyChord.None),
        new(KeyCommand.DrawerFilter, KeyPlace.Drawer, "drawerFilter", "filter", new(ModifierKeys.Control, Key.F)),
        new(KeyCommand.DrawerEdit, KeyPlace.Drawer, "drawerEdit", "edit or rename", new(ModifierKeys.None, Key.F2)),
        new(KeyCommand.DrawerDelete, KeyPlace.Drawer, "drawerDelete", "delete", new(ModifierKeys.None, Key.Delete)),
        new(KeyCommand.FileRename, KeyPlace.FileTab, "fileRename", "rename", new(ModifierKeys.None, Key.F2)),
        new(KeyCommand.FileView, KeyPlace.FileTab, "fileView", "view", new(ModifierKeys.None, Key.F3)),
        new(KeyCommand.FileEdit, KeyPlace.FileTab, "fileEdit", "edit", new(ModifierKeys.None, Key.F4)),
        new(KeyCommand.FileCopy, KeyPlace.FileTab, "fileCopy", "copy", new(ModifierKeys.None, Key.F5)),
        new(KeyCommand.FileMove, KeyPlace.FileTab, "fileMove", "move", new(ModifierKeys.None, Key.F6)),
        new(KeyCommand.FileNewFolder, KeyPlace.FileTab, "fileNewFolder", "new folder", new(ModifierKeys.None, Key.F7)),
        new(KeyCommand.FileDelete, KeyPlace.FileTab, "fileDelete", "delete", new(ModifierKeys.None, Key.F8)),
        new(KeyCommand.FileReload, KeyPlace.FileTab, "fileReload", "read again", new(ModifierKeys.Control, Key.R)),
        new(KeyCommand.FileMark, KeyPlace.FileTab, "fileMark", "mark a row", new(ModifierKeys.None, Key.Insert)),
        new(KeyCommand.FileOtherPane, KeyPlace.FileTab, "fileOtherPane", "other pane", new(ModifierKeys.None, Key.Tab)),
        new(KeyCommand.FilePanes, KeyPlace.FileTab, "filePanes", "to the panes", new(ModifierKeys.Control, Key.Up)),
        new(KeyCommand.FileCommandLine, KeyPlace.FileTab, "fileCommandLine", "to command line", new(ModifierKeys.Control, Key.Down)),
        new(KeyCommand.FileLeftSide, KeyPlace.FileTab, "fileLeftSide", "left pane's drives", new(ModifierKeys.Alt, Key.F1)),
        new(KeyCommand.FileRightSide, KeyPlace.FileTab, "fileRightSide", "right pane's drives", new(ModifierKeys.Alt, Key.F2)),
        new(KeyCommand.FileSwapSides, KeyPlace.FileTab, "fileSwapSides", "swap the panes", new(ModifierKeys.Control, Key.U)),
        new(KeyCommand.FileSameFolder, KeyPlace.FileTab, "fileSameFolder", "same folder in both", new(ModifierKeys.Alt, Key.I)),
        new(KeyCommand.FileBack, KeyPlace.FileTab, "fileBack", "folder back", new(ModifierKeys.Alt, Key.Left)),
        new(KeyCommand.FileForward, KeyPlace.FileTab, "fileForward", "folder forward", new(ModifierKeys.Alt, Key.Right)),
        new(KeyCommand.FileMarkPattern, KeyPlace.FileTab, "fileMarkPattern", "mark by pattern", new(ModifierKeys.None, Key.Add)),
        new(KeyCommand.FileUnmarkPattern, KeyPlace.FileTab, "fileUnmarkPattern", "unmark by pattern", new(ModifierKeys.None, Key.Subtract)),
        new(KeyCommand.FileInvertMarks, KeyPlace.FileTab, "fileInvertMarks", "turn the marks around", new(ModifierKeys.None, Key.Multiply)),
        new(KeyCommand.FileFolderSize, KeyPlace.FileTab, "fileFolderSize", "mark, count a folder", new(ModifierKeys.None, Key.Space)),
        new(KeyCommand.FileCopyName, KeyPlace.FileTab, "fileCopyName", "copy name", new(ModifierKeys.Alt, Key.C)),
        new(KeyCommand.FileCopyPath, KeyPlace.FileTab, "fileCopyPath", "copy path", new(ModifierKeys.Alt, Key.P)),
        new(KeyCommand.FileNameToLine, KeyPlace.FileTab, "fileNameToLine", "name to command line", new(ModifierKeys.Control, Key.Enter)),
        new(KeyCommand.FileNewFile, KeyPlace.FileTab, "fileNewFile", "new file", new(ModifierKeys.Shift, Key.F4)),
        new(KeyCommand.FileFilter, KeyPlace.FileTab, "fileFilter", "filter the list", new(ModifierKeys.Control, Key.S)),
        new(KeyCommand.FileFavourites, KeyPlace.FileTab, "fileFavourites", "favourite folders", new(ModifierKeys.Control, Key.D)),
        new(KeyCommand.FileCompare, KeyPlace.FileTab, "fileCompare", "compare the panes", new(ModifierKeys.Shift, Key.F2)),
        new(KeyCommand.FilePermissions, KeyPlace.FileTab, "filePermissions", "permissions", new(ModifierKeys.Alt, Key.Enter)),
        new(KeyCommand.FileSearch, KeyPlace.FileTab, "fileSearch", "search for files", new(ModifierKeys.Alt, Key.F7)),
        new(KeyCommand.FileSynchronise, KeyPlace.FileTab, "fileSynchronise", "synchronise the panes", KeyChord.None),
        new(KeyCommand.FileOpenTerminal, KeyPlace.FileTab, "fileOpenTerminal", "open terminal here", new(ModifierKeys.Alt, Key.T)),
        new(KeyCommand.FindNext, KeyPlace.FindBar, "findNext", "find next", new(ModifierKeys.None, Key.Enter)),
        new(KeyCommand.FindPrevious, KeyPlace.FindBar, "findPrevious", "find previous", new(ModifierKeys.Shift, Key.Enter)),
        new(KeyCommand.PasteBoxPaste, KeyPlace.PasteBox, "pasteBoxPaste", "paste it", new(ModifierKeys.Control, Key.Enter)),
    ];

    public static IReadOnlyList<KeyCommandInfo> All => List;

    public static KeyCommandInfo Of(KeyCommand command) => List[(int)command];

    /// <summary>A place as a message names it after a key: <c>in the file tab</c>.</summary>
    public static string PlaceName(KeyPlace place) => place switch
    {
        KeyPlace.Drawer => "the sessions drawer",
        KeyPlace.FileTab => "the file tab",
        KeyPlace.FindBar => "the find bar",
        KeyPlace.PasteBox => "the paste box",
        _ => "the window",
    };
}

/// <summary>
/// Every command's key: the defaults, with the ones settings.json's <c>keys</c>
/// changed (PLAN.md 5). Every handler asks it instead of testing a fixed key.
/// </summary>
public sealed class KeyMap
{
    private readonly Dictionary<KeyCommand, KeyChord> _changed;

    public KeyMap(IReadOnlyDictionary<KeyCommand, KeyChord> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        _changed = changed
            .Where(entry => entry.Value != KeyCommands.Of(entry.Key).Default)
            .ToDictionary(entry => entry.Key, entry => entry.Value);
    }

    public static KeyMap Defaults { get; } = new(new Dictionary<KeyCommand, KeyChord>());

    /// <summary>The commands whose key is not the default, with their keys.</summary>
    public IReadOnlyDictionary<KeyCommand, KeyChord> Changed => _changed;

    public KeyChord this[KeyCommand command] =>
        _changed.TryGetValue(command, out KeyChord? chord) ? chord : KeyCommands.Of(command).Default;

    public bool IsChanged(KeyCommand command) => _changed.ContainsKey(command);

    /// <summary>The key as the menus show it; <c>Alt+1…9</c> for go to tab; empty for a command with no key.</summary>
    public string Text(KeyCommand command) =>
        this[command].IsNone ? string.Empty
        : command == KeyCommand.GoToTab ? $"{this[command]}+1…9"
        : command is KeyCommand.FocusGroup or KeyCommand.MoveTabToGroup ? $"{this[command]}+arrows"
        : this[command].Shown;

    /// <summary>A WPF key press is this command's (go to tab: its modifiers with a digit).</summary>
    public bool Matches(KeyCommand command, KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return command == KeyCommand.GoToTab ? GoToTabIndex(e) is not null : this[command].Matches(e);
    }

    /// <summary>A terminal's WM_KEYDOWN is this command's.</summary>
    public bool Matches(KeyCommand command, int virtualKey, ModifierKeys modifiers) =>
        command == KeyCommand.GoToTab
            ? IsGoToTab(KeyInterop.KeyFromVirtualKey(virtualKey), modifiers)
            : this[command].Matches(virtualKey, modifiers);

    /// <summary>0–8 when the press is go to tab's modifiers with 1–9; null otherwise.</summary>
    public int? GoToTabIndex(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        return IsGoToTab(key, Keyboard.Modifiers) ? key - Key.D1 : null;
    }

    /// <summary>The key is one of the window's: a terminal lets it through to the window.</summary>
    public bool IsEverywhere(int virtualKey, ModifierKeys modifiers) =>
        IsGroupKey(virtualKey, modifiers) ||
        KeyCommands.All.Any(info => info.Place == KeyPlace.Everywhere && Matches(info.Command, virtualKey, modifiers));

    /// <summary>
    /// The press is focus group's or move tab to group's: their chords are
    /// modifiers alone with an arrow (PLAN.md 7), so <see cref="Matches(KeyCommand, int, ModifierKeys)"/>
    /// cannot say so.
    /// </summary>
    public bool IsGroupKey(int virtualKey, ModifierKeys modifiers)
    {
        Key key = KeyInterop.KeyFromVirtualKey(virtualKey);
        if (key is not (Key.Left or Key.Right or Key.Up or Key.Down))
        {
            return false;
        }

        ModifierKeys used = modifiers & KeyChord.Used;
        KeyChord move = this[KeyCommand.MoveTabToGroup];
        KeyChord focus = this[KeyCommand.FocusGroup];
        return (!move.IsNone && move.Key == Key.None && used == move.Modifiers) ||
            (!focus.IsNone && focus.Key == Key.None && used == focus.Modifiers);
    }

    /// <summary>settings.json's <c>keys</c>: the changed commands only, name → key.</summary>
    public Dictionary<string, string> Write() =>
        _changed.ToDictionary(entry => KeyCommands.Of(entry.Key).Name, entry => entry.Value.ToString());

    /// <summary>
    /// settings.json's <c>keys</c> read: an unknown name or an unreadable key is
    /// dropped; a default that meets a changed key gives way and has no key,
    /// while a changed key that breaks a rule by itself or meets another changed
    /// key goes back to its default (of two, the one higher on the page), and
    /// the other changed keys stay.
    /// </summary>
    public static KeyMap Read(IReadOnlyDictionary<string, string>? keys)
    {
        var changed = new Dictionary<KeyCommand, KeyChord>();
        foreach ((string name, string text) in keys ?? new Dictionary<string, string>())
        {
            if (KeyCommands.All.FirstOrDefault(info => string.Equals(info.Name, name, StringComparison.OrdinalIgnoreCase)) is { } info &&
                KeyChord.TryParse(text, out KeyChord chord))
            {
                changed[info.Command] = chord;
            }
        }

        return new KeyMap(Settled(changed, out _));
    }

    /// <summary>
    /// The changed keys with every rule break repaired: a default that meets a
    /// changed key gives way and has no key, while a changed key that breaks a
    /// rule by itself or meets another changed key goes back to its default (of
    /// two, the one higher on the page), and the other changed keys stay.
    /// <paramref name="dropped"/> says whether any changed key went back. Each
    /// pass takes a key away; a removed key is never put back, and a command
    /// without a key breaks no rule.
    /// </summary>
    public static IReadOnlyDictionary<KeyCommand, KeyChord> Settled(
        IReadOnlyDictionary<KeyCommand, KeyChord> changed, out bool dropped)
    {
        ArgumentNullException.ThrowIfNull(changed);
        // An entry equal to its own default is no change: the KeyMap constructor
        // drops it, and it must not count as a changed key in a clash.
        var keys = changed
            .Where(entry => entry.Value != KeyCommands.Of(entry.Key).Default)
            .ToDictionary(entry => entry.Key, entry => entry.Value);
        dropped = false;
        while (FirstBroken(keys) is { } broken)
        {
            if (broken.Other is { } other && !keys.ContainsKey(other))
            {
                keys[other] = KeyChord.None; // a default gives way to a changed key
            }
            else
            {
                _ = keys.Remove(broken.Command); // a changed key that breaks a rule: its default
                dropped = true;
            }
        }

        return keys;
    }

    /// <summary>
    /// The first rule the changed keys break, as the Settings line says it; null
    /// when every key is fine. Checked per changed command, in the page's order:
    /// never-keys, typing, then a clash with any command it would meet.
    /// </summary>
    public static string? Problem(IReadOnlyDictionary<KeyCommand, KeyChord> changed) =>
        FirstProblem(changed)?.Message;

    /// <summary><see cref="Problem"/> with the command it is about, for the page to mark its row.</summary>
    public static (KeyCommand Command, string Message)? FirstProblem(IReadOnlyDictionary<KeyCommand, KeyChord> changed) =>
        FirstBroken(changed) is { } broken ? (broken.Command, broken.Message) : null;

    /// <summary>
    /// The first rule the changed keys break: the command, its message, and the
    /// command it met when a clash broke the rule; null when every key is fine.
    /// Never-keys and typing have no other command.
    /// </summary>
    private static (KeyCommand Command, string Message, KeyCommand? Other)? FirstBroken(
        IReadOnlyDictionary<KeyCommand, KeyChord> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        var map = new KeyMap(changed);
        foreach (KeyCommandInfo info in KeyCommands.All)
        {
            if (!changed.ContainsKey(info.Command))
            {
                continue;
            }

            KeyChord chord = map[info.Command];
            if (chord.IsNone)
            {
                // No key is always allowed, and it clashes with nothing.
                continue;
            }

            if (Never(info, chord) is { } never)
            {
                return (info.Command, $"{info.Label}: {never} is never a command's key", null);
            }

            if (TakesTyping(info, chord))
            {
                return (info.Command, $"{info.Label}: needs Ctrl or Alt, or it would take typing", null);
            }

            foreach (KeyCommandInfo other in KeyCommands.All)
            {
                if (other.Command == info.Command ||
                    !(other.Place == info.Place || other.Place == KeyPlace.Everywhere || info.Place == KeyPlace.Everywhere) ||
                    Clash(map, info.Command, other.Command) is not { } key)
                {
                    continue;
                }

                string where = other.Place != info.Place && other.Place != KeyPlace.Everywhere
                    ? $" in {KeyCommands.PlaceName(other.Place)}"
                    : string.Empty;
                return (info.Command, $"{info.Label}: {key} is already {other.Label}{where}", other.Command);
            }
        }

        return null;
    }

    /// <summary>Go to tab's modifiers with 1–9; never when it has no key, or plain digits would switch tabs.</summary>
    private bool IsGoToTab(Key key, ModifierKeys modifiers) =>
        !this[KeyCommand.GoToTab].IsNone &&
        key is >= Key.D1 and <= Key.D9 && (modifiers & KeyChord.Used) == this[KeyCommand.GoToTab].Modifiers;

    /// <summary>The key two commands share, as the message names it; null when they share none.</summary>
    private static string? Clash(KeyMap map, KeyCommand one, KeyCommand two)
    {
        KeyChord a = map[one];
        KeyChord b = map[two];
        if (a.IsNone || b.IsNone)
        {
            return null;
        }

        if (one == KeyCommand.GoToTab || two == KeyCommand.GoToTab)
        {
            (KeyChord goTo, KeyChord other) = one == KeyCommand.GoToTab ? (a, b) : (b, a);
            return other.Key switch
            {
                >= Key.D1 and <= Key.D9 when other.Modifiers == goTo.Modifiers => other.ToString(),
                _ => null, // focus group's and move tab to group's go with an arrow
            };
        }

        // Focus group and move tab to group are modifiers alone with an arrow:
        // that modifier and an arrow is theirs too (review F109).
        if (one is KeyCommand.FocusGroup or KeyCommand.MoveTabToGroup || two is KeyCommand.FocusGroup or KeyCommand.MoveTabToGroup)
        {
            (KeyChord arrows, KeyChord other) = one is KeyCommand.FocusGroup or KeyCommand.MoveTabToGroup ? (a, b) : (b, a);
            if (arrows.Key == Key.None && other.Key is Key.Left or Key.Right or Key.Up or Key.Down && other.Modifiers == arrows.Modifiers)
            {
                return other.ToString();
            }
        }

        return a == b ? a.Shown : null;
    }

    private static string? Never(KeyCommandInfo info, KeyChord chord)
    {
        if (info.Command is KeyCommand.GoToTab or KeyCommand.FocusGroup or KeyCommand.MoveTabToGroup)
        {
            return chord.Key != Key.None ? chord.ToString() : null;
        }

        return chord.Key == Key.None || KeyChord.IsModifierKey(chord.Key) || chord.Key == Key.Escape ||
            (chord.Modifiers == ModifierKeys.Alt && chord.Key is Key.F4 or Key.Space) ||
            (chord.Modifiers == ModifierKeys.None && chord.Key == Key.Back)
            ? chord.ToString()
            : null;
    }

    /// <summary>
    /// A key that would type or belong to whatever has the focus: go to tab
    /// needs Ctrl or Alt; an Everywhere key may not be printable without Ctrl
    /// or Alt, nor a key without modifiers except an F key; elsewhere only a
    /// printable key without Ctrl or Alt is refused.
    /// </summary>
    private static bool TakesTyping(KeyCommandInfo info, KeyChord chord)
    {
        bool ctrlOrAlt = (chord.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0;
        if (info.Command is KeyCommand.GoToTab or KeyCommand.FocusGroup or KeyCommand.MoveTabToGroup)
        {
            return !ctrlOrAlt;
        }

        if (Printable(chord.Key) && !ctrlOrAlt)
        {
            return true;
        }

        return info.Place == KeyPlace.Everywhere && chord.Modifiers == ModifierKeys.None &&
            chord.Key is not (>= Key.F1 and <= Key.F24);
    }

    private static bool Printable(Key key) =>
        key is (>= Key.A and <= Key.Z) or (>= Key.D0 and <= Key.D9) or (>= Key.NumPad0 and <= Key.NumPad9) or
            Key.Space or Key.Multiply or Key.Add or Key.Subtract or Key.Decimal or Key.Divide or
            (>= Key.Oem1 and <= Key.OemBackslash);
}
