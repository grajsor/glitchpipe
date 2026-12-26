namespace Ssh.App;

/// <summary>The window's close question (PLAN.md 7.1): what to ask and the button that closes.</summary>
public static class CloseQuestions
{
    public static (string Text, string Action)? ForWindow(int sessions, int copies, int edits = 0, int editing = 0)
    {
        if (sessions == 0 && copies == 0 && edits == 0 && editing == 0)
        {
            return null;
        }

        if (edits > 0)
        {
            return ($"{What(sessions, copies, edits, editing)} · save and close all?", "Save and Close");
        }

        if (editing > 0)
        {
            string what = What(sessions, copies, edits, editing);
            return sessions == 0 && copies == 0 ? ($"{what} · close?", "Close") : ($"{what} · close all?", "Close All");
        }

        if (copies == 0)
        {
            return sessions == 1
                ? ("1 session open · close it?", "Close")
                : ($"{sessions} sessions open · close all?", "Close All");
        }

        if (sessions == 0)
        {
            return copies == 1
                ? ("1 copy running · stop it and close?", "Close")
                : ($"{copies} copies running · stop them and close?", "Close All");
        }

        string open = sessions == 1 ? "1 session open" : $"{sessions} sessions open";
        string running = copies == 1 ? "1 copy running" : $"{copies} copies running";
        return ($"{open}, {running} · close all?", "Close All");
    }

    /// <summary>Exit with more than one window open (PLAN.md 7.2): the counts are over all of them.</summary>
    public static (string Text, string Action)? ForExit(int sessions, int copies, int edits, int windows, int editing = 0)
    {
        if (sessions == 0 && copies == 0 && edits == 0 && editing == 0)
        {
            return null;
        }

        var parts = new List<string>();
        if (sessions > 0)
        {
            parts.Add($"{(sessions == 1 ? "1 session" : $"{sessions} sessions")} open in {windows} windows");
        }

        if (copies > 0)
        {
            parts.Add(copies == 1 ? "1 copy running" : $"{copies} copies running");
        }

        if (editing > 0)
        {
            parts.Add(editing == 1 ? "1 file open for editing" : $"{editing} files open for editing");
        }

        if (edits > 0)
        {
            parts.Add(edits == 1 ? "1 edit not saved" : $"{edits} edits not saved");
        }

        if (sessions == 0)
        {
            parts.Add($"{windows} windows open");
        }

        string text = string.Join(", ", parts) + (editing > 0 ? LaterSaves("the server") : string.Empty);
        return edits > 0 ? ($"{text} · save and exit?", "Save and Exit")
            : sessions > 0 || editing > 0 ? ($"{text} · exit?", "Exit")
            : ($"{text} · stop {(copies == 1 ? "it" : "them")} and exit?", "Exit");
    }

    /// <summary>Opening a saved layout over what is open (PLAN.md 4.5): what to ask, with <c>Open</c>.</summary>
    public static (string Text, string Action)? ForLayout(int sessions, int copies, string layout, int edits = 0, int editing = 0)
    {
        if (sessions == 0 && copies == 0 && edits == 0 && editing == 0)
        {
            return null;
        }

        if (edits > 0)
        {
            return ($"{What(sessions, copies, edits, editing)} · save and open {layout}?", "Save and Open");
        }

        if (editing > 0)
        {
            return ($"{What(sessions, copies, edits, editing)} · close all and open {layout}?", "Open");
        }

        string open = sessions == 1 ? "1 session open" : $"{sessions} sessions open";
        string running = copies == 1 ? "1 copy running" : $"{copies} copies running";
        string text = copies == 0
            ? $"{open} · close {(sessions == 1 ? "it" : "them")} and open {layout}?"
            : sessions == 0
                ? $"{running} · stop {(copies == 1 ? "it" : "them")} and open {layout}?"
                : $"{open}, {running} · close all and open {layout}?";
        return (text, "Open");
    }

    /// <summary>What closing takes from the files opened with F4 (PLAN.md 7.1).</summary>
    public static string LaterSaves(string server) => $" · what the editor saves later no longer reaches {server}";

    /// <summary>What is open, when that is more than sessions and copies.</summary>
    private static string What(int sessions, int copies, int edits, int editing)
    {
        var parts = new List<string>();
        if (sessions > 0)
        {
            parts.Add(sessions == 1 ? "1 session open" : $"{sessions} sessions open");
        }

        if (copies > 0)
        {
            parts.Add(copies == 1 ? "1 copy running" : $"{copies} copies running");
        }

        if (editing > 0)
        {
            parts.Add(editing == 1 ? "1 file open for editing" : $"{editing} files open for editing");
        }

        if (edits > 0)
        {
            parts.Add(edits == 1 ? "1 edit not saved" : $"{edits} edits not saved");
        }

        return string.Join(", ", parts) + (editing > 0 ? LaterSaves("the server") : string.Empty);
    }
}
