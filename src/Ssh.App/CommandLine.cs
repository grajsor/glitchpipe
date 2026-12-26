namespace Ssh.App;

/// <summary>One positional command-line target: a saved session, a typed target, or its error.</summary>
public sealed record CommandTarget(
    SavedSession? Session,
    (string User, string Host, int Port)? Target,
    string? Error);

/// <summary>The command line: the positional targets and the switches (PLAN.md 7, Updates).</summary>
public sealed record ParsedCommandLine(
    IReadOnlyList<CommandTarget> Targets,
    bool OpenDrawer,
    bool NewConnection,
    bool AfterUpdate = false);

/// <summary>The positional command line: saved names win, then <c>[ssh://]user@host[:port]</c>.</summary>
public static class CommandLine
{
    public const int MaxTargets = 16;

    /// <summary>The command line's words for a typed password; the drawer words its own.</summary>
    public const string PasswordRefusal = "a password cannot go on the command line · type it in the tab";

    public static ParsedCommandLine Parse(
        IReadOnlyList<string> args, Func<string, SavedSession?> findSaved)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(findSaved);

        var targets = new List<CommandTarget>();
        bool openDrawer = false;
        bool newConnection = false;
        bool afterUpdate = false;
        int positional = 0;
        bool onlyTargets = false;
        for (int i = 0; i < args.Count; i++)
        {
            string argument = args[i];
            if (string.IsNullOrWhiteSpace(argument))
            {
                continue; // a shortcut's or a script's variable that is empty
            }

            // After `--` every word is a target: the jump list passes a session
            // named `--x` that way (review F076).
            if (!onlyTargets && argument == "--")
            {
                onlyTargets = true;
                continue;
            }

            if (!onlyTargets && argument is "--size" or "--screenshot")
            {
                i++; // its value is read by App itself
                continue;
            }

            if (!onlyTargets && argument == "--drawer")
            {
                openDrawer = true;
                continue;
            }

            if (!onlyTargets && argument == "--new")
            {
                newConnection = true;
                continue;
            }

            if (!onlyTargets && argument == "--after-update")
            {
                afterUpdate = true;
                continue;
            }

            if (!onlyTargets && argument.StartsWith("--", StringComparison.Ordinal))
            {
                targets.Add(Error($"unknown option {argument}"));
                continue;
            }

            positional++;
            if (positional > MaxTargets)
            {
                targets.Add(Error($"too many targets (at most {MaxTargets})"));
                break;
            }

            SavedSession? saved = findSaved(argument);
            if (saved is not null)
            {
                targets.Add(new CommandTarget(saved, null, null));
                continue;
            }

            if (TypedTarget(argument) is { } typed)
            {
                targets.Add(typed);
                continue;
            }

            // No '@': not a target at all, and the command line still says why.
            try
            {
                (string user, string host, int port) = Session.ParseTarget(argument);
                targets.Add(new CommandTarget(null, (user, host, port), null));
            }
            catch (SshConnectException ex)
            {
                targets.Add(Error(ex.Message));
            }
        }

        return new ParsedCommandLine(targets, openDrawer, newConnection, afterUpdate);
    }

    /// <summary>
    /// One typed <c>[ssh://]user@host[:port]</c>, the positional rule both the
    /// command line and the drawer's filter use: <c>null</c> when the text has
    /// no <c>@</c> (it is not a target at all), the error for a password or a
    /// malformed target (PLAN.md 4.2, 7).
    /// </summary>
    public static CommandTarget? TypedTarget(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string target = text.Trim();
        if (target.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
        {
            target = target["ssh://".Length..];
        }

        if (!target.Contains('@', StringComparison.Ordinal))
        {
            return null;
        }

        int at = target.LastIndexOf('@');
        if (at > 0 && target[..at].Contains(':', StringComparison.Ordinal))
        {
            return Error(PasswordRefusal);
        }

        try
        {
            (string user, string host, int port) = Session.ParseTarget(target);
            return new CommandTarget(null, (user, host, port), null);
        }
        catch (SshConnectException ex)
        {
            return Error(ex.Message);
        }
    }

    private static CommandTarget Error(string message) => new(null, null, message);
}
