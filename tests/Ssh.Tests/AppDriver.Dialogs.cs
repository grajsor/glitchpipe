using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

// The driver: the form, file dialogs, the certificate question and connecting.
internal sealed partial class AppDriver
{
    private static readonly HashSet<string> FormElementIds =
    [
        "AdvancedButton", "AuthCombo", "CancelDialogButton", "CompressionCombo", "ConnectButton",
        "EnvironmentField", "FontCombo", "EditForwardsButton", "FormFolder", "FormName", "FormTitle", "KeepAliveField",
        "LoginCommandsField", "KeyPathField", "MessageLine", "OwnWindowCheck", "PasswordField", "PortField", "ProtocolCombo", "ProxyField",
        "SaveSessionButton", "StartupCheck", "TargetField", "TerminalCombo", "UserField", "UserModeCombo", "X11Field",
        "HostKeyState", "HostKeyStateRow", "ForgetHostKeysButton",
    ];

    /// <summary>A test may only touch a form element while its dialog is open; nothing opens it implicitly.</summary>
    private void GuardFormElement(string automationId)
    {
        if (FormElementIds.Contains(automationId) && Find("ConnectDialog") is null)
        {
            throw new InvalidOperationException($"{automationId}: the connection dialog is not open");
        }
    }

    /// <summary>The user's route to a new connection: + then the drawer's New Session when there are sessions.</summary>
    public async Task OpenNewConnectionAsync()
    {
        Invoke("NewTabButton");
        if (IsShown("SessionDrawer"))
        {
            await WaitAsync(() => IsShown("DrawerNewSession"), TimeSpan.FromSeconds(5), "the drawer's New Session");
            Invoke("DrawerNewSession");
        }

        await WaitAsync(() => Find("ConnectDialog") is not null, TimeSpan.FromSeconds(10), "the connection dialog");
    }

    /// <summary>The status line's Edit Session… opens the dialog for an ended tab.</summary>
    public async Task EditSessionAsync()
    {
        Invoke("StatusEditSession");
        await WaitAsync(() => Find("ConnectDialog") is not null, TimeSpan.FromSeconds(10), "the dialog from Edit Session");
    }

    /// <summary>How many connection-dialog top-level windows exist.</summary>
    public int ConnectDialogCount()
    {
        int count = 0;
        foreach (IntPtr hwnd in TopLevelWindows())
        {
            try
            {
                if (AutomationElement.FromHandle(hwnd).Current.AutomationId == "ConnectDialog")
                {
                    count++;
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
            {
                // closed while counting
            }
        }

        return count;
    }

    public void SelectAuth(string name)
    {
        SelectCombo("AuthCombo", name);
    }

    /// <summary>The app's native MessageBox, if one is open.</summary>
    public AutomationElement? Dialog()
    {
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id),
            new PropertyCondition(AutomationElement.ClassNameProperty, "#32770"));
        Query();
        IntPtr[] tops = TopLevelWindows();
        if (tops.Length > 1)
        {
            foreach (IntPtr top in tops)
            {
                if (top == MainWindowHandle)
                {
                    continue;
                }

                Query();
                try
                {
                    AutomationElement window = AutomationElement.FromHandle(top);
                    if (window.Current.ClassName == "#32770")
                    {
                        return window;
                    }
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
                {
                    // The window closed between enumeration and the handle query.
                }
            }
        }

        Query();
        return AutomationElement.RootElement.FindFirst(TreeScope.Children, condition)
            ?? LiveWindow().FindFirst(TreeScope.Descendants, condition);
    }

    /// <summary>
    /// Fails when any visible top-level window of the app lies above the
    /// dialog: a sheet's or card's popup must stay behind a system dialog, not
    /// over it. Walks the z-order from the dialog upward and names the window
    /// that wins.
    /// </summary>
    public async Task AssertDialogOnTopAsync(AutomationElement dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        await Task.Delay(150); // the dialog's title bar and owner settle after it appears
        IntPtr hwnd = new(dialog.Current.NativeWindowHandle);
        uint mine = (uint)_process.Id;
        var above = new List<string>();
        for (IntPtr walk = GetWindow(hwnd, GwHwndPrev); walk != IntPtr.Zero; walk = GetWindow(walk, GwHwndPrev))
        {
            if (!IsWindowVisibleNative(walk))
            {
                continue;
            }

            _ = GetWindowThreadProcessId(walk, out uint process);
            if (process == mine)
            {
                above.Add(DescribeWindow(walk));
            }
        }

        Assert.AreEqual(
            0,
            above.Count,
            $"the system dialog {DescribeWindow(hwnd)} is not the app's topmost window; above it: {string.Join(", ", above)}");
    }

    public async Task<AutomationElement> WaitDialogAsync(TimeSpan timeout)
    {
        AutomationElement? dialog = null;
        try
        {
            await WaitAsync(() => (dialog = Dialog()) is not null, timeout, "a dialog");
        }
        catch (TimeoutException ex)
        {
            string windows = string.Join("; ", AutomationElement.RootElement
                .FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id))
                .Cast<AutomationElement>()
                .Select(w => $"{w.Current.ClassName} '{w.Current.Name}'"));
            throw new TimeoutException($"{ex.Message}; the app's windows: {windows}", ex);
        }

        return dialog!;
    }

    public static string DialogText(AutomationElement dialog) => string.Join(
        ' ',
        dialog.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .Select(e => e.Current.Name));

    public static AutomationElement DialogButton(AutomationElement dialog, string name) =>
        dialog.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, name)))
        ?? throw new InvalidOperationException(
            $"dialog button {name} not found in '{dialog.Current.Name}'; it has: " +
            string.Join(", ", dialog.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>().Select(button => $"'{button.Current.Name}'")) +
            $"; text: {DialogText(dialog)}");

    /// <summary>
    /// Sets the form's forwards the way a user does: Show Advanced if needed,
    /// the editor, Remove every existing row, add each line, Done. Throws with
    /// ForwardError's text when an Add is refused.
    /// </summary>
    public async Task SetFormForwardsAsync(params string[] lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        GuardFormElement("EditForwardsButton");
        if (Find("EditForwardsButton") is null)
        {
            Invoke("AdvancedButton");
            await WaitAsync(() => IsShown("EditForwardsButton"), TimeSpan.FromSeconds(10), "the advanced options");
        }

        Invoke("EditForwardsButton");
        await WaitAsync(() => Find("ForwardRows") is not null, TimeSpan.FromSeconds(10), "the forwards editor");

        while (CardRowCount() > 0)
        {
            int before = CardRowCount();
            AutomationElement remove = Get("ForwardRows").FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "ForwardRemove"))
                ?? throw new InvalidOperationException("every row has its Remove");
            ((InvokePattern)remove.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            await WaitAsync(() => CardRowCount() < before, TimeSpan.FromSeconds(10), "the removed row");
        }

        foreach (string line in lines)
        {
            int before = CardRowCount();
            SetValue("ForwardLineField", line);
            Invoke("ForwardAdd");
            try
            {
                await WaitAsync(() => CardRowCount() == before + 1, TimeSpan.FromSeconds(10), $"the row for {line}");
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException(Text("ForwardError"));
            }
        }

        Invoke("ForwardDone");
        await WaitAsync(() => Find("ForwardRows") is null, TimeSpan.FromSeconds(10), "the form back after Done");
        await WaitAsync(() => FormForwardRows().Length == lines.Length, TimeSpan.FromSeconds(10), "the form's rows");
    }

    /// <summary>The form's forward rows, in order.</summary>
    public AutomationElement[] FormForwardRows() =>
        [.. Get("FormForwardsList").FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "FormForwardRow"))
            .Cast<AutomationElement>()];

    /// <summary>The card's rows, in order; empty while the card is not shown.</summary>
    public AutomationElement[] CardRows() =>
        Find("ForwardRows") is { } list
            ? [.. list.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "ForwardRow"))
                .Cast<AutomationElement>()]
            : [];

    private int CardRowCount() => CardRows().Length;

    /// <summary>
    /// Fills the connect row and presses Connect. Returns the status line once it settles.
    /// </summary>
    public async Task<string> ConnectAsync(string target, string? password = null, string? keyPath = null, bool expectConnected = true)
    {
        SetValue("TargetField", target);
        if (password is not null)
        {
            SelectAuth("password");
            SetValue("PasswordField", password);
        }
        else
        {
            SelectAuth("key");
            await PickKeyAsync(keyPath!);
        }

        return await PressConnectAsync(expectConnected, target);
    }

    /// <summary>
    /// Picks a key file the way a user does: Browse… opens the Windows file
    /// dialog, the path goes into its file name box, Open.
    /// </summary>
    public async Task PickKeyAsync(string path, string browseButton = "BrowseKeyButton")
    {
        Invoke(browseButton);
        AutomationElement dialog = await WaitDialogAsync(TimeSpan.FromSeconds(10));
        await AssertDialogOnTopAsync(dialog);
        AutomationElement name = dialog.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "1148")))
            ?? throw new InvalidOperationException("the file dialog has no file name box");
        await TypeFileNameAsync(name, path);
        await CommitDialogAsync(name);
        await WaitAsync(() => Dialog() is null, TimeSpan.FromSeconds(10), "the file dialog to close");

        string shown = browseButton == "ImportBrowseButton" ? Text("ImportPathText") : ComboSelection("KeyPathField");
        Assert.AreEqual(path, shown, $"the app shows '{shown}' after picking '{path}'");
    }

    /// <summary>
    /// Saves to a file the way a user does: <paramref name="button"/> opens the
    /// Windows Save dialog, the path goes into its file name box, Save.
    /// </summary>
    public async Task SaveAsAsync(string path, string button)
    {
        string directory = Path.GetDirectoryName(path) ?? Directory_;
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string fixtureOut = Path.Combine(FixtureHost.RepoRoot, "tests", "sshd", "out");
        string[] watched = [directory, documents, fixtureOut];
        Dictionary<string, FileStamp> before = SnapshotFiles(watched);
        Invoke(button);
        AutomationElement dialog = await WaitDialogAsync(TimeSpan.FromSeconds(10));
        await AssertDialogOnTopAsync(dialog);
        AutomationElement name = await FileNameBoxAsync(dialog, "1001");
        await TypeFileNameAsync(name, path);
        string folder = DialogFolder(dialog);
        await CommitDialogAsync(name);

        // A dialog that keeps its own default name, or ignores the typed name,
        // must fail here naming what it did save instead. The app writes the
        // file after the dialog closes, so wait for it.
        try
        {
            await WaitAsync(() => Dialog() is null, TimeSpan.FromSeconds(10), "the save dialog to close");
            await WaitAsync(() => File.Exists(path), TimeSpan.FromSeconds(10), $"the save dialog to save '{path}'");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message}{WhereSaved(before, watched, folder)}", ex);
        }
    }

    /// <summary>
    /// Puts <paramref name="path"/> into a file dialog's name box the way a
    /// user does: select all, then one posted <c>WM_CHAR</c> per character.
    /// Typing raises the edit notifications that update the dialog's own copy
    /// of the name; setting the value through UI Automation does not do that
    /// on the build VM's Windows 11 26300, which saved its default name
    /// instead (2026-11-29).
    /// </summary>
    private static async Task TypeFileNameAsync(AutomationElement nameBox, string path)
    {
        IntPtr edit = EditWindowOf(nameBox);
        var value = (ValuePattern)nameBox.GetCurrentPattern(ValuePattern.Pattern);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            _ = PostMessage(edit, EmSelectAll, 0, -1);
            await Task.Delay(30);
            // At a person's pace: since the build VM's 2026-12-01 update the
            // dialog's autocomplete, which pops up as the path is typed, drops
            // characters posted all at once.
            foreach (char character in path)
            {
                if (!PostMessage(edit, WmChar, (nint)character, 1))
                {
                    throw new InvalidOperationException($"posting '{character}' to the file name box failed");
                }

                await Task.Delay(10);
            }

            // A completion the autocomplete appended is selected after the
            // typed text; Delete removes it (and does nothing when there is none).
            _ = PostMessage(edit, 0x0100, 0x2E, 0x01530001); // WM_KEYDOWN VK_DELETE
            _ = PostMessage(edit, 0x0101, 0x2E, unchecked((nint)0xC1530001)); // WM_KEYUP VK_DELETE

            // Wait for the box to hold it, and keep holding it: a dialog that
            // fills in its own default a moment later must not win.
            try
            {
                await WaitAsync(() => value.Current.Value == path, TimeSpan.FromMilliseconds(600), "the typed file name");
                await Task.Delay(200);
                if (value.Current.Value == path)
                {
                    return;
                }
            }
            catch (TimeoutException)
            {
                // The dialog replaced the text; select all and type again.
            }
        }

        throw new TimeoutException(
            $"the file name box did not keep '{path}'; it holds '{value.Current.Value}'");
    }

    /// <summary>
    /// The window that takes the typed characters: the name box itself, or the
    /// Edit a combo box hosts (the file name box is a combo box on some builds).
    /// </summary>
    private static IntPtr EditWindowOf(AutomationElement nameBox)
    {
        IntPtr own = new(nameBox.Current.NativeWindowHandle);
        if (own != IntPtr.Zero && WindowClass(own) == "Edit")
        {
            return own;
        }

        IntPtr combo = own;
        if (combo == IntPtr.Zero)
        {
            try
            {
                AutomationElement? parent = TreeWalker.ControlViewWalker.GetParent(nameBox);
                if (parent is not null)
                {
                    combo = new IntPtr(parent.Current.NativeWindowHandle);
                }
            }
            catch (ElementNotAvailableException)
            {
                // The dialog changed under us; the box's own handle follows.
            }
        }

        if (combo != IntPtr.Zero)
        {
            IntPtr edit = FindWindowEx(combo, IntPtr.Zero, "Edit", null);
            if (edit != IntPtr.Zero)
            {
                return edit;
            }
        }

        return own != IntPtr.Zero
            ? own
            : throw new InvalidOperationException($"the file name box '{nameBox.Current.Name}' has no window");
    }

    /// <summary>The folder the dialog is showing, when its address bar exposes it.
    /// Best effort: an empty string means it could not be read.</summary>
    private static string DialogFolder(AutomationElement dialog)
    {
        try
        {
            foreach (AutomationElement edit in dialog.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)).Cast<AutomationElement>())
            {
                if (edit.Current.AutomationId is "1001" or "1148")
                {
                    continue;
                }

                if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out object? pattern) &&
                    ((ValuePattern)pattern).Current.Value is { Length: > 0 } text &&
                    (text.Contains(@":\", StringComparison.Ordinal) || text.StartsWith(@"\\", StringComparison.Ordinal)))
                {
                    return text;
                }
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException)
        {
            // The dialog moved on; the saved-file evidence names the folder.
        }

        return string.Empty;
    }

    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc);

    private static Dictionary<string, FileStamp> SnapshotFiles(IEnumerable<string> folders)
    {
        var files = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders)
        {
            foreach (string file in FilesOrNone(folder))
            {
                FileInfo info = new(file);
                files[file] = new FileStamp(info.Length, info.LastWriteTimeUtc);
            }
        }

        return files;
    }

    private static IEnumerable<string> FilesOrNone(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The timeout's evidence: any new or changed file in the folders a wrong
    /// save can land in, and the folder the dialog was showing.
    /// </summary>
    private static string WhereSaved(
        IReadOnlyDictionary<string, FileStamp> before,
        IReadOnlyList<string> folders,
        string shown)
    {
        var changed = new List<string>();
        foreach (string folder in folders)
        {
            foreach (string file in FilesOrNone(folder))
            {
                FileInfo info = new(file);
                if (!before.TryGetValue(file, out FileStamp mark) ||
                    mark.Length != info.Length ||
                    mark.LastWriteUtc != info.LastWriteTimeUtc)
                {
                    changed.Add($"'{file}' ({info.LastWriteTimeUtc:yyyy-MM-dd HH:mm:ss} UTC)");
                }
            }
        }

        string seen = shown.Length > 0 ? $" · the dialog was in '{shown}'" : string.Empty;
        return changed.Count > 0
            ? $"{seen} · it wrote: {string.Join("; ", changed.Take(8))}"
            : $"{seen} · no file was created or changed in {string.Join(", ", folders)}";
    }

    /// <summary>
    /// Commits the file name the way a user does: Enter in the name box, which
    /// the dialog's own message loop turns into its default button. Clicking
    /// Open or Save through UI Automation instead takes the list's selected
    /// item, not the text set through UI Automation, on this Windows build
    /// (measured 2026-11-28: Open picked the highlighted <c>id_ed25519.pub</c>),
    /// and a posted WM_COMMAND IDOK is ignored by the build VM's 26300. Enter
    /// commits the box on both.
    /// </summary>
    private static async Task CommitDialogAsync(AutomationElement nameBox)
    {
        nameBox.SetFocus();
        IntPtr hwnd = new(nameBox.Current.NativeWindowHandle);
        _ = PostMessage(hwnd, 0x0100, 0x0D, 0x001C0001); // WM_KEYDOWN VK_RETURN
        await Task.Delay(30);
        _ = PostMessage(hwnd, 0x0101, 0x0D, unchecked((nint)0xC01C0001)); // WM_KEYUP VK_RETURN
        await Task.Delay(30);
    }

    private const uint EmSelectAll = 0x00B1; // EM_SETSEL
    private const uint WmChar = 0x0102;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? className, string? windowName);

    /// <summary>The file name box: id 1001 in a Save dialog, 1148 in an Open dialog.</summary>
    private static async Task<AutomationElement> FileNameBoxAsync(AutomationElement dialog, string automationId)
    {
        AutomationElement? box = null;
        await WaitAsync(
            () => (box = dialog.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(AutomationElement.AutomationIdProperty, automationId)))) is not null,
            TimeSpan.FromSeconds(10),
            "the file name box");
        return box!;
    }

    /// <summary>
    /// Answers the RDP control's certificate warning with Yes, as a user does.
    /// The "don't ask me again" box is never touched.
    /// </summary>
    public async Task AnswerRdpCertificateAsync(TimeSpan timeout)
    {
        AutomationElement dialog = await WaitDialogAsync(timeout);
        string text = DialogText(dialog);
        if (!text.Contains("certificate", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"expected the RDP certificate dialog, got '{dialog.Current.Name}': {text}");
        }

        Click(DialogButton(dialog, "Yes"));
        await WaitAsync(() => Dialog() is null, TimeSpan.FromSeconds(10), "the certificate dialog to close");
    }

    /// <summary>
    /// Answers the tab's first-use tunnel-certificate question with Trust, and
    /// throws when the question on screen is not that one.
    /// </summary>
    public async Task TrustTunnelCertificateAsync(TimeSpan timeout)
    {
        await WaitAsync(() => IsShown("ConfirmCancelButton"), timeout, "the tunnel certificate question");
        string text = await WaitConfirmAsync();
        if (!text.Contains(" · trust it?", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"expected the tunnel certificate question: {text}");
        }

        ConfirmYes();
    }

    /// <summary>
    /// Answers the RDP control's certificate warning with Yes if one is already
    /// up, and returns true. Returns false at once when no such dialog is up,
    /// so a wait loop can keep working.
    /// </summary>
    public bool AnswerRdpCertificateIfShown()
    {
        if (Dialog() is not { } dialog ||
            !DialogText(dialog).Contains("certificate", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Click(DialogButton(dialog, "Yes"));
        return true;
    }

    /// <summary>
    /// Presses Connect and waits until the tab is connected or shows a new message.
    /// </summary>
    public async Task<string> PressConnectAsync(bool expectConnected = true, string target = "")
    {
        long began = AppDriver.CountTime || WaitTrace.Path is not null ? Stopwatch.GetTimestamp() : 0;
        try
        {
            string before = Text("MessageLine");
            Invoke("ConnectButton");
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(20))
            {
                Query();
                AutomationElement[] hits =
                [
                    .. LiveWindow().FindAll(TreeScope.Descendants, new OrCondition(
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "StatusLine"),
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "MessageLine"),
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "ConnectButton"))).Cast<AutomationElement>()
                ];
                AutomationElement? Line(string id) =>
                    hits.FirstOrDefault(element => element.Current.AutomationId == id);
                string status = Line("StatusLine")?.Current.Name ?? string.Empty;
                if (status.StartsWith("connected", StringComparison.Ordinal))
                {
                    await WaitAsync(() => Find("ConnectDialog") is null, TimeSpan.FromSeconds(10), "the connection dialog to close");
                    return status;
                }

                string message = Line("MessageLine")?.Current.Name ?? string.Empty;
                bool settled = Line("ConnectButton") is { Current.IsEnabled: true };
                if (!expectConnected && settled && message.Length > 0 &&
                    (message != before || watch.Elapsed > TimeSpan.FromSeconds(3)))
                {
                    return status;
                }

                await Task.Delay(50);
            }

            throw new TimeoutException($"connect to {target} did not settle: status '{Text("StatusLine")}', message '{Text("MessageLine")}'");
        }
        finally
        {
            if (CountTime || WaitTrace.Path is not null)
            {
                long elapsed = (long)Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                AddTime(ref _connectMs, ref _connectCount, elapsed);
                WaitTrace.Add("connect", elapsed, target.Length > 0 ? target : "connect");
            }
        }
    }
}
