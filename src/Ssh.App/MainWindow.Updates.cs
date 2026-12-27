using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Threading;

namespace Ssh.App;

// Updates: the check and its timer, the pill, the card, Restart Now, and the build's age.
public partial class MainWindow
{
    private static bool _updateDismissed;
    private static string? _updateDownloading; // the release the user clicked for in About, while it comes
    private static DispatcherTimer? _updateTimer;
    private static long _updateCountedFrom; // the start's check, or its time with none; then each one the timer made
    private static DispatcherTimer? _buildAgeTimer;

    // ----------------------------------------------------------------- update

    /// <summary>30 s after the window shows, when the start checks, then at the chosen interval while it runs (PLAN.md Updates).</summary>
    private static void StartUpdateTimer()
    {
        // A test's copy asks no server unasked: an answer from Forgejo would download an exe and show the pill in the middle of a test.
        if (_updateTimer is not null ||
            (UpdateCheck.ServerSwitch() is null && Environment.GetEnvironmentVariable(SingleInstance.NameVariable) is { Length: > 0 }))
        {
            return;
        }

        int delayMs = 30_000;
        if (UpdateCheck.ServerSwitch() is not null &&
            int.TryParse(
                Environment.GetEnvironmentVariable("SSH_UPDATE_DELAY_MS"),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int parsed) &&
            parsed >= 0)
        {
            delayMs = parsed;
        }

        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        _updateTimer.Tick += async (_, _) =>
        {
            bool check = _updateCountedFrom != 0 || AppSettings.Current.CheckForUpdates;
            _updateCountedFrom = Environment.TickCount64;
            ScheduleUpdateCheck();
            if (check)
            {
                await RunUpdateCheckAsync();
                ScheduleUpdateCheck();
            }
        };
        _updateTimer.Start();
    }

    /// <summary>Sets the timer for the next check while the app runs: after each one, and when the interval was changed.</summary>
    private static void ScheduleUpdateCheck()
    {
        if (_updateTimer is null || _updateCountedFrom == 0)
        {
            return; // the start's comes first
        }

        _updateTimer.Stop();
        TimeSpan? every = AppSettings.Current.UpdatesEvery() switch
        {
            CheckEvery.Hour => TimeSpan.FromHours(1),
            CheckEvery.HalfDay => TimeSpan.FromHours(12),
            CheckEvery.Week => TimeSpan.FromDays(7),
            CheckEvery.Never => null,
            _ => TimeSpan.FromDays(1),
        };
        if (every is { } interval)
        {
            if (_updateResult is UpdateResult.Failed or UpdateResult.NotOffered { Kind: NotOfferedKind.NotSigned } &&
                interval > TimeSpan.FromHours(1))
            {
                interval = TimeSpan.FromHours(1); // the network may not have been up yet; a release is signed soon after it is out
            }

            double left = interval.TotalMilliseconds - (Environment.TickCount64 - _updateCountedFrom);
            _updateTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1000, left));
            _updateTimer.Start();
        }
    }

    /// <summary>A check, with its download when a setting allows one or the user clicked for <paramref name="clicked"/>.</summary>
    private static async Task RunUpdateCheckAsync(string? clicked = null)
    {
        if (_updateChecking)
        {
            return;
        }

        _updateChecking = true;
        _updateDownloading = clicked;
        SetAboutVersionNote(_updateResult, checking: true);
        try
        {
            AppSettings settings = AppSettings.Current;
            bool download = clicked is not null || settings.CheckForUpdates || settings.UpdatesEvery() != CheckEvery.Never;
            UpdateResult result = await UpdateCheck.RunAsync(download);
            ApplyUpdateResult(result is UpdateResult.Failed failed ? failed with { Download = clicked is not null } : result);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            ApplyUpdateResult(new UpdateResult.Failed(ex.Message, clicked is not null));
        }
        finally
        {
            _updateChecking = false;
            _updateDownloading = null;
        }
    }

    private static void ApplyUpdateResult(UpdateResult result)
    {
        // Only an answer that this version is the latest withdraws the
        // downloaded, verified update; a check that fails or finds a release
        // without a good signature does not (review F084).
        if (result is UpdateResult.Failed or UpdateResult.NotOffered { Kind: not NotOfferedKind.UpToDate } &&
            _updateReady is { } keptReady)
        {
            SetAboutVersionNote(keptReady, checking: false);
            return;
        }

        _updateResult = result;
        switch (result)
        {
            case UpdateResult.Ready ready:
                _updateReady = ready;
                foreach (MainWindow window in AppWindows.All)
                {
                    window.ShowUpdatePill();
                }

                break;
            case UpdateResult.NotOffered:
            case UpdateResult.Failed:
                _updateReady = null;
                foreach (MainWindow window in AppWindows.All)
                {
                    window._updateCard?.Close(); // its Restart Now has nothing left to start
                    window.ShowUpdatePill();
                }

                break;
        }

        SetAboutVersionNote(result, checking: false);
    }

    /// <summary>Shows or hides this window's update pill from the app-wide update state (PLAN.md Updates).</summary>
    private void ShowUpdatePill()
    {
        if (_updateReady is { } ready && (_updating || !_updateDismissed))
        {
            UpdatePill.Content = _updating ? $"starting {ready.Tag}" : $"update {ready.Tag}";
            AutomationProperties.SetName(UpdatePill, $"GlitchPipe {ready.Tag} {(_updating ? "is starting" : "is ready")}: open the update card");
            UpdatePill.Visibility = Visibility.Visible;
        }
        else
        {
            UpdatePill.Visibility = Visibility.Collapsed;
        }

        RequestStripLayout();
    }

    /// <summary>
    /// A dev build never updates itself, so where the update pill would be it
    /// says how long ago it was built; one app-wide timer ticks only when that
    /// text changes (PLAN.md Updates).
    /// </summary>
    private void ShowBuildAge()
    {
        string version = AppVersion.Current();
        if (AppVersion.BuiltUtc() is not { } built ||
            !version.StartsWith("dev", StringComparison.Ordinal) ||
            Environment.GetEnvironmentVariable("SSH_UPDATE_VERSION") is { Length: > 0 })
        {
            return;
        }

        BuildAge.ToolTip = $"{version} · built {AppVersion.BuildTime()} · a dev build does not update itself";
        BuildAge.Visibility = Visibility.Visible;
        SetBuildAge(DateTimeOffset.UtcNow - built);
        if (_buildAgeTimer is null)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = AppVersion.UntilAgeChanges(DateTimeOffset.UtcNow - built),
            };
            timer.Tick += (_, _) =>
            {
                TimeSpan age = DateTimeOffset.UtcNow - built;
                foreach (MainWindow window in AppWindows.All)
                {
                    window.SetBuildAge(age);
                }

                timer.Interval = AppVersion.UntilAgeChanges(age);
            };
            _buildAgeTimer = timer;
            timer.Start();
        }
    }

    /// <summary>
    /// A right-click on the logo opens Windows' window menu under it, where an
    /// app's icon has always kept it: the title bar's own right-click opens
    /// the tab menu, and Alt+Space may belong to another program (PowerToys).
    /// </summary>
    private void DrawerButton_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Point device = DrawerButton.PointToScreen(new Point(0, DrawerButton.ActualHeight));
        Point screen = PresentationSource.FromVisual(this)?.CompositionTarget is { } target
            ? target.TransformFromDevice.Transform(device)
            : device;
        SystemCommands.ShowSystemMenu(this, screen);
    }

    // The badge takes the title bar's clicks so its tooltip can show; it hands
    // them back as the title bar would: drag, double-click and the tab menu.
    private void BuildAge_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        else
        {
            DragMove();
        }
    }

    private void BuildAge_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        // The title bar's right-click (WindowProc): the tab menu at the click,
        // in screen pixels as the title bar's message gives them.
        OpenTabMenuAt(PointToScreen(e.GetPosition(this)));
    }

    private void SetBuildAge(TimeSpan age)
    {
        string text = AppVersion.Age(age);
        if (BuildAge.Visibility != Visibility.Visible || Equals(BuildAge.Content, text))
        {
            return;
        }

        BuildAge.Content = text;
        AutomationProperties.SetName(BuildAge, text);
        RequestStripLayout();
    }

    private static void SetAboutVersionNote(UpdateResult? result, bool checking)
    {
        (string text, VersionNoteKind kind, string? detail) = UpdateCheck.VersionNote(result, checking, _updateDownloading);
        foreach (MainWindow window in AppWindows.All)
        {
            window._aboutContent?.SetVersionNote(text, kind, detail);
        }
    }

    private void UpdatePill_Click(object sender, RoutedEventArgs e) => OpenUpdateCard();

    private void OpenUpdateCard() => OpenUpdateCard(focus: true);

    /// <summary>With no click behind it the card opens without the keyboard, which may be in a terminal: an Enter meant for that would press Restart Now.</summary>
    private void OpenUpdateCard(bool focus)
    {
        if (_updateReady is not { } ready)
        {
            return;
        }

        FillUpdateCard(ready);
        _updateCard?.Open();
        if (!focus)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (UpdateRestartButton.IsVisible)
            {
                UpdateRestartButton.Focus();
            }
            else
            {
                UpdateNewsButton.Focus();
            }
        });
    }

    /// <summary>What the card says, and whether it has Restart Now; while an update starts, in every window that it does.</summary>
    private void FillUpdateCard(UpdateResult.Ready ready)
    {
        UpdateCardTitle.Text = $"GlitchPipe {ready.Tag} is ready";
        UpdateRestartButton.IsEnabled = !_updating;
        UpdateCardBad.Text = _updateFailed ?? string.Empty;
        UpdateCardBad.Visibility = _updateFailed is null ? Visibility.Collapsed : Visibility.Visible;
        if (_updating)
        {
            UpdateCardDetail.Text = $"starting {ready.Tag} · this copy closes once that one runs";
            return;
        }

        string currentExe = Environment.ProcessPath ?? string.Empty;
        string current = UpdateCheck.VersionSwitch() ?? AppVersion.Current();
        if (CanWriteBeside(currentExe))
        {
            UpdateCardDetail.Text =
                $"downloaded and signature checked · you have {current} · your tabs reconnect after the restart";
            UpdateRestartButton.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateCardDetail.Text = $"can't replace {currentExe}: no write access · download it from the releases page";
            UpdateRestartButton.Visibility = Visibility.Collapsed;
        }
    }

    private static bool CanWriteBeside(string exePath)
    {
        string? folder = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(folder))
        {
            return false;
        }

        string probe = Path.Combine(folder, $".update-write-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probe))
            {
            }

            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private async void UpdateRestart_Click(object sender, RoutedEventArgs e)
    {
        if (_updateReady is not { } ready)
        {
            return;
        }

        if (Environment.ProcessPath is not { } currentExe)
        {
            _updateFailed = "the running exe's path is unknown";
            FillUpdateCard(ready);
            return;
        }

        _updateFailed = null;
        SetUpdating(true, ready);
        try
        {
            RecordTabs();
            LastTabs.Flush();
            IReadOnlyList<string> keys = UpdateCheck.PublicKeys();
            await Task.Run(() => UpdateSwap.Apply(ready.Tag, currentExe, ready.ExePath, ready.Signature, keys)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            _updateFailed = ex.Message;
            SetUpdating(false, ready);
            OpenUpdateCard(focus: _updateCard?.HasKeyboard == true);
            Live.Announce(UpdateCardBad);
            return;
        }
        finally
        {
            _updating = false;
        }

        // Restart Now asks nothing: an edit not yet on the server is listed for
        // the next start, as logoff lists it (review F024).
        foreach (MainWindow window in AppWindows.All)
        {
            window.SaveUnsentEdits();
        }

        QuitAll(false);
    }

    private static void SetUpdating(bool updating, UpdateResult.Ready ready)
    {
        _updating = updating;
        foreach (MainWindow window in AppWindows.All)
        {
            window.FillUpdateCard(ready);
            window.ShowUpdatePill();
        }
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        _updateDismissed = true;
        foreach (MainWindow window in AppWindows.All)
        {
            window._updateCard?.Close();
            window.ShowUpdatePill();
        }
    }

    private async void UpdateNews_Click(object sender, RoutedEventArgs e)
    {
        if (_updateReady?.PageUrl is { Length: > 0 } page && !await LinkOpener.OpenAsync(page))
        {
            UpdateCardBad.Text = "cannot open the link";
            UpdateCardBad.Visibility = Visibility.Visible;
        }
    }
}
