using System.Text.RegularExpressions;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>
/// One login's keyboard-interactive answers: the password once, then every
/// further hidden prompt is asked through <c>ask</c> (null refuses).
/// </summary>
public sealed class KeyboardInteractivePolicy
{
    public const int MaxPrompt = 80;

    private readonly string? _secret;
    private readonly Func<string, string?>? _ask;
    private bool _secretUsed;

    public KeyboardInteractivePolicy(string? secret, Func<string, string?>? ask)
    {
        _secret = string.IsNullOrEmpty(secret) ? null : secret;
        _ask = ask;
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
            return string.Empty;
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
        string one = new(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        one = Regex.Replace(one, "\\s+", " ").Trim();
        return one.Length <= MaxPrompt ? one : one[..MaxPrompt];
    }
}
