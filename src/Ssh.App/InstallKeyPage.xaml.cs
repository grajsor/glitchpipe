using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>
/// The install public key box (PLAN.md 2.3): a key from the key list, New Key…
/// included, whose <c>.pub</c> goes into the server's authorized_keys over the
/// tab's connection; afterwards a saved session may switch to the key.
/// </summary>
public partial class InstallKeyPage : UserControl
{
    private readonly ObservableCollection<string> _keys = [];
    private readonly Func<IEnumerable<SavedSession>> _sessions;
    private readonly Func<string, (bool? Added, string? Refusal)> _install;
    private readonly Func<string, string?>? _useKey;
    private readonly string _where;
    private readonly Func<string, bool> _usesKey;
    private string _installed = string.Empty;
    private bool _busy;

    /// <param name="where">The server, as <c>user@host</c>.</param>
    /// <param name="startKey">The key shown first (display form); empty for the first <c>~/.ssh/id_*</c>.</param>
    /// <param name="install">Installs a public line (off the UI thread): added, already there (false) or null with why.</param>
    /// <param name="useKeyName">The saved session that may switch to the key, or null.</param>
    /// <param name="useKey">Switches that session to a key file; null when it worked, else why not.</param>
    /// <param name="usesKey">Whether that session already logs in with a key file.</param>
    public InstallKeyPage(
        string where,
        string startKey,
        Func<IEnumerable<SavedSession>> sessions,
        Func<string, (bool? Added, string? Refusal)> install,
        string? useKeyName,
        Func<string, string?>? useKey,
        Func<string, bool>? usesKey = null)
    {
        _usesKey = usesKey ?? (_ => false);
        InitializeComponent();
        _where = where;
        _sessions = sessions;
        _install = install;
        _useKey = useKeyName is null ? null : useKey;
        UseKeyButton.Content = useKeyName is null ? string.Empty : $"_Use Key for {useKeyName.Replace("_", "__", StringComparison.Ordinal)}";
        KeyField.ItemsSource = _keys;
        KeyChoices.Refresh(_keys, null, _sessions());
        KeyField.DropDownOpened += (_, _) => KeyChoices.Refresh(_keys, KeyField.SelectedItem as string, _sessions());
        KeyChoices.WatchNewKey(KeyField, () => NewKeyRequested?.Invoke());
        KeyField.SelectionChanged += (_, _) => OfferInstall();
        string first = startKey.Length > 0 && startKey != KeyChoices.Default
            ? startKey
            : _keys.FirstOrDefault(key => key.StartsWith("~/.ssh/", StringComparison.Ordinal)) ?? KeyChoices.Default;
        SessionView.ChooseKey(KeyField, _keys, first);
        Say(About, "Dim");
        Loaded += (_, _) => KeyField.Focus();
    }

    private string About => $"adds the key's .pub to {_where}'s ~/.ssh/authorized_keys";

    /// <summary>New Key… was picked; the owner shows the new key box.</summary>
    public event Action? NewKeyRequested;

    /// <summary>Cancel or Close; the owner closes the box.</summary>
    public event Action? CloseRequested;

    /// <summary>A key made with New Key…: picked in the list.</summary>
    public void KeyMade(string path)
    {
        KeyChoices.Remember(path);
        KeyChoices.Refresh(_keys, KeyField.SelectedItem as string, _sessions());
        SessionView.ChooseKey(KeyField, _keys, Session.DisplayKey(path));
        KeyField.Focus();
    }

    /// <summary>Another key picked after an install can be installed too.</summary>
    private void OfferInstall()
    {
        string chosen = SessionView.ChosenKey(KeyField);
        if (_installed.Length == 0 || (chosen.Length > 0 && Session.ResolveKeyPath(chosen) == _installed))
        {
            return;
        }

        _installed = string.Empty;
        Say(About, "Dim");
        UseKeyButton.Visibility = Visibility.Collapsed;
        UseKeyButton.IsDefault = false;
        InstallButton.Visibility = Visibility.Visible;
        InstallButton.IsDefault = true;
        CancelButton.IsDefault = false;
    }

    private void Install_Click(object sender, RoutedEventArgs e) =>
        Faults.WatchHere(Install_ClickAsync(sender, e), why => Say($"could not install, {why}", "Bad"));

    private async Task Install_ClickAsync(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        string chosen = SessionView.ChosenKey(KeyField);
        if (chosen.Length == 0)
        {
            Say("pick a key file", "Bad");
            return;
        }

        // This box cannot ask before a share is opened (PLAN.md 2.3): a share or a device is refused.
        if (Session.KindOfKey(chosen, out string path) is PathKind.Network or PathKind.Device)
        {
            Say("pick a key on this PC", "Bad");
            return;
        }

        if (PublicKeyInstall.Read(path, out string? unreadable) is not { } line)
        {
            Say(unreadable!, "Bad");
            return;
        }

        _busy = true;
        InstallButton.IsEnabled = false;
        Say("installing…", "Dim");
        bool? added;
        string? refusal;
        try
        {
            (added, refusal) = await Task.Run(() => _install(line)).ConfigureAwait(true);
        }
        finally
        {
            _busy = false;
            InstallButton.IsEnabled = true;
        }

        if (added is null)
        {
            Say($"could not install: {refusal}", "Bad");
            return;
        }

        _installed = path;
        Say(added.Value ? $"added to {_where}'s authorized_keys" : $"already in {_where}'s authorized_keys", "Ok");
        if (SessionView.ChosenKey(KeyField) != chosen)
        {
            _installed = string.Empty; // another key was picked while this one was on its way: Install stays for it
            return;
        }

        InstallButton.Visibility = Visibility.Collapsed;
        CancelButton.Content = "_Close";
        CancelButton.IsDefault = true;
        if (_useKey is not null && !_usesKey(path))
        {
            UseKeyButton.Visibility = Visibility.Visible;
            UseKeyButton.IsDefault = true;
            CancelButton.IsDefault = false;
            UseKeyButton.Focus();
        }
        else
        {
            CancelButton.Focus();
        }
    }

    private void UseKey_Click(object sender, RoutedEventArgs e)
    {
        if (_useKey is null || _installed.Length == 0)
        {
            return;
        }

        if (_useKey(_installed) is { } failed)
        {
            Say(failed, "Bad");
            return;
        }

        CloseRequested?.Invoke();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void Say(string text, string brush)
    {
        InstallMessage.Text = text;
        InstallMessage.Foreground = (Brush)FindResource(brush);
        Live.Announce(InstallMessage);
    }
}
