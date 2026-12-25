using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet.Common;

namespace Ssh.App;

/// <summary>
/// The answers to one keyboard-interactive request: <c>password</c> once, to the
/// first hidden prompt that asks for it (<see cref="AsksPassword"/>); every
/// other hidden prompt is asked through <c>ask</c> (null refuses). Both are given
/// the prompt as <see cref="PromptText"/>. An echoed
/// prompt goes to <c>askEchoed</c> when it is set, else it is answered empty.
/// </summary>
public sealed partial class KeyboardInteractivePolicy
{
    public const int MaxPrompt = 200;
    public const int MaxLoginTextLine = 200;
    public const int MaxLoginTextLines = 10;

    /// <summary>The most lines of a server's banner, and of a question of several lines.</summary>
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
            // No asker answers empty, as this app did before stage 2; an
            // asker that returns null is a refusal, not an empty answer.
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
    /// Whether a hidden prompt gets the password (PLAN.md 2.3): one with words in it, none of which names a code. A
    /// prompt wrongly left out is still asked, in the server's own words; one wrongly let in gets the password.
    /// </summary>
    public static bool AsksPassword(string request, params string[] names) =>
        WithoutNames(request, names).Any(char.IsLetter) && !NamesCode(request, names);

    /// <summary>
    /// Whether a prompt asks for a code, a token, a PIN or another factor. An account in it (<c>Password for
    /// me@codehost:</c>) is a name and says nothing, and so is one of the login's own <paramref name="names"/>, its
    /// user and host (<c>Password for push01:</c>). Of a prompt with a notice above it (<c>Approved users only.</c>)
    /// the words that a notice has as well count in the question alone, its last line.
    /// </summary>
    public static bool NamesCode(string request, params string[] names)
    {
        string text = WithoutNames(request, names).TrimEnd();
        string question = text[(text.LastIndexOfAny(['\n', '\r']) + 1)..];
        return CodeWords().IsMatch(text) || WordsOfCodes().IsMatch(question.Any(char.IsLetter) ? question : text);
    }

    // A name without an @ only where a prompt has one: a user may be called code.
    private static string WithoutNames(string request, string[] names) =>
        names.Where(name => name.Length > 0).Aggregate(
            AccountWord().Replace(request, " "),
            (text, name) => Regex.Replace(
                text,
                $@"(?<=\bfor ['""]?){Regex.Escape(name)}(?![\w-])|(?<![\w-]){Regex.Escape(name)}(?='s )",
                " ",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    // The account alone, not what stands right beside it: OTP[me@host], and the languages that put no spaces.
    [GeneratedRegex(@"[A-Za-z0-9._%+$\\-]*@[A-Za-z0-9._-]+")]
    private static partial Regex AccountWord();

    // Most are parts of words, since German, Dutch and the Nordic languages write them together with others
    // (Bestätigungscode, engångslösenord). Short ones that other words have in them stand alone: between anything but
    // Latin letters and digits, since Chinese and Korean put no space there.
    [GeneratedRegex(
        // code: passcode, código, codice, codi, cod (Romanian), kod, kode, kodu, kód, koodi, код; not the Danish
        // adgangskode and kodeord, nor 密码 and 비밀번호, which are the password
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

    // What a question for a code may say instead, and any other text too; and the second password, which is another one.
    [GeneratedRegex(
        @"google|grid|phone|mobile|number|digit|push|approve|\bstep\b|\bpress\b|temporary|dynamic|question|\banswer|(?:backup|recovery) key" +
        @"|second(?!s)|(?<![a-z0-9])2nd|zweite|deuxi[eè]me|segund|tweede|втор|第二",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WordsOfCodes();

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
