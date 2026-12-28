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

    /// <summary>What the first start found to import and is not yet imported.</summary>
    private static IReadOnlyList<ImportOffer> s_importOffers = [];

    /// <summary>Removes the first start's notice when an import comes before its answer.</summary>
    private static Action? s_takeBackImportNotice;

    /// <summary>On the first RDP connect with clipboard sharing, says what that means.</summary>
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

    /// <summary>The imported source is not offered again; the message names what the others still have (PLAN.md 4.3).</summary>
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
    /// The drawer's ⚙. Settings opens in the same kind of window as the connection form, and the main window takes no
    /// input meanwhile.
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
            // Settings over the connection form would stack two modals on one owner.
            BringForwardConnectionForm();
            return;
        }

        CloseDrawer();

        // Only the first open builds the window (about 400 ms). The app has one Settings dialog, so opening it from
        // another window moves it there (PLAN.md 7.2).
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
            dialog.Activated += (_, _) => content.ShowLinks(); // the user may be back from Windows' page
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
            // MoveTo already brought it over, and the page keeps its edits.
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

    /// <summary>Every window's keys, tabs and strips take the change (PLAN.md 7.2).</summary>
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
    /// The other folder's settings are in use now (PLAN.md 5). <see cref="SettingsChanged"/> has told the windows;
    /// sessions, layouts and favourites follow here, and what could not be read is reported as at a start.
    /// </summary>
    private void FollowOtherSettings()
    {
        foreach (MainWindow window in AppWindows.All)
        {
            window._drawerContent.Reload();
        }

        _ = FavouriteFolders.Shared.Reload(); // a list that cannot be read is reported where it is opened
        JumpListBuilder.RequestRefresh();
        ShowSettingsNotice();
    }

    /// <summary>Closes Settings without saving.</summary>
    private void CloseSettings(ModalDialog dialog)
    {
        if (!ReferenceEquals(_settingsDialog, dialog))
        {
            return;
        }

        _settingsDialog = null;
        _settingsContent?.ForgetPassphrase(); // the page is kept for next time, but its passphrase must not be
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

    /// <summary>The latest card from <see cref="AskToChooseLinks"/>, in any window.</summary>
    private static Question? s_chooseLinksQuestion;

    /// <summary>
    /// With Settings closed, its line and button are out of sight, so a card says that Windows does not open
    /// <c>ssh://</c> links here yet (PLAN.md 3.17).
    /// </summary>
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

    private void ChooseLinksInWindows() =>
        Faults.Watch(ChooseLinksInWindowsAsync(), "opening Windows' page", this);

    private async Task ChooseLinksInWindowsAsync()
    {
        if (!await LinkRegistration.OpenWindowsPageAsync().ConfigureAwait(true))
        {
            AskNotice(LinkRegistration.NoWindowsPage, "OK", () => { });
        }
    }

    private void AboutMenu_Click(object sender, RoutedEventArgs e) => OpenAbout();

    private void SettingsMenu_Click(object sender, RoutedEventArgs e) => OpenSettings();

    /// <summary>Unlike Settings, the About box leaves the main window taking input (PLAN.md 7).</summary>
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

    /// <summary>Shows the third-party notices in About's window, made wider for their 78-character lines.</summary>
    private static void ShowLicences(ModalDialog dialog, AboutPage about)
    {
        double width = dialog.Width;
        var page = new NoticesPage();
        void Back()
        {
            dialog.PageBackRequested -= Back;
            dialog.ShowForm();
            dialog.SetWidth(width);
            _ = dialog.Dispatcher.BeginInvoke(DispatcherPriority.Background, about.FocusLicences); // later, after WPF has moved the focus off the removed page
        }

        page.BackRequested += Back;
        dialog.PageBackRequested += Back;
        dialog.SetWidth(680); // widen first, so the long text is laid out only once
        dialog.ShowPage(page, "licences");
    }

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

    /// <summary>Shows the connected tab's live forwards over that tab.</summary>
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

    /// <summary>Closes the sheet, shows any result, and reopens the drawer.</summary>
    private void FinishSheet(Overlay sheet, SheetResult? result)
    {
        // The tab's terminal must not grab the keyboard before the drawer or message takes it, or the drawer would be
        // open but not respond.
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
    /// The one modal message dialog (DESIGNGUIDE.md 4). Every button closes it; Escape and × count as the cancel button
    /// (null when there is none).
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

    private void OnOverlayClosed()
    {
        if (!_openingOverlay && WindowState != WindowState.Minimized && IsActive)
        {
            _active?.RefreshFocus();
        }
    }

    /// <summary>Why an overlay closed, put where UI Automation always sees it: a test's timeout names it.</summary>
    private void RememberCloseReason(Overlay overlay) =>
        AutomationProperties.SetHelpText(DrawerButton, overlay.LastCloseReason);
}
