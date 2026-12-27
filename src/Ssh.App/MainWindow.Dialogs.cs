using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Ssh.App;

// What opens over the tabs: settings, about, import, export, forwards and messages, and the card that
// leads to Windows' page for ssh:// links.
public partial class MainWindow
{
    private SettingsPage? _settingsContent;
    private ImportSheet? _importContent;
    private ExportSheet? _exportContent;

    /// <summary>What the first start found to import and was not imported yet, for this run of the app.</summary>
    private static IReadOnlyList<ImportOffer> s_importOffers = [];

    /// <summary>Takes the first start's notice away while it still waits or stands there: an import came before its answer.</summary>
    private static Action? s_takeBackImportNotice;

    // -------------------------------------------------- settings, import, export

    /// <summary>The first RDP connect with clipboard sharing says what that means.</summary>
    public void NoticeRdpClipboard(string host, SessionView tab)
    {
        WindowPlacement? saved = WindowPlacement.Load();
        _rdpClipboardNoticed = saved?.RdpClipboardNoticed ?? _rdpClipboardNoticed;
        if (_rdpClipboardNoticed)
        {
            return;
        }

        _rdpClipboardNoticed = true;
        try
        {
            WindowPlacement.Change(current =>
                (current ?? (OnSessionPlace ? WindowPlacement.Centered(SystemParameters.WorkArea) : NormalPlacement)) with { RdpClipboardNoticed = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The notice is not worth failing the connect for.
        }

        AskNotice(
            $"clipboard shared with {host} · the remote desktop can read what you copy",
            "OK",
            () => { },
            near: tab);
    }



    private void EnsureImport()
    {
        if (_importSheet is not null)
        {
            return;
        }

        var content = new ImportSheet();
        var sheet = new Overlay(this, ContentArea, content, OverlayKind.Sheet) { Shortcuts = HandleFormKey };
        sheet.CancelRequested += content.Cancel;
        sheet.Closed += OnOverlayClosed;
        sheet.Closed += ShowCurrentQuestion;
        sheet.Closed += () => RememberCloseReason(sheet);
        content.Done += () => FinishSheet(sheet, content.Result is { } result ? WithOffersLeft(result, content.Source) : null);
        _importContent = content;
        _importSheet = sheet;
    }

    /// <summary>After an import its source is offered no more, and the message names what the others still have (PLAN.md 4.3).</summary>
    private static SheetResult WithOffersLeft(SheetResult result, ImportSource imported)
    {
        s_takeBackImportNotice?.Invoke();
        s_takeBackImportNotice = null;
        s_importOffers = [.. s_importOffers.Where(offer => offer.Source != imported)];
        if (s_importOffers.Count == 0)
        {
            return result;
        }

        string left = $"also found: {string.Join(" · ", s_importOffers.Select(offer => offer.Text))}";
        return result with { Text = result.Text.Length > 0 ? $"{result.Text}\n{left}" : left };
    }

    private void EnsureExport()
    {
        if (_exportSheet is not null)
        {
            return;
        }

        var content = new ExportSheet();
        var sheet = new Overlay(this, ContentArea, content, OverlayKind.Sheet) { Shortcuts = HandleFormKey };
        sheet.CancelRequested += content.Cancel;
        sheet.Closed += OnOverlayClosed;
        sheet.Closed += ShowCurrentQuestion;
        sheet.Closed += () => RememberCloseReason(sheet);
        content.Done += () => FinishSheet(sheet, content.Result);
        _exportContent = content;
        _exportSheet = sheet;
    }

    /// <summary>
    /// The drawer's ⚙: Settings in the same modal window as the connection form
    /// (spec 6 and 10), the main window taking no input while it shows.
    /// </summary>
    private void OpenSettings(int? page = null)
    {
        LeaveFullScreen();
        if (_settingsCache is { IsSuspended: true, Owner: MainWindow asking })
        {
            asking.BringForward(); // Settings waits there for the answer to its question
            return;
        }

        if (_settingsDialog is { } already)
        {
            if (page is int shown)
            {
                _settingsContent?.ShowPageAt(shown);
            }

            already.Activate();
            return;
        }

        if (!CanOpenDialog())
        {
            // The connection form is up: Settings over it would stack two
            // modals on one owner (vetting J-2); bring the form forward instead.
            BringForwardConnectionForm();
            return;
        }

        CloseDrawer();

        // Only the first open builds the window and page (about 400 ms of window
        // creation and layout, 2026-12-10); later opens show the hidden pair.
        // Settings is one dialog for the whole app (PLAN.md 7.2): opening it from
        // another window moves it there.
        ModalDialog dialog;
        SettingsPage content;
        bool movedWhileShown = false;
        if (_settingsCache is { } cached && _settingsCachePage is { } cachedPage)
        {
            dialog = cached;
            content = cachedPage;
            if (!ReferenceEquals(dialog.Owner, this))
            {
                bool wasShown = dialog.IsVisible;
                if (dialog.Owner is MainWindow previous)
                {
                    previous._settingsDialog = null;
                    previous._settingsContent = null;
                }

                dialog.MoveTo(this);
                movedWhileShown = wasShown;
            }
        }
        else
        {
            content = new SettingsPage();
            content.Saved += (before, after) => SettingsChanged(before, after);
            dialog = new ModalDialog(this, content, "settings", "SettingsDialog");
            content.Host = dialog;
            dialog.Activated += (_, _) => content.ShowLinks(); // back from Windows' page, perhaps
            dialog.Width = FormMetrics.Width + SettingsPage.CategoriesWidth + SettingsPage.CategoriesGap;
            content.CloseRequested += dialog.RequestCancel;
            dialog.Cancelled += () => (dialog.Owner as MainWindow)?.CloseSettings(dialog);
            content.LinksNotChosen += () => (dialog.Owner as MainWindow)?.AskToChooseLinks();
            content.Asks += question => (dialog.Owner as MainWindow)?.Ask(question);
            content.OtherSettingsTaken += () => (dialog.Owner as MainWindow)?.FollowOtherSettings();
            _settingsCache = dialog;
            _settingsCachePage = content;
        }

        _settingsDialog = dialog;
        _settingsContent = content;
        if (movedWhileShown)
        {
            // The page keeps its edits; MoveTo brought the shown dialog over.
            if (page is int shown)
            {
                content.ShowPageAt(shown);
            }

            dialog.Activate();
            return;
        }

        dialog.ShowOver();
        content.Open(page);
    }

    /// <summary>Settings were saved: every window's keys, tabs and strips take the change (PLAN.md 7.2).</summary>
    internal static void SettingsChanged(AppSettings before, AppSettings after)
    {
        if (!string.Equals(before.InterfaceFont, after.InterfaceFont, StringComparison.Ordinal))
        {
            after.ApplyInterfaceFont();
        }

        if (!string.Equals(before.TabFont, after.TabFont, StringComparison.Ordinal) ||
            before.TabFontWidth != after.TabFontWidth)
        {
            after.ApplyTabFont();
        }

        if (before.WindowColours != after.WindowColours || before.Theme != after.Theme)
        {
            after.ApplyTheme();
        }

        if (before.UpdatesEvery() != after.UpdatesEvery())
        {
            ScheduleUpdateCheck();
        }

        foreach (MainWindow window in AppWindows.All)
        {
            window.ShowKeys();
            foreach (IAppTab tab in window.Tabs)
            {
                tab.SettingsChanged(before, after);
            }

            window.RequestStripLayout();
        }
    }

    /// <summary>
    /// The settings of the other folder are in use now (PLAN.md 5). <see cref="SettingsChanged"/> has told every window of
    /// the settings; the sessions, layouts and favourites follow here, and what could not be read is said as at a start.
    /// </summary>
    private void FollowOtherSettings()
    {
        foreach (MainWindow window in AppWindows.All)
        {
            window._drawerContent.Reload();
        }

        _ = FavouriteFolders.Shared.Reload(); // a list that cannot be read is said where it is opened
        JumpListBuilder.RequestRefresh();
        ShowSettingsNotice();
    }

    /// <summary>Closes Settings without saving; the keyboard goes back to the active terminal.</summary>
    private void CloseSettings(ModalDialog dialog)
    {
        if (!ReferenceEquals(_settingsDialog, dialog))
        {
            return;
        }

        _settingsDialog = null;
        _settingsContent?.ForgetPassphrase(); // the page is kept: its passphrase is not (review F056)
        if (_settingsContent?.Asked is { } asked)
        {
            RemoveQuestion(asked);
        }

        _settingsContent = null;
        DropLinksQuestionIfUntrue(); // before the card can come back
        dialog.HideForm();
        if (WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    /// <summary>The last card of <see cref="AskToChooseLinks"/>, in whichever window it is.</summary>
    private static Question? s_chooseLinksQuestion;

    /// <summary>Settings is closed, and the line and button in it are out of sight: the card says that Windows does not open <c>ssh://</c> links here yet (PLAN.md 3.17).</summary>
    private void AskToChooseLinks()
    {
        s_chooseLinksQuestion = new Question
        {
            Text = "Windows does not open ssh:// links with GlitchPipe yet",
            Action = "Choose in Windows…",
            ButtonsBelow = true,
            OnYes = ChooseLinksInWindows,
        };
        _ = Ask(s_chooseLinksQuestion);
    }

    /// <summary>Takes that card away once Windows opens the links here, or this exe is no longer offered for them.</summary>
    private static void DropLinksQuestionIfUntrue()
    {
        if (s_chooseLinksQuestion is not { } asked || (LinkRegistration.IsThisExe(LinkRegistration.Exe()) && !LinkRegistration.IsChosen()))
        {
            return;
        }

        s_chooseLinksQuestion = null;
        foreach (MainWindow window in AppWindows.All)
        {
            window.RemoveQuestion(asked, keepsKeyboard: true);
        }
    }

    private async void ChooseLinksInWindows()
    {
        if (!await LinkRegistration.OpenWindowsPageAsync().ConfigureAwait(true))
        {
            AskNotice(LinkRegistration.NoWindowsPage, "OK", () => { });
        }
    }

    private void AboutMenu_Click(object sender, RoutedEventArgs e) => OpenAbout();

    private void SettingsMenu_Click(object sender, RoutedEventArgs e) => OpenSettings();

    /// <summary>
    /// The tab menu's About: the box in the same window as Settings, but it
    /// leaves the main window taking input (PLAN.md 7, the tab menu).
    /// </summary>
    private void OpenAbout()
    {
        if (_aboutDialog is { } already)
        {
            already.Activate();
            return;
        }

        var content = new AboutPage();
        var dialog = new ModalDialog(this, content, "about", "AboutDialog", blocksOwner: false);
        dialog.Width = 440;
        content.CloseRequested += dialog.RequestCancel;
        content.UpdateRequested += () =>
        {
            if (_updateReady is null && _updateResult is UpdateResult.NotOffered { Kind: NotOfferedKind.Available, Tag: { } tag })
            {
                _ = RunUpdateCheckAsync(tag);
                return;
            }

            CloseAbout(dialog);
            OpenUpdateCard();
        };
        content.LicencesRequested += () => ShowLicences(dialog, content);
        dialog.Cancelled += () => CloseAbout(dialog);
        _aboutDialog = dialog;
        _aboutContent = content;
        SetAboutVersionNote(_updateResult, _updateChecking);
        dialog.ShowOver();
        _ = RunUpdateCheckAsync();
    }

    /// <summary>The notices of the parts others made, in About's window; wider, as their lines are 78 characters.</summary>
    private static void ShowLicences(ModalDialog dialog, AboutPage about)
    {
        double width = dialog.Width;
        var page = new NoticesPage();
        void Back()
        {
            dialog.PageBackRequested -= Back;
            dialog.ShowForm();
            dialog.SetWidth(width);
            _ = dialog.Dispatcher.BeginInvoke(DispatcherPriority.Background, about.FocusLicences); // after WPF has moved it off the page that went
        }

        page.BackRequested += Back;
        dialog.PageBackRequested += Back;
        dialog.SetWidth(680); // first: the long text is then laid out once
        dialog.ShowPage(page, "licences");
    }

    /// <summary>Closes About; the keyboard goes back to the active tab.</summary>
    private void CloseAbout(ModalDialog dialog)
    {
        if (!ReferenceEquals(_aboutDialog, dialog))
        {
            return;
        }

        _aboutDialog = null;
        _aboutContent = null;
        dialog.CloseForm();
        if (WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    /// <summary>The tab menu's Forwards…: the connected tab's live set, over that tab.</summary>
    private void OpenForwards(SessionView view)
    {
        _openingOverlay = true;
        try
        {
            _forwardsCard?.Close();
            var content = new ForwardsCard(view.LiveForwards)
            {
                Width = FormMetrics.Width,
            };
            var card = new Overlay(this, ContentArea, content, OverlayKind.Card) { Shortcuts = HandleFormKey };
            card.Closed += OnOverlayClosed;
            card.Closed += ShowCurrentQuestion;
            card.Closed += () => RememberCloseReason(card);
            card.Closed += () =>
            {
                content.Detach();
                if (ReferenceEquals(_forwardsCard, card))
                {
                    _forwardsCard = null;
                }
            };
            content.CloseRequested += () => card.Close();
            _forwardsCard = card;
            card.Open();
            content.Open();
        }
        finally
        {
            _openingOverlay = false;
        }
    }

    private void OpenImport() => OpenImport(null);

    private void OpenImport(ImportSource? source)
    {
        _openingOverlay = true;
        try
        {
            CloseDrawer();
            EnsureImport();
            _importContent!.Start(source ?? (s_importOffers.Count > 0 ? s_importOffers[0].Source : ImportSource.SshConfig));
            _importSheet!.Open();
        }
        finally
        {
            _openingOverlay = false;
        }
    }

    private void OpenExport()
    {
        _openingOverlay = true;
        try
        {
            CloseDrawer();
            EnsureExport();
            _exportContent!.Start();
            _exportSheet!.Open();
        }
        finally
        {
            _openingOverlay = false;
        }
    }

    /// <summary>A sheet closed: back to its place in the drawer, with what it did.</summary>
    private void FinishSheet(Overlay sheet, SheetResult? result)
    {
        // The drawer (or the result's message) takes the keyboard from here:
        // the tab's terminal must not grab it in between, or the drawer would
        // be open but unresponsive.
        _openingOverlay = true;
        try
        {
            sheet.Close();
        }
        finally
        {
            _openingOverlay = false;
        }

        if (result is null)
        {
            ReopenDrawer();
            return;
        }

        var openFolder = new MessageButton("_Open Folder", "MessageOpenFolder");
        var ok = new MessageButton("OK", "MessageOk", IsDefault: true, IsCancel: true);
        ShowMessage(result.Title, MessageIcon.Info, result.Heading, result.Text, result.File is null ? [ok] : [openFolder, ok], choice =>
        {
            if (ReferenceEquals(choice, openFolder) && result.File is { } file)
            {
                ExplorerOpener.SelectFile(file);
            }

            ReopenDrawer();
        });
    }

    /// <summary>
    /// The one modal dialog with a message page (DESIGNGUIDE.md 4); every
    /// button closes it, and Escape and × count as the cancel button (null
    /// when there is none).
    /// </summary>
    internal void ShowMessage(string title, MessageIcon icon, string heading, string text, IReadOnlyList<MessageButton> buttons, Action<MessageButton?> closed)
    {
        ArgumentNullException.ThrowIfNull(buttons);
        ArgumentNullException.ThrowIfNull(closed);
        var page = new MessagePage("Message", icon, heading, text, buttons);
        var dialog = new ModalDialog(this, page, title, "MessageDialog") { Width = 480 };
        bool answered = false;
        void Answer(MessageButton? choice)
        {
            if (answered)
            {
                return;
            }

            answered = true;
            dialog.CloseForm();
            closed(choice);
        }

        page.Chosen += Answer;
        dialog.Cancelled += () => Answer(buttons.FirstOrDefault(button => button.IsCancel));
        dialog.ShowOver();
    }

    /// <summary>The keyboard goes back to the tab when a card or sheet closes.</summary>
    private void OnOverlayClosed()
    {
        if (!_openingOverlay && WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    /// <summary>Why an overlay closed, on a control UI Automation always sees: a test's timeout names it.</summary>
    private void RememberCloseReason(Overlay overlay) =>
        AutomationProperties.SetHelpText(DrawerButton, overlay.LastCloseReason);
}
