using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>
/// The answers to one keyboard-interactive request: <c>password</c> once, to the
/// first hidden prompt that does not name a code (<see cref="NamesCode"/>); every
/// other hidden prompt is asked through <c>ask</c> (null refuses). An echoed
/// prompt goes to <c>askEchoed</c> when it is set, else it is answered empty.
/// </summary>
public sealed partial class KeyboardInteractivePolicy
{
    public const int MaxPrompt = 200;
    public const int MaxLoginTextLine = 200;
    public const int MaxLoginTextLines = 10;

    /// <summary>The most lines of a server's banner, and of a question of several lines.</summary>
    public const int MaxBannerLines = 40;

    private readonly Func<string?>? _password;
    private readonly Func<string, string?>? _ask;
    private readonly Func<string, string?>? _askEchoed;
    private bool _passwordUsed;

    public KeyboardInteractivePolicy(
        Func<string?>? password,
        Func<string, string?>? ask,
        Func<string, string?>? askEchoed = null)
    {
        _password = password;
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

        if (!_passwordUsed && _password is not null && !NamesCode(request))
        {
            _passwordUsed = true;
            return _password();
        }

        return _ask?.Invoke(PromptText(request));
    }

    /// <summary>
    /// Whether a prompt asks for a code, a token, a PIN or another factor and not
    /// for the password (PLAN.md 2.3). Only these words decide: any other prompt
    /// gets the password. A prompt wrongly taken for a code is still asked, in the
    /// server's own words. An account in it (<c>Password for me@codehost:</c>) is
    /// a name and says nothing.
    /// </summary>
    public static bool NamesCode(string request) => CodeWords().IsMatch(AccountWord().Replace(request, " "));

    [GeneratedRegex(@"[^\s@]*@\S*")]
    private static partial Regex AccountWord();

    // The words are parts of words, since German, Dutch and the Nordic languages write them together with others
    // (Bestätigungscode, engångslösenord). pin, otp, 2fa, mfa and sms are whole ones: they are inside other words too.
    [GeneratedRegex(
        // code: passcode, código, codice, cod (Romanian), kod, kode, kodu, kód, koodi, код; but adgangskode is Danish for password
        @"c[oó]d(?:e|ig|ic|\b)|(?<!adgangs)k[oó]d|kood|код|コード|番号|코드|[证證验驗][码碼]" +
        // what makes the code, and what a server says to one
        @"|token|jeton|令牌|\bpin\b|\b[ht]?otp\b|\b[2m]fa\b|\bsms\b|authenticator|yubikey|s/key|challenge|response" +
        // a password for one use is a code
        @"|one[- ]?time|eng[aå]ng|einmal|eenmalig|usage unique|solo uso|uso [uú]nico|monouso|kertak|jednor[aá]z|egyszer|одноразов|tek kullan|ワンタイム|一次性|动态|動態|일회용" +
        // the second factor; SSSD's "First Factor" is the password
        @"|v[eé]rif|(?<!\b(?:first|erster|premier|första|primer) )fa(?:[ck]t(?:o|eu)r|tor|ttore)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeWords();

    /// <summary>
    /// The server's question: its last line on one line, and the lines above it as
    /// they are, all without control characters. Of a line that is too long, and of
    /// too many lines, the end is kept, which is where the question is.
    /// </summary>
    public static string PromptText(string text)
    {
        string[] lines = Clean(text).Trim().Split('\n');
        lines[^1] = Regex.Replace(lines[^1], "\\s+", " ").Trim();
        return string.Join('\n', lines.TakeLast(MaxBannerLines).Select(line => line.Length <= MaxPrompt ? line : line[^MaxPrompt..]));
    }

    /// <summary>
    /// A server's text before the login as terminal text: control
    /// characters other than a newline become spaces (CR goes), each line at
    /// most <see cref="MaxLoginTextLine"/> characters, at most
    /// <paramref name="maxLines"/> lines, no blank ones at its end.
    /// </summary>
    public static string LoginText(string text, int maxLines = MaxLoginTextLines) =>
        string.Join(
            '\n',
            Clean(text).TrimEnd()
                .Split('\n')
                .Take(maxLines)
                .Select(line => line.Length <= MaxLoginTextLine ? line : line[..MaxLoginTextLine]));

    private static string Clean(string text)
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

        return clean.ToString();
    }
}
