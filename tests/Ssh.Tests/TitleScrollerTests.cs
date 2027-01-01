using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// A truncated tab title's scroll in a real window laid out like the pill
/// (MainWindow.xaml): a clipping box and the title both bound to the slot
/// width from a data template, Display text, layout rounding. Found by hand
/// on 2026-11-27: the scroll stopped itself when it widened the box, the
/// template's width binding kept the title at the slot width, and the travel
/// was measured narrower than WPF draws.
/// </summary>
[TestClass]
public sealed class TitleScrollerTests
{
    private const string Title = "bmr@198.51.100.22 ++ nas-storage";

    public sealed class Pill : INotifyPropertyChanged
    {
        private double _slot = 120;

        public string Title { get; init; } = string.Empty;

        public double Slot
        {
            get => _slot;
            set
            {
                _slot = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Slot)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private const string Template = """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      xmlns:local="clr-namespace:Ssh.App;assembly=GlitchPipe">
          <Button>
            <StackPanel Orientation="Horizontal">
              <Grid MaxWidth="{Binding Slot}" ClipToBounds="True" VerticalAlignment="Center">
                <StackPanel Orientation="Horizontal">
                  <TextBlock Text="{Binding Title}" MaxWidth="{Binding Slot}" TextTrimming="CharacterEllipsis"
                             FontFamily="Bahnschrift, Segoe UI" FontStretch="Condensed" FontSize="13"
                             VerticalAlignment="Center" local:TitleScroller.Enabled="True" />
                </StackPanel>
              </Grid>
            </StackPanel>
          </Button>
        </DataTemplate>
        """;

    private static void InWindow(Action<Window, TextBlock, TextBlock, Pill> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var pill = new Pill { Title = Title };
            var twin = new TextBlock
            {
                Text = Title,
                FontFamily = new FontFamily("Bahnschrift, Segoe UI"),
                FontStretch = FontStretches.Condensed,
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            var host = new ContentControl
            {
                Content = pill,
                ContentTemplate = (DataTemplate)XamlReader.Parse(Template),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            var panel = new StackPanel();
            panel.Children.Add(host);
            panel.Children.Add(twin);
            var window = new Window
            {
                Content = panel,
                Width = 500,
                Height = 200,
                Left = -3000,
                Top = -3000,
                ShowActivated = false,
                ShowInTaskbar = false,
                UseLayoutRounding = true,
            };
            TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
            try
            {
                window.Show();
                Settle(window);
                TextBlock title = Find<TextBlock>(host) ?? throw new InvalidOperationException("no title in the template");
                test(window, title, twin, pill);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                window.Close();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(60)), "the scroller thread finished");
        if (failure is UnitTestAssertException assertion)
        {
            throw assertion;
        }

        if (failure is not null)
        {
            throw new AssertFailedException(failure.ToString(), failure);
        }
    }

    /// <summary>Layout, then everything queued behind it (SizeChanged and the like).</summary>
    private static void Settle(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }

    private static T? Find<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (Find<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Starts the scroll; with Windows' animation effects on or off alike (the
    /// hover scroll is the user's own motion, PLAN.md 7), so these tests run
    /// on the WSL machine too, where animations are off.
    /// </summary>
    private static void StartOrSkip(TextBlock title) =>
        Assert.IsTrue(TitleScroller.Start(title), "a truncated title starts scrolling, whatever the animation setting");

    [TestMethod]
    public void The_scroll_survives_its_own_layout_change() => InWindow((window, title, _, _) =>
    {
        StartOrSkip(title);
        Settle(window);
        Assert.IsTrue(TitleScroller.IsScrolling(title), "widening the clipping box to the full slot must not stop the scroll it belongs to");
    });

    [TestMethod]
    public void While_scrolling_the_title_is_laid_out_at_its_full_width() => InWindow((window, title, twin, _) =>
    {
        StartOrSkip(title);
        Settle(window);
        Assert.AreEqual(twin.ActualWidth, title.ActualWidth, 1.0, "the whole title is drawn, not just the slot's width of it");
    });

    [TestMethod]
    public void It_travels_exactly_the_hidden_part() => InWindow((window, title, twin, pill) =>
    {
        StartOrSkip(title);
        Settle(window);
        Assert.AreEqual(twin.ActualWidth - pill.Slot, TitleScroller.Distance(title), 1.0, "the distance as WPF draws the title (Display text, rounding)");
    });

    [TestMethod]
    public void A_new_slot_width_stops_the_scroll() => InWindow((window, title, _, pill) =>
    {
        StartOrSkip(title);
        Settle(window);
        pill.Slot = 100;
        Settle(window);
        Assert.IsFalse(TitleScroller.IsScrolling(title), "the strip relaid out: the scroll stops");
    });
}
