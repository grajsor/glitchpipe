namespace Ssh.App;

/// <summary>One positional command-line target: a saved session, a typed target, or its error.</summary>
public sealed record CommandTarget(
    SavedSession? Session,
    (string User, string Host, int Port)? Target,
    string? Error);

/// <summary>The command line: the positional targets and the two switches (PLAN.md 7).</summary>
public sealed record ParsedCommandLine(
    IReadOnlyList<CommandTarget> Targets,
    bool OpenDrawer,
    bool NewConnection);

/// <summary>The positional command line: saved names win, then <c>[ssh://]user@host[:port]</c>.</summary>
public static class CommandLine
{
    public const int MaxTargets = 16;

    public static ParsedCommandLine Parse(
        IReadOnlyList<string> args, Func<string, SavedSession?> findSaved)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(findSaved);

        var targets = new List<CommandTarget>();
        bool openDrawer = false;
        bool newConnection = false;
        int positional = 0;
        for (int i = 0; i < args.Count; i++)
        {
            string argument = args[i];
            if (argument is "--size" or "--screenshot")
            {
                i++; // its value is read by App itself
                continue;
            }

            if (argument == "--drawer")
            {
                openDrawer = true;
                continue;
            }

            if (argument == "--new")
            {
                newConnection = true;
                continue;
            }

            if (argument.StartsWith("--", StringComparison.Ordinal))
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

            string target = argument.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
                ? argument["ssh://".Length..]
                : argument;
            int at = target.LastIndexOf('@');
            if (at > 0 && target[..at].Contains(':', StringComparison.Ordinal))
            {
                targets.Add(Error("a password cannot go on the command line · type it in the tab"));
                continue;
            }

            try
            {
                (string user, string host, int port) = Session.ParseTarget(target);
                targets.Add(new CommandTarget(null, (user, host, port), null));
            }
            catch (SshConnectException ex)
            {
                targets.Add(Error(ex.Message));
            }
        }

        return new ParsedCommandLine(targets, openDrawer, newConnection);
    }

    private static CommandTarget Error(string message) => new(null, null, message);
}
