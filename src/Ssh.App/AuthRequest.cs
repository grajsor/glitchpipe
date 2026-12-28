using Renci.SshNet;

namespace Ssh.App;

public enum AuthKind
{
    Key,
    Password,
    Kerberos,
    Agent,
}

public sealed class AuthRequest
{
    public AuthKind Kind { get; init; }

    /// <summary>Empty means the OpenSSH default key.</summary>
    public string KeyPath { get; init; } = string.Empty;

    public string? Passphrase { get; set; }

    public string? Password { get; set; }

    /// <summary>
    /// Asks for an encrypted key's passphrase (display name, attempt); null cancels. Only used when none was given and
    /// the agent has no unlocked copy.
    /// </summary>
    public Func<string, int, string?>? AskPassphrase { get; set; }

    /// <summary>Asks for a password (attempt); null cancels. Used when none is set, and again after the server refuses one.</summary>
    public Func<int, string?>? AskPassword { get; set; }

    /// <summary>
    /// Like <see cref="AskPassword"/>, but with the server's wording, as for <see cref="AskKeyboardPrompt"/>: the
    /// server may want something else than the password. <see cref="AskPassword"/> asks when this is not set.
    /// </summary>
    public Func<string, string?>? AskPasswordPrompt { get; set; }

    /// <summary>
    /// Called before asking again after a refusal (of <c>the password</c>, say). Not called when the server took the
    /// password and asks for one more step.
    /// </summary>
    public Action<string>? TryRefused { get; set; }

    /// <summary>The login succeeded, so a question that is still open is useless (a push was approved, say).</summary>
    public Action? LoggedIn { get; set; }

    /// <summary>
    /// The saved password, or null. It is the first answer when <see cref="Password"/> is empty. Called when the server
    /// asks, so after the host key is accepted, and never on the UI thread.
    /// </summary>
    public Func<string?>? SavedPassword { get; set; }

    /// <summary>The password from <see cref="SavedPassword"/> is about to be sent.</summary>
    public Action? SavedPasswordSent { get; set; }

    /// <summary>
    /// Whether a password that nobody is typing now may go to the server with this <see cref="Session.HostKeyId"/>
    /// (PLAN.md 2.4). False goes on to <see cref="AskPassword"/>, null ends the login. When this is not set, the
    /// password may go.
    /// </summary>
    public Func<string, bool?>? MaySendPassword { get; set; }

    /// <summary>
    /// Why the saved password is used in a key login, as the terminal says it; empty when no key was offered. Set right
    /// before <see cref="SavedPassword"/> is called, on its thread.
    /// </summary>
    public string WhySavedPassword { get; set; } = string.Empty;

    /// <summary>
    /// <see cref="AskPassword"/> and <see cref="SavedPassword"/> are only for a server that wants a password after it
    /// accepted the key. A refused key goes back to the connection dialog, which has a password field.
    /// </summary>
    public bool PasswordAfterKeyOnly { get; init; }

    /// <summary>
    /// Asks a further hidden keyboard-interactive prompt; null ends the login. The text is the server's, cleaned by
    /// <see cref="KeyboardInteractivePolicy.PromptText"/>, with <c>(user@host) </c> before its last line.
    /// </summary>
    public Func<string, string?>? AskKeyboardPrompt { get; set; }

    /// <summary>The same for echoed prompts. When not set, they are answered empty.</summary>
    public Func<string, string?>? AskEchoedPrompt { get; set; }

    /// <summary>
    /// Gets the server's banner and keyboard-interactive instructions (once per request), cleaned by
    /// <see cref="KeyboardInteractivePolicy.LoginText"/> and never empty. Before them it gets why no default key is
    /// offered.
    /// </summary>
    public Action<string>? ShowLoginText { get; set; }

    /// <summary>
    /// The instruction of the current keyboard-interactive request, cleaned. A page that asks shows no terminal above
    /// its question. Empty when there is none, and while the password method asks.
    /// </summary>
    public string Instruction { get; set; } = string.Empty;

    /// <summary>Names of the keys offered, for refusal messages.</summary>
    public IReadOnlyList<string> KeyPaths { get; set; } = [];

    /// <summary>
    /// For a proxy with a user (<see cref="ConnectOptions.Proxy"/>), set on the target's request. <see cref="Session"/>
    /// hands it to the hop that dials the proxy. Never stored here.
    /// </summary>
    public string? ProxyPassword { get; set; }

    /// <summary>Null means Windows SSPI (<see cref="SspiKerberosContext"/>). LiveTests put the fixture's realm here.</summary>
    public Func<string, IGssapiContext>? KerberosContext { get; init; }

    /// <summary>Off unless asked for (PLAN.md 3.12).</summary>
    public bool DelegateKerberos { get; init; }

    /// <summary>
    /// Drops the questions, as they point at the tab. The connection keeps this request, and a closed tab must not stay
    /// reachable through a connection that its copy still uses.
    /// </summary>
    public void ForgetQuestions()
    {
        AskPassphrase = null;
        AskPassword = null;
        AskPasswordPrompt = null;
        TryRefused = null;
        LoggedIn = null;
        SavedPassword = null;
        SavedPasswordSent = null;
        MaySendPassword = _ => false;
        AskKeyboardPrompt = null;
        AskEchoedPrompt = null;
        ShowLoginText = null;
        ForgetSecrets();
    }

    /// <summary>
    /// Drops the plain secrets once the login can no longer read them. Duplicate and reconnect use
    /// <see cref="Session.PasswordUsed"/> and the like.
    /// </summary>
    public void ForgetSecrets()
    {
        Passphrase = null;
        Password = null;
        ProxyPassword = null;
    }
}
