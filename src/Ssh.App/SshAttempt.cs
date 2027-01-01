namespace Ssh.App;

/// <summary>What belongs to one ssh connect attempt: its target and its logins, and the flags its login sets.</summary>
internal sealed class SshAttempt(string target, string user, string lines, ConnectCancel cancel)
{
    private readonly List<SavedLogin> _logins = [new(target) { Lines = lines }]; // in the order they are made, this tab's own last

    public ConnectCancel Cancel { get; } = cancel;

    public required SavedSession Wanted { get; init; }

    public required AuthRequest Auth { get; init; }

    public JumpHost? Jump { get; init; }

    public ProxySetting? Proxy { get; init; }

    public bool Retrying { get; init; }

    public string? SavedTarget { get; set; }

    public string Target { get; private set; } = target;

    public string User { get; private set; } = user;

    public SavedLogin Own
    {
        get => _logins[^1];
        private set => _logins[^1] = value;
    }

    public IReadOnlyList<SavedLogin> Logins => _logins;

    public bool PasswordAsked { get; set; }

    public bool JumpTypedPassword { get; set; }

    public bool JumpTypedPassphrase { get; set; }

    public bool UsedSavedPassword { get; set; }

    public void AddHop(SavedLogin login) => _logins.Insert(0, login);

    public void Named(string user, string lines)
    {
        Target = user + Target[Target.IndexOf('@')..];
        User = user;
        Own = new SavedLogin(Target) { Lines = lines };
    }

    /// <summary>The session's own, else one for exactly this user, host and port.</summary>
    public string? SavedPassword()
    {
        if (string.Equals(SavedTarget, Target, StringComparison.OrdinalIgnoreCase))
        {
            return SavedPasswords.Read(Target);
        }

        (string user, string host, int port) = Session.ParseTarget(Target);
        return SavedPasswords.ReadForLogin(user, host, port);
    }
}
