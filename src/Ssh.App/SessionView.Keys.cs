using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

// Key files: choosing one, making one, installing one on a server, and asking before one on a network share is opened.
public partial class SessionView
{
    /// <summary>
    /// The keys on a share this tab may open, as they are opened: Open holds for
    /// the tab, so a reconnect with nobody there does not wait for an answer.
    /// </summary>
    private readonly HashSet<string> _openedShareKeys = new(StringComparer.Ordinal);
    private NewKeyPage? _newKeyPage;
    private ModalDialog? _installDialog;

    /// <summary>
    /// PLAN.md 2.3 for every key a connect opens, its jump hosts' too (review
    /// F011): a device path is refused, a network share is opened only when the
    /// user says so. False (with the message shown) when the connect must stop.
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

            // The question is part of the attempt: Connect is out of reach while
            // it waits, and a cancelled answer leaves the tab connectable (V7).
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

    /// <summary>A network key is opened only when the user says so; Cancel is the default.</summary>
    private Task<bool> AskNetworkKeyAsync(string path)
    {
        if (Window.GetWindow(this) is not MainWindow window)
        {
            return Task.FromResult(false);
        }

        SuspendDialogForPrompt();
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(bool opened)
        {
            ResumeDialogAfterPrompt();
            answer.TrySetResult(opened);
        }

        if (!window.Ask(
                $"{TabTitle}: the key is on a network share ({path}) · open it?",
                "Open",
                () => Done(true),
                () => Done(false),
                near: this,
                source: QuestionSource.App))
        {
            // The same question is already waiting for this tab: it answers for
            // both, so this attempt ends now instead of waiting for ever (V7).
            Done(false);
        }

        return answer.Task;
    }

    /// <summary>The key list's first entry: the keys OpenSSH tries without -i.</summary>
    public const string DefaultKey = "default";

    /// <summary>
    /// Keys are picked, never typed: <c>default</c>, the <c>~/.ssh/id_*</c>
    /// files, or a file chosen with Browse… (PLAN.md 3.1). A saved path not
    /// in the list yet is added so it shows.
    /// </summary>
    public static void ChooseKey(ComboBox combo, ObservableCollection<string> choices, string path)
    {
        ArgumentNullException.ThrowIfNull(combo);
        ArgumentNullException.ThrowIfNull(choices);
        string value = string.IsNullOrWhiteSpace(path) ? DefaultKey : path.Trim();
        if (!choices.Contains(value))
        {
            // Above New Key…, which stays last (PLAN.md 2.3).
            int newKey = choices.IndexOf(KeyChoices.NewKey);
            choices.Insert(newKey >= 0 ? newKey : choices.Count, value);
        }

        combo.SelectedItem = value;
    }

    /// <summary>The picked key path; empty for <c>default</c>.</summary>
    public static string ChosenKey(ComboBox combo) =>
        combo?.SelectedItem is string value && value != DefaultKey ? value : string.Empty;

    /// <summary>
    /// The key list's New Key… (PLAN.md 2.3): the new key box as a page of
    /// the connection dialog; a made key is picked in the list, nothing saved.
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

    /// <summary>Install Public Key… (PLAN.md 2.3) is offered: a connected SSH tab whose account has a shell, which runs its command.</summary>
    internal bool CanInstallPublicKey => IsConnected && !IsRdp && !IsLocal && _session is { HasShell: true };

    /// <summary>
    /// Install Public Key… from the tab menu (PLAN.md 2.3): the install box
    /// over the window, the key list with New Key… as a page of it.
    /// </summary>
    internal void InstallPublicKeyFromMenu()
    {
        if (!CanInstallPublicKey || _session is not { } session || Window.GetWindow(this) is not { } owner || _installDialog is not null)
        {
            return;
        }

        SavedSession? linked = _linkedSession is { Name.Length: > 0 } saved && !IsSharedShell ? saved : null;
        string startKey = linked is { Auth: SavedSessionAuth.Key } ? linked.KeyPath : AuthCombo.SelectedIndex == (int)SavedSessionAuth.Key ? ChosenKey(KeyPathField) : string.Empty;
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

    /// <summary>Use key for <paramref name="name"/>: the saved session logs in with the key file from now on.</summary>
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

        // As the form's Save: a password no saved session uses any more is forgotten.
        if (original.Auth == SavedSessionAuth.Password)
        {
            try
            {
                SavedPasswords.ForgetUnused(original.Target, sessions);
            }
            catch (Win32Exception)
            {
                // Credential Manager refused; the key is in use either way.
            }
        }

        _linkedSession = changed;
        AuthCombo.SelectedIndex = (int)SavedSessionAuth.Key;
        ChooseKey(KeyPathField, _keys, changed.KeyPath);
        _formFilled = _formFilled with { Auth = SavedSessionAuth.Key, KeyPath = ChosenKey(KeyPathField) };
        _formLogin = _formLogin with { Auth = _formFilled.Auth, KeyPath = _formFilled.KeyPath }; // the file has it too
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
    /// The key list (PLAN.md 3.1): default, ~/.ssh/id_*, the saved sessions' keys
    /// and the files picked since the app started, each once. A refresh adds and
    /// removes single entries and keeps the chosen one.
    /// </summary>
    private void RefreshKeys() => KeyChoices.Refresh(_keys, KeyPathField.SelectedItem as string, _savedSessions);
}
