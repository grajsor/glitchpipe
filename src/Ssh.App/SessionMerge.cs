namespace Ssh.App;

/// <summary>
/// What the form's Save writes for a session that is in the file (PLAN.md 3.1):
/// only what was changed in the form. The drawer, Settings or another tab may
/// have changed the rest since the form was filled.
/// </summary>
internal static class SessionMerge
{
    /// <summary>
    /// The session as it is in the file, with every field that differs between
    /// what the app filled the form with and what the form holds now.
    /// </summary>
    public static SavedSession Merge(SavedSession onDisk, SavedSession filled, SavedSession form)
    {
        ArgumentNullException.ThrowIfNull(onDisk);
        ArgumentNullException.ThrowIfNull(filled);
        ArgumentNullException.ThrowIfNull(form);
        if (onDisk.Protocol != form.Protocol || filled.Protocol != form.Protocol)
        {
            // SSH and RDP do not have the same fields: half of each would be neither.
            return (form with
            {
                Favorite = onDisk.Favorite,
                StartupOrder = onDisk.StartupOrder,
                StartupActive = onDisk.StartupActive,
            }).WithUnknownOf(onDisk);
        }

        T Of<T>(Func<SavedSession, T> field) =>
            EqualityComparer<T>.Default.Equals(field(filled), field(form)) ? field(onDisk) : field(form);

        // What belongs together goes together: one half from each side would be
        // a place, a login or a way there that nobody chose.
        (string host, int port) = Of(session => (session.Host, session.Port));
        (string user, bool askUser) = Of(session => (session.User, session.AskUser));
        (SavedSessionAuth auth, string keyPath) = Of(session => (session.Auth, session.KeyPath));
        (string proxy, string jump, string gateway, string gatewayUser) = Of(session => (session.Proxy, session.Jump, session.Rdp.Gateway, session.Rdp.GatewayUser));
        (bool forwardAgent, bool forwardAllAgentKeys) = Of(session => (session.ForwardAgent, session.ForwardAllAgentKeys));

        // A field that is not named here stays as the file has it.
        return (onDisk with
        {
            Name = form.Name,
            Folder = Of(session => session.Folder),
            Host = host,
            Port = port,
            User = user,
            AskUser = askUser,
            Auth = auth,
            KeyPath = keyPath,
            Terminal = Of(session => session.Terminal),
            Startup = Of(session => session.Startup),
            OwnWindow = Of(session => session.OwnWindow),
            Rdp = Of(session => session.Rdp with { Gateway = string.Empty, GatewayUser = string.Empty }) with { Gateway = gateway, GatewayUser = gatewayUser },
            Font = Of(session => session.Font),
            FontSize = Of(session => session.FontSize),
            TerminalColours = Of(session => session.TerminalColours),
            KeepAlive = Of(session => session.KeepAlive),
            Compression = Of(session => session.Compression),
            OlderAlgorithms = Of(session => session.OlderAlgorithms),
            Environment = Of(session => session.Environment),
            LoginCommands = Of(session => session.LoginCommands),
            FilesCommand = Of(session => session.FilesCommand),
            Forwards = Of(session => session.Forwards),
            Proxy = proxy,
            ForwardAgent = forwardAgent,
            ForwardAllAgentKeys = forwardAllAgentKeys,
            DelegateKerberos = Of(session => session.DelegateKerberos),
            Commands = Of(session => session.Commands),
            Log = Of(session => session.Log),
            Colour = Of(session => session.Colour),
            X11 = Of(session => session.X11),
            Jump = jump,
            WakeMac = Of(session => session.WakeMac),
            WakeWait = Of(session => session.WakeWait),
        }).WithUnknownOf(onDisk);
    }
}
