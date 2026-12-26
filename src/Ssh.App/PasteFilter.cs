using System.Text;

namespace Ssh.App;

/// <summary>
/// The paste filter Windows Terminal applies before sending clipboard text to
/// a session (<c>Utils::FilterStringForPaste</c> with the CR/LF and control
/// code options): every C0 and C1 control is removed except tab, CR and LF, and
/// an LF is folded into CR. Removing ESC means pasted text can never contain a
/// sequence the remote shell might read as a bracketed-paste marker.
/// </summary>
public static class PasteFilter
{
    public static string Filter(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var filtered = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\n')
            {
                if (i == 0 || text[i - 1] != '\r')
                {
                    filtered.Append('\r');
                }

                continue;
            }

            if (c == '\t' || c == '\r')
            {
                filtered.Append(c);
                continue;
            }

            // C0, DEL and C1 are control codes; Windows Terminal drops them.
            if (c <= '\u001f' || (c >= '\u007f' && c <= '\u009f'))
            {
                continue;
            }

            filtered.Append(c);
        }

        return filtered.ToString();
    }

    /// <summary>Filtered paste payload, wrapped when the program asked for it.</summary>
    public static string ForTerminal(string text, bool bracketedPaste)
    {
        string filtered = Filter(text);
        return bracketedPaste ? $"\u001b[200~{filtered}\u001b[201~" : filtered;
    }

    /// <summary>
    /// Over 1 MiB, or 10,000 lines or more, only asks before it is sent: the
    /// paste box would hold the window up while it takes such a text in.
    /// </summary>
    public static bool NeedsConfirmation(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Encoding.UTF8.GetByteCount(text) > 1024 * 1024 || LineCount(text) >= 10_000;
    }

    public static (double MiB, int Lines) SizeOf(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return (Encoding.UTF8.GetByteCount(text) / (1024.0 * 1024.0), LineCount(text));
    }

    // Filtered text has CR where the clipboard had LF (review F046): count whichever it holds.
    private static int LineCount(string text) => Math.Max(text.AsSpan().Count('\n'), text.AsSpan().Count('\r')) + 1;
}
