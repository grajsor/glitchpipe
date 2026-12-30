namespace Ssh.App;

public partial class SessionView
{
    /// <summary>What a tab connects with. <c>Filled</c> and <c>Login</c> are what Save compares <c>Form</c> with; <c>Rdp</c> is the last remote desktop attempt, with the user its login asked for.</summary>
    private sealed record TabSettings(SavedSession Form, SavedSession Filled, SavedSession Login, SavedSession? Rdp);

    /// <summary>What the tab connects with. An open form's edits are not in it until its Connect succeeds or it is saved.</summary>
    private TabSettings _own = new(new(), new(), new(), null);

    /// <summary>The form is open over a tab that had settings, which stay the tab's meanwhile.</summary>
    private bool _formIsEdit;

    /// <summary>What the form holds is the tab's from now on.</summary>
    private void TakeForm() => _own = FormNow();

    /// <summary>The app itself changed a setting, already in the fields. Behind an edit form the record gets only that change.</summary>
    private void OwnFollows(Func<TabSettings, TabSettings> change) => _own = _formIsEdit ? change(_own) : FormNow();

    private void SetRdpSession(SavedSession? session)
    {
        _rdpSession = session;
        if (!_formIsEdit)
        {
            _own = _own with { Rdp = session };
        }
    }

    /// <summary>The form's Connect made a tab of this view.</summary>
    internal void MakeTab()
    {
        IsPending = false;
        TakeForm();
    }

    private TabSettings FormNow() => new(FormAsItStands(FormName.Text.Trim()), _formFilled, _formLogin, _rdpSession);

    /// <summary>Where these settings connect to, or why they cannot. When the user is to be asked, the target is <c>@host[:port]</c>.</summary>
    private static bool TryTarget(SavedSession settings, out string target, out string error)
    {
        target = string.Empty;
        string host = settings.Host.Trim();
        if (host.Length == 0)
        {
            error = "host is empty";
            return false;
        }

        if (settings.Port is < 1 or > 65535)
        {
            error = "port must be 1–65535";
            return false;
        }

        // ParseTarget splits at the last @, so a host that holds one would name another host.
        if (host.Contains('@', StringComparison.Ordinal))
        {
            error = "host is not a valid name or address";
            return false;
        }

        string user = SavedSession.EffectiveUserOf(settings.User, settings.AskUser);
        target = SavedSession.TargetOf(user, host, settings.Port);

        // Callers parse the target later without a catch, so a bad host is refused here. Else it would end the app.
        try
        {
            _ = Session.ParseTarget("user" + target[target.LastIndexOf('@')..]);
        }
        catch (SshConnectException)
        {
            target = string.Empty;
            error = "host is not a valid name or address";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
