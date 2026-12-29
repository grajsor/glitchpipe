namespace Ssh.App;

/// <summary>What the tab menu's rules look at. Without a terminal or desktop tab, all that is about one is false.</summary>
internal sealed record TabMenuState
{
    /// <summary>≡ or the title bar, which also have what acts on the window. A key counts as ≡.</summary>
    public bool Button { get; init; }

    public bool FileTab { get; init; }

    /// <summary>A terminal or desktop tab.</summary>
    public bool Tab { get; init; }

    public bool Rdp { get; init; }

    public bool Local { get; init; }

    public bool Connected { get; init; }

    public bool Connecting { get; init; }

    public bool HasConnected { get; init; }

    public bool HasShell { get; init; }

    public bool Terminal { get; init; }

    public bool Selection { get; init; }

    public bool CanScroll { get; init; }

    public bool CanShareShell { get; init; }

    public bool HasForwards { get; init; }

    /// <summary>For a tab on another's connection, the words that name the forwards' owner.</summary>
    public string? ForwardsOwner { get; init; }

    public bool CanInstallKey { get; init; }

    public bool OffersToSavePassword { get; init; }

    public bool CanReconnect { get; init; }

    public bool AsksRdpLogin { get; init; }

    public bool AsksInTerminal { get; init; }

    public bool FormShown { get; init; }

    public bool Logging { get; init; }

    public bool LeftOut { get; init; }

    public bool SendsToAll { get; init; }

    public bool SeveralGroups { get; init; }

    public bool AnyToReconnect { get; init; }

    public bool AnySaveable { get; init; }

    public bool OtherTabs { get; init; }

    public bool QuestionOpen { get; init; }

    public bool Ssh => Tab && !Rdp;

    public bool SshNotLocal => Ssh && !Local;

    /// <summary>The items for all tabs: a file tab has them on ≡ only (PLAN.md 7.1).</summary>
    public bool AllTabs => Tab || (FileTab && Button);

    public string? WithoutShell => HasShell ? null : Local ? "the program has ended" : Connected ? "this account has no shell" : "not connected";
}

/// <summary>One item of the tab menu, by its automation id.</summary>
internal sealed record TabMenuRule(string Id, Func<TabMenuState, bool> Shown)
{
    /// <summary>The command whose key the item shows. Those in MainWindow's MenuCommands run only while the item would (PLAN.md 5).</summary>
    public KeyCommand? Key { get; init; }

    /// <summary>Why the item is greyed, for its tooltip; null when it can be used.</summary>
    public Func<TabMenuState, string?>? Held { get; init; }

    public Func<TabMenuState, bool>? Ticked { get; init; }

    public bool CanRun(TabMenuState state) => Shown(state) && Held?.Invoke(state) is null;
}

/// <summary>When each item of the tab menu shows and can be used, for the menu, the keys of its own commands and the list of commands (PLAN.md 7).</summary>
internal static class TabMenuRules
{
    private const string AnswerFirst = "answer the question first";
    private const string WholeScreen = "a program has the whole screen";

    public static readonly TabMenuRule[] All =
    [
        new("TabMenuCopy", s => s.Ssh) { Key = KeyCommand.Copy, Held = s => s.Selection ? null : "nothing selected" },
        new("TabMenuPaste", s => s.Ssh) { Key = KeyCommand.Paste, Held = s => (s.HasShell || s.AsksInTerminal) && s.Terminal ? null : s.WithoutShell ?? "not connected" },
        new("TabMenuSelectAll", s => s.Ssh && s.Terminal) { Key = KeyCommand.SelectAll },
        new("TabMenuMarkText", s => s.Ssh && s.Terminal) { Key = KeyCommand.MarkText },
        new("TabMenuFind", s => s.Ssh && s.Terminal) { Key = KeyCommand.Find },
        new("TabMenuFiles", s => s.SshNotLocal) { Key = KeyCommand.Files, Held = s => s.CanShareShell && s.Terminal ? null : "not connected" },
        new("TabMenuForwards", s => s.SshNotLocal) { Key = KeyCommand.Forwards, Held = s => s.HasForwards ? null : s.ForwardsOwner ?? "not connected" },
        new("TabMenuSendCommand", s => s.Ssh) { Key = KeyCommand.SendCommand, Held = s => s.WithoutShell },
        new("TabMenuInstallKey", s => s.SshNotLocal) { Held = s => s.CanInstallKey ? null : s.WithoutShell ?? "not connected" },
        new("TabMenuSavePassword", s => s.OffersToSavePassword),
        new("TabMenuDuplicate", s => s.Tab) { Key = KeyCommand.DuplicateTab },
        new("TabMenuReconnect", s => s.Tab && !s.Local)
        {
            Held = s => s.CanReconnect ? null
                : s.Connecting ? "it is connecting"
                : s.AsksRdpLogin ? "it asks for its login"
                : s.FormShown ? "its form is open"
                : "not now",
        },
        new("TabMenuEditSession", s => s.Tab) { Key = KeyCommand.EditSession, Held = s => s.Connecting && !s.HasConnected ? "it is connecting" : null },
        new("TabMenuFullScreen", s => s.Rdp && s.Connected) { Key = KeyCommand.FullScreen },
        new("TabMenuClose", s => s.Tab || s.FileTab) { Key = KeyCommand.CloseTab },
        new("TabMenuTerminal", s => s.Ssh),
        new("TabMenuLog", s => s.Ssh) { Key = KeyCommand.LogToFile, Held = s => s.WithoutShell, Ticked = s => s.Logging },
        new("TabMenuScrollUp", s => s.Ssh && s.Terminal) { Key = KeyCommand.ScrollPageUp, Held = s => s.CanScroll ? null : WholeScreen },
        new("TabMenuScrollDown", s => s.Ssh && s.Terminal) { Key = KeyCommand.ScrollPageDown, Held = s => s.CanScroll ? null : WholeScreen },
        new("TabMenuReset", s => s.Ssh && s.Terminal) { Key = KeyCommand.ResetTerminal },
        new("TabMenuAllTabs", s => s.AllTabs),
        new("TabMenuSendInput", s => s.SshNotLocal) { Key = KeyCommand.InputToAllTabs, Held = s => s.WithoutShell, Ticked = s => s.SendsToAll },
        new("TabMenuLeaveOut", s => s.SshNotLocal)
        {
            Held = s => s.WithoutShell ?? (s.SendsToAll ? null : "not sending to all tabs"),
            Ticked = s => s.LeftOut,
        },
        new("TabMenuReconnectAll", s => s.AllTabs) { Held = s => s.AnyToReconnect ? null : "nothing to reconnect" },
        new("TabMenuJoin", s => s.AllTabs) { Key = KeyCommand.JoinAllTabs, Held = s => s.SeveralGroups ? null : "already together" },
        new("TabMenuArrange", s => s.AllTabs) { Key = KeyCommand.ArrangeTabs },
        new("TabMenuLayouts", s => s.Tab || s.Button),
        new("TabMenuSaveLayout", s => s.Tab || s.Button) { Held = s => s.AnySaveable ? null : "no tab can be saved" },
        new("TabMenuSessions", s => s.Button),
        new("TabMenuSearchCommands", s => s.Button) { Key = KeyCommand.SearchCommands, Held = s => s.QuestionOpen ? AnswerFirst : null },
        new("TabMenuGoToTab", s => s.Button)
        {
            Key = KeyCommand.TabList,
            Held = s => !s.OtherTabs ? "no other tab is open" : s.QuestionOpen ? AnswerFirst : null,
        },
        new("TabMenuNewWindow", s => s.Button) { Key = KeyCommand.NewWindow },
        new("TabMenuReopenClosed", s => s.Button) { Key = KeyCommand.ReopenClosed }, // greyed in FillReopenItems, by what it lists
        new("TabMenuSettings", s => s.Button) { Key = KeyCommand.Settings },
        new("TabMenuAbout", s => s.Button),
        new("TabMenuExit", s => s.Button),
    ];

    /// <summary>The item with that key, null for a command that is not in the menu.</summary>
    public static TabMenuRule? Of(KeyCommand command) => Array.Find(All, rule => rule.Key == command);
}
