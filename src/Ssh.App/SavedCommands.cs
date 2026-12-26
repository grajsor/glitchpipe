using System.Globalization;

namespace Ssh.App;

/// <summary>A saved command: a name and one line of text, sent from the tab menu (PLAN.md 7).</summary>
public sealed record SavedCommand(string Name, string Text);

/// <summary>The rule for the app's and a session's commands, and how the two lists merge (PLAN.md 5, 4.1).</summary>
public static class SavedCommands
{
    public const int MaxLines = 20;
    public const int MaxName = 40;
    public const int MaxText = 400;
    public const string Rule = "commands: at most 20 lines of name = text, names up to 40 and text up to 400 characters, no control characters";

    public static bool TryParse(string text, out IReadOnlyList<SavedCommand> commands, out string error)
    {
        var parsed = new List<SavedCommand>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            int split = line.IndexOf('=', StringComparison.Ordinal);
            if (split < 0)
            {
                error = Rule;
                commands = [];
                return false;
            }

            string name = line[..split].Trim();
            string body = line[(split + 1)..].Trim();
            if (name.Length is < 1 or > MaxName || name.Contains('=', StringComparison.Ordinal) ||
                body.Length is < 1 or > MaxText || line.Any(char.IsControl) ||
                !names.Add(name))
            {
                error = Rule;
                commands = [];
                return false;
            }

            parsed.Add(new SavedCommand(name, body));
        }

        if (parsed.Count > MaxLines)
        {
            error = Rule;
            commands = [];
            return false;
        }

        error = string.Empty;
        commands = parsed;
        return true;
    }

    /// <summary>The session's commands first, then the app's whose names the session has not listed.</summary>
    public static IReadOnlyList<SavedCommand> Merge(IReadOnlyList<SavedCommand> session, IReadOnlyList<SavedCommand> app)
    {
        List<SavedCommand> merged = [.. session];
        var names = new HashSet<string>(session.Select(command => command.Name), StringComparer.OrdinalIgnoreCase);
        merged.AddRange(app.Where(command => names.Add(command.Name)));
        return merged;
    }

    /// <summary>
    /// The commands here with a profile's (PLAN.md 4.3): each stays in its place, with the profile's text when
    /// that has one of its name, and the profile's others follow, as many as fit.
    /// </summary>
    public static IReadOnlyList<SavedCommand> WithProfile(IReadOnlyList<SavedCommand> here, IReadOnlyList<SavedCommand> profile)
    {
        var texts = profile.ToDictionary(command => command.Name, command => command.Text, StringComparer.OrdinalIgnoreCase);
        return [.. Merge([.. here.Select(command => command with { Text = texts.GetValueOrDefault(command.Name, command.Text) })], profile).Take(MaxLines)];
    }

    public static string ToText(IReadOnlyList<SavedCommand> commands) =>
        string.Join('\n', commands.Select(command => $"{command.Name} = {command.Text}"));
}
