using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

public partial class SessionView
{
    /// <summary>
    /// The keys on a share that this tab may open. The permission holds for the tab, so a reconnect with nobody there
    /// does not wait.
    /// </summary>
    private readonly HashSet<string> _openedShareKeys = new(StringComparer.Ordinal);

    /// <summary>Removes the open question about a key on a share, unanswered, when its connect is cancelled.</summary>
    private Action? _dropKeyQuestion;
    private NewKeyPage? _newKeyPage;
    private ModalDialog? _installDialog;

    /// <summary>
    /// A device path is refused, and a network share needs the user's yes, also for jump host keys (PLAN.md 2.3). False
    /// when the connect must stop.
    /// </summary>
    private async Task<bool> KeyPathsAllowedAsync(AuthRequest? target, JumpHost? jump)
    {
        var paths = new List<string>();
        if (target is { Kind: AuthKind.Key, KeyPath.Length: > 0 })
        {
            paths.Add(target.KeyPath);
        }

        for (JumpHost? hop = jump; hop is not null; hop = hop.Via)
        {
            if (hop.Auth is { Kind: AuthKind.Key, KeyPath.Length: > 0 })
            {
                paths.Add(hop.Auth.KeyPath);
            }
        }

        foreach (string keyPath in paths)
        {
            PathKind kind = Session.KindOfKey(keyPath, out string path);
            if (kind == PathKind.Device)
            {
                ShowMessage($"key path not supported: {path}", "Bad");
                return false;
            }

            // The question is part of the attempt. Connect is disabled while it waits, and after a cancel the tab can
            // still connect.
            BeginConnect();
            if (kind == PathKind.Network && !_openedShareKeys.Contains(path))
            {
                if (!await AskNetworkKeyAsync(path))
                {
                    ShowMessage("connect cancelled", "Dim");
                    return false;
                }

                _ = _openedShareKeys.Add(path);
            }
        }

        return true;
    }

    /// <summary>Asks before a key on a network share is opened. Cancel is the default.</summary>
    private async Task<bool> AskNetworkKeyAsync(string path)
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return false;
        }

        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(bool opened)
        {
            _dropKeyQuestion = null;
            ResumeDialogAfterPrompt();
            answer.TrySetResult(opened);
        }

        var asked = new Question
        {
            Text = $"{TabTitle}: the key is on a network share ({path}) · open it?",
            Action = "Open",
            OnYes = () => Done(true),
            OnCancel = () => Done(false),
            Tab = this,
            Source = QuestionSource.App,
        };
        _dropKeyQuestion = () =>
        {
            // Its window now: a tab that moves takes its question along.
            (Window.GetWindow(this) as MainWindow)?.RemoveQuestion(asked, keepsKeyboard: true);
            Done(false);
        };
        SuspendDialogForPrompt();
        if (!window.Ask(asked))
        {
            // The same question is already waiting for this tab and answers for both. This attempt ends now, or it
            // would wait for ever.
            Done(false);
        }

        return await answer.Task;
    }

    /// <summary>The first entry: the keys OpenSSH tries without -i.</summary>
    public const string DefaultKey = "default";

    /// <summary>A saved path that is not in the list is added, so it shows (PLAN.md 3.1).</summary>
    public static void ChooseKey(ComboBox combo, ObservableCollection<string> choices, string path)
    {
        ArgumentNullException.ThrowIfNull(combo);
        ArgumentNullException.ThrowIfNull(choices);
        string value = string.IsNullOrWhiteSpace(path) ? DefaultKey : path.Trim();
        if (!choices.Contains(value))
        {
            // New Key… stays last in the list (PLAN.md 2.3).
            int newKey = choices.IndexOf(KeyChoices.NewKey);
            choices.Insert(newKey >= 0 ? newKey : choices.Count, value);
        }

        combo.SelectedItem = value;
    }

    /// <summary>The chosen path, or empty for <c>default</c>.</summary>
    public static string ChosenKey(ComboBox combo) =>
        combo?.SelectedItem is string value && value != DefaultKey ? value : string.Empty;

    /// <summary>
    /// Shows New Key… as a page of the connection dialog (PLAN.md 2.3). The new key is picked in the list, and nothing
    /// is saved.
    /// </summary>
    private void OpenNewKey()
    {
        if (_dialog is not { } dialog || dialog.Page is NewKeyPage)
        {
            return;
        }

        var page = new NewKeyPage();
        _newKeyPage = page;
        Action back = () => { };
        back = () =>
        {
            if (!ReferenceEquals(_newKeyPage, page))
            {
                return;
            }

            dialog.PageBackRequested -= back;
            _newKeyPage = null;
            dialog.ShowForm();
            KeyPathField.Focus();
        };
        page.CancelRequested += back;
        page.Made += path =>
        {
            KeyChoices.Remember(path);
            RefreshKeys();
            ChooseKey(KeyPathField, _keys, Session.DisplayKey(path));
            back();
        };
        dialog.PageBackRequested += back;
        dialog.ShowPage(page, $"new key · {FormTitle.Text}");
    }

    /// <summary>Install Public Key… needs a connected SSH tab with a shell to run its command (PLAN.md 2.3).</summary>
    internal bool CanInstallPublicKey => IsConnected && !IsRdp && !IsLocal && _session is { HasShell: true };

    /// <summary>Opens the install box over the window, from the tab menu (PLAN.md 2.3).</summary>
    internal void InstallPublicKeyFromMenu()
    {
        if (!CanInstallPublicKey || _session is not { } session || Window.GetWindow(this) is not { } owner || _installDialog is not null)
        {
            return;
        }

        SavedSession? linked = _linkedSession is { Name.Length: > 0 } saved && !IsSharedShell ? saved : null;
        string startKey = linked is { Auth: SavedSessionAuth.Key } ? linked.KeyPath : _own.Form.Auth == SavedSessionAuth.Key ? _own.Form.KeyPath : string.Empty;
        string where = $"{session.User}@{session.Host}";
        var page = new InstallKeyPage(
            where,
            startKey,
            () => _savedSessions,
            line => (session.InstallPublicKey(line, out string? refusal), refusal),
            linked?.Name,
            linked is null ? null : path => UseKeyFor(linked.Name, path),
            path => linked is { Auth: SavedSessionAuth.Key } && string.Equals(Session.ResolveKeyPath(linked.KeyPath), path, StringComparison.OrdinalIgnoreCase));
        var dialog = new ModalDialog(owner, page, $"install public key · {TabTitle}", "InstallKeyDialog");
        _installDialog = dialog;
        void Close()
        {
            if (!ReferenceEquals(_installDialog, dialog))
            {
                return;
            }

            _installDialog = null;
            dialog.CloseForm();
            FocusTerminal();
        }

        page.CloseRequested += Close;
        dialog.Cancelled += Close;
        page.NewKeyRequested += () =>
        {
            var keyPage = new NewKeyPage();
            Action back = () => { };
            back = () =>
            {
                dialog.PageBackRequested -= back;
                dialog.ShowForm();
            };
            keyPage.CancelRequested += back;
            keyPage.Made += path =>
            {
                back();
                page.KeyMade(path);
            };
            dialog.PageBackRequested += back;
            dialog.ShowPage(keyPage, $"new key · {TabTitle}");
        };
        dialog.ShowOver();
    }

    /// <summary>From now on the saved session <paramref name="name"/> logs in with this key file.</summary>
    private string? UseKeyFor(string name, string path)
    {
        List<SavedSession> sessions = [.. _savedStore.Read().Sessions];
        int index = sessions.FindIndex(session => string.Equals(session.Name, name, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return $"{name} is no longer a saved session";
        }

        SavedSession original = sessions[index];
        SavedSession changed = original with { Auth = SavedSessionAuth.Key, KeyPath = Session.DisplayKey(path) };
        sessions[index] = changed;
        try
        {
            _savedStore.Save(sessions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return $"saved sessions could not be written · {ex.Message}";
        }

        // As with the form's Save, a password that no saved session uses any more is forgotten.
        if (original.Auth == SavedSessionAuth.Password)
        {
            try
            {
                SavedPasswords.ForgetUnused(original.Target, sessions);
            }
            catch (Win32Exception)
            {
                // Credential Manager refused. The key is in use either way.
            }
        }

        _linkedSession = changed;
        _own = _own with
        {
            Form = _own.Form with { Auth = SavedSessionAuth.Key, KeyPath = changed.KeyPath },
            Filled = _own.Filled with { Auth = SavedSessionAuth.Key, KeyPath = changed.KeyPath },
            Login = _own.Login with { Auth = SavedSessionAuth.Key, KeyPath = changed.KeyPath },
        };
        if (IsFormShown)
        {
            AuthCombo.SelectedIndex = (int)SavedSessionAuth.Key;
            ChooseKey(KeyPathField, _keys, changed.KeyPath);
            _formFilled = _formFilled with { Auth = SavedSessionAuth.Key, KeyPath = ChosenKey(KeyPathField) };
            _formLogin = _formLogin with { Auth = _formFilled.Auth, KeyPath = _formFilled.KeyPath }; // the saved file has it too
        }

        LoadSavedSessions();
        return null;
    }

    private void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            RestoreDirectory = true,
            InitialDirectory = Session.KeyDirectory,
            CheckFileExists = true,
            Filter = "All files|*.*",
        };
        Window? owner = Window.GetWindow(ConnectScreen); // the form's dialog, not the window under it
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true)
        {
            KeyChoices.Remember(dialog.FileName);
            ChooseKey(KeyPathField, _keys, Session.DisplayKey(dialog.FileName));
        }
    }

    /// <summary>
    /// Lists default, ~/.ssh/id_*, the saved sessions' keys and the files picked since the app started, each once
    /// (PLAN.md 3.1). A refresh changes single entries and keeps the chosen one.
    /// </summary>
    private void RefreshKeys() => KeyChoices.Refresh(_keys, KeyPathField.SelectedItem as string, _savedSessions);
}
