using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>
/// Answers one keyboard-interactive request. <c>password</c> is given once, to the first hidden prompt that asks for it
/// (<see cref="AsksPassword"/>). Other hidden prompts go to <c>ask</c> (null refuses), and both get the text as
/// <see cref="PromptText"/>. Echoed prompts go to <c>askEchoed</c>, or are answered empty without it.
/// </summary>
public sealed partial class KeyboardInteractivePolicy
{
    public const int MaxPrompt = 200;
    public const int MaxLoginTextLine = 200;
    public const int MaxLoginTextLines = 10;

    /// <summary>Also the limit for a question of several lines.</summary>
    public const int MaxBannerLines = 40;

    private readonly Func<string, string?>? _password;
    private readonly Func<string, string?>? _ask;
    private readonly Func<string, string?>? _askEchoed;
    private readonly string[] _names;
    private bool _passwordUsed;

    public KeyboardInteractivePolicy(
        Func<string, string?>? password,
        Func<string, string?>? ask,
        Func<string, string?>? askEchoed = null,
        params string[] names)
    {
        _password = password;
        _ask = ask;
        _askEchoed = askEchoed;
        _names = names;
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
            // Without an asker the answer is empty. An asker that returns null refuses.
            return _askEchoed is { } ask ? ask(PromptText(request)) : string.Empty;
        }

        if (!_passwordUsed && _password is not null && AsksPassword(request, _names))
        {
            _passwordUsed = true;
            return _password(PromptText(request));
        }

        return _ask?.Invoke(PromptText(request));
    }

    /// <summary>
    /// Whether a hidden prompt gets the password (PLAN.md 2.3): it has words and none of them names a code. A prompt
    /// wrongly left out is still asked, in the server's words. One wrongly let in gets the password.
    /// </summary>
    public static bool AsksPassword(string request, params string[] names) =>
        WithoutNames(request, names).Any(char.IsLetter) && !NamesCode(request, names);

    /// <summary>
    /// Whether a prompt asks for a code, token, PIN or other factor. Accounts (<c>me@codehost</c>) and the login's own
    /// <paramref name="names"/> (user and host) do not count. When a notice stands above the question (<c>Approved
    /// users only.</c>), words that a notice may use too count only in the last line.
    /// </summary>
    public static bool NamesCode(string request, params string[] names)
    {
        string text = WithoutNames(request, names).TrimEnd();
        string question = text[(text.LastIndexOfAny(['\n', '\r']) + 1)..];
        return CodeWords().IsMatch(text) || WordsOfCodes().IsMatch(question.Any(char.IsLetter) ? question : text);
    }

    // A name is removed only after "for" or before "'s", as a user may be called code.
    private static string WithoutNames(string request, string[] names) =>
        names.Where(name => name.Length > 0).Aggregate(
            AccountWord().Replace(request, " "),
            (text, name) => Regex.Replace(
                text,
                $@"(?<=\bfor ['""]?){Regex.Escape(name)}(?![\w-])|(?<![\w-]){Regex.Escape(name)}(?='s )",
                " ",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    // Only the account is matched, not the text right beside it, as in OTP[me@host] or in languages without spaces.
    [GeneratedRegex(@"[A-Za-z0-9._%+$\\-]*@[A-Za-z0-9._-]+")]
    private static partial Regex AccountWord();

    // Most are parts of words, as German, Dutch and the Nordic languages join words (Bestätigungscode,
    // engångslösenord). Short ones that also occur inside other words must stand alone, with no Latin letter or digit
    // beside them, as Chinese and Korean put no space there.
    [GeneratedRegex(
        // "code" in many languages, but not the Danish adgangskode and kodeord, or 密码 and 비밀번호, which mean the password
        @"c[oó]d(?:e|i|\b)|(?<!adgangs)k[oó]d(?!eord)|kood|код|コード|番号|코드|인증|보안카드|(?<!密)[码碼]|επαλήθευσ|קוד|رمز|कोड|รหัส(?!ผ่าน)|mã xác" +
        // what makes the code or stands for it, and what a server says to one
        @"|token|jeton|令牌|短信|(?<![a-z0-9])pin(?![a-z0-9])|\bпин\b|otp(?![a-z0-9])|(?<![a-z0-9])(?:[2m]fa|sms|duo|u2f|(?:sms|push|photo|m)?tan)(?![a-z0-9])" +
        @"|authenticator|authy|yubikey|secur ?id|passkey|s/key|challenge|response|r[eé]ponse|respuesta|antwort" +
        // a password for one use is a code
        @"|one[- ]?time|eng[aå]ng|einmal|eenmalig|usage unique|solo uso|uso [uú]nico|monouso|kertak|jednor[aá]z|egyszer|одноразов|tek kullan|μίας χρήσης|ワンタイム|一次性|动态|動態|일회용" +
        // the second factor; SSSD's "First Factor" is the password, and so is what a Cisco switch asks below
        // "User Access Verification"
        @"|(?<!user access )v[eé]rif|(?<!\b(?:first|erster|premier|första|første|primer|primo|primeiro|primul|eerste|první) )fa(?:[ck]t(?:o|eu)r|tor|ttore)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeWords();

    // Words that a question for a code may use instead, though other texts have them too. Also "second password", which
    // is another password.
    [GeneratedRegex(
        @"google|grid|phone|mobile|number|digit|push|approve|\bstep\b|\bpress\b|temporary|dynamic|question|\banswer|(?:backup|recovery) key" +
        @"|second(?!s)|(?<![a-z0-9])2nd|zweite|deuxi[eè]me|segund|tweede|втор|第二",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WordsOfCodes();

    /// <summary>
    /// The server's question without control characters. Its last line is made one line, and the lines above stay as
    /// they are. Of long lines and of too many lines the end is kept, where the question is.
    /// </summary>
    public static string PromptText(string text)
    {
        string[] lines = Clean(text).Trim().Split('\n');
        lines[^1] = Regex.Replace(lines[^1], "\\s+", " ").Trim();
        return string.Join('\n', lines.TakeLast(MaxBannerLines).Select(line => line.Length <= MaxPrompt ? line : line[^MaxPrompt..]));
    }

    /// <summary>
    /// A server's text before the login, made safe for the terminal. Control characters except newline become spaces
    /// (CR goes), lines are cut to <see cref="MaxLoginTextLine"/> characters, at most <paramref name="maxLines"/> lines
    /// are kept, and blank lines at the end go.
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
                // These are shown, never obeyed: the server's text must not reorder the app's own questions.
                _ = clean.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                continue;
            }

            _ = clean.Append(c == '\n' || !char.IsControl(c) ? c : ' ');
        }

        return clean.ToString();
    }
}
