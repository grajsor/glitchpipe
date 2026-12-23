using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Ssh.App;

/// <summary>The file tab's row for a comparison of the panes (PLAN.md 7.1): what the signs in the lists add up to.</summary>
public partial class ComparedNotice : UserControl
{
    public ComparedNotice()
    {
        InitializeComponent();
        Live.ReadWhenShown(this);
    }

    /// <summary>The × was pressed.</summary>
    public event Action? CloseRequested;

    public event Action? SynchroniseRequested;

    /// <summary>
    /// The signs take their colour from effects over one Text and not from Runs: a
    /// TextBlock made of Runs has an empty Text, and the announcement reads that.
    /// </summary>
    public void Show(FolderCounts counts)
    {
        var text = new StringBuilder();
        var colours = new TextEffectCollection();
        void Say(string words, string? token = null, int coloured = 0)
        {
            if (token is not null)
            {
                colours.Add(new TextEffect(null, (Brush)FindResource(token), null, text.Length, coloured));
            }

            text.Append(words);
        }

        void Part(int count, string sign, string token, string words)
        {
            if (count > 0)
            {
                Say("   ");
                Say($"{sign} {count} {words}", token, sign.Length);
            }
        }

        Say("compared", "Bright", "compared".Length);
        if (counts.AllSame)
        {
            Say(" · the files are the same");
        }
        else
        {
            Part(counts.OneSide, "+", "Ok", "on one side only");
            Part(counts.Newer, "›", "Warn", "newer");
            Part(counts.Differs, "≠", "Bad", counts.Differs == 1 ? "differs, same time" : "differ, same time");
            Say("   ");
            string same = $"{counts.Same} the same";
            Say(same, "Dim", same.Length);
        }

        string line = text.ToString();
        if (Line.Text != line)
        {
            Line.Text = line;
            Line.ToolTip = line;
            Line.TextEffects = colours;
        }

        Visibility = Visibility.Visible;
    }

    /// <summary>Says the line to a screen reader; <paramref name="onlyNews"/>: not when it said the same last.</summary>
    public void Announce(bool onlyNews)
    {
        if (!onlyNews)
        {
            Live.Announce(Line, routine: true);
        }

        Live.Announce(Line);
    }

    private void Synchronise_Click(object sender, RoutedEventArgs e) => SynchroniseRequested?.Invoke();

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
