namespace Ssh.App;

/// <summary>One login of one connect and its saved password: the tab's own login, or that of <paramref name="hop"/>.</summary>
internal sealed class SavedLogin(string target, JumpHost? hop = null)
{
    public string Target { get; } = target;

    public JumpHost? Hop { get; } = hop;

    /// <summary>The lines printed above this login's password question (<see cref="LoginPrompt.Ask"/>).</summary>
    public string Lines { get; init; } = string.Empty;

    /// <summary>The saved password was sent last, and nobody has been asked for one since.</summary>
    public volatile bool Sent;

    /// <summary>The server asked for something more, so a later refusal may not be about the password.</summary>
    public volatile bool StepAsked;
}
