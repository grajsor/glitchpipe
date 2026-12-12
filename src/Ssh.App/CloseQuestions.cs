namespace Ssh.App;

/// <summary>The window's close question (PLAN.md 7.1): what to ask and the button that closes.</summary>
public static class CloseQuestions
{
    public static (string Text, string Action)? ForWindow(int sessions, int copies, int edits = 0)
    {
        if (sessions == 0 && copies == 0 && edits == 0)
        {
            return null;
        }

        if (edits > 0)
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

            parts.Add(edits == 1 ? "1 edit not saved" : $"{edits} edits not saved");
            return ($"{string.Join(", ", parts)} · save and close all?", "Save and Close");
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

    /// <summary>Opening a saved layout over what is open (PLAN.md 4.5): what to ask, with <c>Open</c>.</summary>
    public static (string Text, string Action)? ForLayout(int sessions, int copies, string layout, int edits = 0)
    {
        if (sessions == 0 && copies == 0 && edits == 0)
        {
            return null;
        }

        if (edits > 0)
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

            parts.Add(edits == 1 ? "1 edit not saved" : $"{edits} edits not saved");
            return ($"{string.Join(", ", parts)} · save and open {layout}?", "Save and Open");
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
}
