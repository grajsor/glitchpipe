using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>
/// One login's keyboard-interactive answers: the password once, then every
/// further hidden prompt is asked through <c>ask</c> (null refuses). An echoed
/// prompt goes to <c>askEchoed</c> when it is set, else it is answered empty.
/// </summary>
public sealed class KeyboardInteractivePolicy
{
    public const int MaxPrompt = 80;
    public const int MaxLoginTextLine = 200;
    public const int MaxLoginTextLines = 10;

    private readonly string? _secret;
    private readonly Func<string, string?>? _ask;
    private readonly Func<string, string?>? _askEchoed;
    private bool _secretUsed;

    public KeyboardInteractivePolicy(
        string? secret,
        Func<string, string?>? ask,
        Func<string, string?>? askEchoed = null)
    {
        _secret = string.IsNullOrEmpty(secret) ? null : secret;
        _ask = ask;
        _askEchoed = askEchoed;
    }

    /// <summary>The answer, or null to refuse the method.</summary>
    public string? Answer(AuthenticationPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return Answer(prompt.Request, prompt.IsEchoed);
    }

    public string? Answer(string request, bool echoed)
    {
        if (echoed)
        {
            // No asker answers empty, as this app did before stage 2; an
            // asker that returns null is a refusal, not an empty answer.
            return _askEchoed is { } ask ? ask(PromptText(request)) : string.Empty;
        }

        if (!_secretUsed && _secret is not null)
        {
            _secretUsed = true;
            return _secret;
        }

        return _ask?.Invoke(PromptText(request));
    }

    /// <summary>One line, no control characters, at most 80 characters.</summary>
    public static string PromptText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var shown = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (FileWords.IsDirectionMark(c))
            {
                _ = shown.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            }
            else
            {
                _ = shown.Append(char.IsControl(c) ? ' ' : c);
            }
        }

        string one = Regex.Replace(shown.ToString(), "\\s+", " ").Trim();
        return one.Length <= MaxPrompt ? one : one[..MaxPrompt];
    }

    /// <summary>
    /// The server's keyboard-interactive text as terminal text: control
    /// characters other than a newline become spaces (CR goes), each line at
    /// most <see cref="MaxLoginTextLine"/> characters, at most
    /// <see cref="MaxLoginTextLines"/> lines.
    /// </summary>
    public static string LoginText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var clean = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == '\r')
            {
                continue;
            }

            if (FileWords.IsDirectionMark(c))
            {
                // Shown, never obeyed: the server's text cannot reorder the
                // app's own questions (V10).
                _ = clean.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                continue;
            }

            _ = clean.Append(c == '\n' || !char.IsControl(c) ? c : ' ');
        }

        string[] lines = clean.ToString().Split('\n');
        return string.Join(
            '\n',
            lines
                .Take(MaxLoginTextLines)
                .Select(line => line.Length <= MaxLoginTextLine ? line : line[..MaxLoginTextLine]));
    }
}
