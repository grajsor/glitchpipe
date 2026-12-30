namespace Ssh.App;

public partial class SessionView
{
    /// <summary>What a tab connects with. <c>Filled</c> and <c>Login</c> are what Save compares <c>Form</c> with; <c>Rdp</c> is the last remote desktop attempt, with the user its login asked for.</summary>
    private sealed record TabSettings(SavedSession Form, SavedSession Filled, SavedSession Login, SavedSession? Rdp);

    /// <summary>The settings from before Edit Session… opened the form. Null when no such form is open.</summary>
    private TabSettings? _formSnapshot;

    /// <summary>What the tab connects with, whatever is being typed in an open form.</summary>
    private TabSettings Own => _formSnapshot ?? FormNow();

    private TabSettings FormNow() => new(FormAsItStands(FormName.Text.Trim()), _formFilled, _formLogin, _rdpSession);

    /// <summary>A host and a port that a connect can try. Such a tab can be duplicated, though its user could not be saved.</summary>
    private static bool HasTarget(SavedSession session)
    {
        if (session.Host.Length == 0 || session.Port is < 1 or > 65535)
        {
            return false;
        }

        try
        {
            _ = Session.ParseTarget(SavedSession.TargetOf("user", session.Host, session.Port));
            return true;
        }
        catch (SshConnectException)
        {
            return false;
        }
    }
}
