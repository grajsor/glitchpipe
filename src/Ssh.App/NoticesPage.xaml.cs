using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Ssh.App;

/// <summary>THIRD-PARTY-NOTICES.txt, built into the exe: the notices of the parts others made (PLAN.md Updates).</summary>
public partial class NoticesPage : UserControl
{
    public NoticesPage()
    {
        InitializeComponent();
        using Stream? stream = typeof(NoticesPage).Assembly.GetManifestResourceStream("THIRD-PARTY-NOTICES.txt");
        if (stream is not null)
        {
            using var reader = new StreamReader(stream);
            NoticesText.Text = reader.ReadToEnd();
        }

        Loaded += (_, _) => NoticesText.Focus();
    }

    public event Action? BackRequested;

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();
}
