using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ssh.Tests;

/// <summary>
/// Drives the real Ssh.App.exe for the acceptance tests without the keyboard
/// or mouse: WPF controls through UI Automation patterns, the terminal page
/// through the WebView2 DevTools protocol. The app gets its own WebView2
/// profile and a temporary known_hosts, so the user's own state is untouched
/// (recent.json is restored by the tests).
/// </summary>
internal sealed class AppDriver : IAsyncDisposable
{
    private readonly Process _process;
    private readonly int _cdpPort;
    private readonly Dictionary<string, Cdp> _pages = [];
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private AppDriver(Process process, int cdpPort, string directory, AutomationElement window)
    {
        _process = process;
        _cdpPort = cdpPort;
        Directory_ = directory;
        Window = window;
    }

    public AutomationElement Window { get; }

    public string Directory_ { get; }

    public string KnownHostsPath => Path.Combine(Directory_, "known_hosts");

    public int ProcessId => _process.Id;

    /// <summary>Host-key prompts ConnectAsync answered with Yes.</summary>
    public int HostKeyPrompts { get; private set; }

    public static async Task<AppDriver> StartAsync(string exe, string directory, IDictionary<string, string>? env = null)
    {
        int port = FreePort();
        var info = new ProcessStartInfo(exe) { UseShellExecute = false };
        info.Environment["SSH_KNOWN_HOSTS"] = Path.Combine(directory, "known_hosts");
        info.Environment["WEBVIEW2_USER_DATA_FOLDER"] = Path.Combine(directory, "webview");
        info.Environment["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"] = $"--remote-debugging-port={port}";
        foreach (KeyValuePair<string, string> pair in env ?? new Dictionary<string, string>())
        {
            info.Environment[pair.Key] = pair.Value;
        }

        Process process = Process.Start(info) ?? throw new InvalidOperationException("app did not start");
        for (int i = 0; i < 120 && process.MainWindowHandle == IntPtr.Zero && !process.HasExited; i++)
        {
            await Task.Delay(250);
            process.Refresh();
        }

        if (process.MainWindowHandle == IntPtr.Zero)
        {
            process.Kill();
            throw new InvalidOperationException("no main window within 30 s");
        }

        var driver = new AppDriver(process, port, directory, AutomationElement.FromHandle(process.MainWindowHandle));
        // The handle exists before the first layout; wait for the connect row.
        await WaitAsync(() => driver.Find("TargetField") is { Current.IsEnabled: true }, TimeSpan.FromSeconds(15), "the connect row");
        return driver;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // ------------------------------------------------------------------ WPF

    public AutomationElement? Find(string automationId) =>
        Window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));

    public AutomationElement Get(string automationId) =>
        Find(automationId) ?? throw new InvalidOperationException($"{automationId} not found");

    public string Text(string automationId) => Find(automationId)?.Current.Name ?? string.Empty;

    public void SetValue(string automationId, string value) =>
        ((ValuePattern)Get(automationId).GetCurrentPattern(ValuePattern.Pattern)).SetValue(value);

    public void Invoke(string automationId) =>
        ((InvokePattern)Get(automationId).GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    public bool IsShown(string automationId) => Find(automationId) is { } element && !element.Current.IsOffscreen;

    public void SelectAuth(string name)
    {
        AutomationElement combo = Get("AuthCombo");
        var expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        expand.Expand();
        AutomationElement item = combo.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name))
            ?? throw new InvalidOperationException($"auth item {name} not found");
        ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        expand.Collapse();
    }

    /// <summary>The tab pills. The window always has one, so an empty answer
    /// means the tree was being rebuilt: ask again.</summary>
    public AutomationElement[] Pills()
    {
        for (int attempt = 0; ; attempt++)
        {
            AutomationElement[] pills =
                [.. Window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TabPill")).Cast<AutomationElement>()];
            if (pills.Length > 0 || attempt == 40)
            {
                return pills;
            }

            Thread.Sleep(50);
        }
    }

    /// <summary>Title and badge words inside a tab pill, e.g. "sshtest@127.0.0.1 closed".</summary>
    public static string PillText(AutomationElement pill) => string.Join(
        ' ',
        pill.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .Select(e => e.Current.Name)
            .Where(n => n.Length > 0));

    public static void Click(AutomationElement element) =>
        ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    /// <summary>The app's native MessageBox, if one is open.</summary>
    public AutomationElement? Dialog()
    {
        var condition = new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id),
            new PropertyCondition(AutomationElement.ClassNameProperty, "#32770"));
        return AutomationElement.RootElement.FindFirst(TreeScope.Children, condition)
            ?? Window.FindFirst(TreeScope.Descendants, condition);
    }

    public async Task<AutomationElement> WaitDialogAsync(TimeSpan timeout)
    {
        AutomationElement? dialog = null;
        try
        {
            await WaitAsync(() => (dialog = Dialog()) is not null, timeout, "a dialog");
        }
        catch (TimeoutException ex)
        {
            string windows = string.Join("; ", AutomationElement.RootElement
                .FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, _process.Id))
                .Cast<AutomationElement>()
                .Select(w => $"{w.Current.ClassName} '{w.Current.Name}'"));
            throw new TimeoutException($"{ex.Message}; the app's windows: {windows}", ex);
        }

        return dialog!;
    }

    public static string DialogText(AutomationElement dialog) => string.Join(
        ' ',
        dialog.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .Select(e => e.Current.Name));

    public static AutomationElement DialogButton(AutomationElement dialog, string name) =>
        dialog.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, name)))
        ?? throw new InvalidOperationException($"dialog button {name} not found");

    public static async Task WaitAsync(Func<bool> condition, TimeSpan timeout, string what)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            try
            {
                if (condition())
                {
                    return;
                }
            }
            catch (ElementNotAvailableException)
            {
                // The tree changed under us; ask again.
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"timed out after {timeout.TotalSeconds:0} s waiting for {what}");
    }

    /// <summary>
    /// Fills the connect row, presses Connect and answers a host-key prompt
    /// with Yes if one appears. Returns the status line once it settles.
    /// </summary>
    public async Task<string> ConnectAsync(string target, string? password = null, string? keyPath = null, bool expectConnected = true)
    {
        SetValue("TargetField", target);
        if (password is not null)
        {
            SelectAuth("password");
            SetValue("PasswordField", password);
        }
        else
        {
            SelectAuth("key");
            SetValue("KeyPathField", keyPath!);
        }

        return await PressConnectAsync(expectConnected, target);
    }

    /// <summary>
    /// Presses Connect, answers a host-key prompt with Yes, and waits until the
    /// tab is connected or shows a new message.
    /// </summary>
    public async Task<string> PressConnectAsync(bool expectConnected = true, string target = "")
    {
        string before = Text("MessageLine");
        Invoke("ConnectButton");
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            // Only an ordinary first-connection prompt is accepted here. Any
            // other dialog (e.g. a new key type for a known host) is left for
            // the test to read and answer.
            if (Dialog() is { } dialog && DialogText(dialog).Contains("first connection to", StringComparison.Ordinal))
            {
                Click(DialogButton(dialog, "Yes"));
                HostKeyPrompts++;
                await Task.Delay(200);
                continue;
            }

            string status = Text("StatusLine");
            if (status.StartsWith("connected", StringComparison.Ordinal))
            {
                return status;
            }

            string message = Text("MessageLine");
            bool settled = Find("ConnectButton") is { Current.IsEnabled: true };
            if (!expectConnected && settled && message.Length > 0 &&
                (message != before || watch.Elapsed > TimeSpan.FromSeconds(3)))
            {
                return status;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"connect to {target} did not settle: status '{Text("StatusLine")}', message '{Text("MessageLine")}'");
    }

    public void Resize(double width, double height)
    {
        var transform = (TransformPattern)Window.GetCurrentPattern(TransformPattern.Pattern);
        transform.Resize(width, height);
    }

    public void Close() => ((WindowPattern)Window.GetCurrentPattern(WindowPattern.Pattern)).Close();

    public bool HasExited => _process.HasExited;

    // ----------------------------------------------------------- terminal

    /// <summary>The DevTools connection to the visible tab's terminal page.</summary>
    public async Task<Cdp> ActivePageAsync()
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            foreach (Cdp page in await PagesAsync())
            {
                if (await page.EvalAsync<string>("document.visibilityState") == "visible")
                {
                    return page;
                }
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("no visible terminal page");
    }

    public async Task<IReadOnlyList<Cdp>> PagesAsync()
    {
        string json = await Http.GetStringAsync(new Uri($"http://127.0.0.1:{_cdpPort}/json/list"));
        var pages = new List<Cdp>();
        foreach (JsonElement target in JsonElement.Parse(json).EnumerateArray())
        {
            if (target.GetProperty("type").GetString() != "page" ||
                target.GetProperty("url").GetString()?.StartsWith("https://ssh.term/", StringComparison.Ordinal) != true)
            {
                continue;
            }

            string socket = target.GetProperty("webSocketDebuggerUrl").GetString()!;
            if (!_pages.TryGetValue(socket, out Cdp? page))
            {
                page = await Cdp.ConnectAsync(socket);
                _ = await page.SendAsync("Emulation.setFocusEmulationEnabled", new { enabled = true });
                _pages[socket] = page;
            }

            pages.Add(page);
        }

        return pages;
    }

    /// <summary>Process and WebView2 working set (or private bytes), in MB.</summary>
    public double WorkingSetMb(bool privateBytes = false)
    {
        _process.Refresh();
        long total = privateBytes ? _process.PrivateMemorySize64 : _process.WorkingSet64;
        string profile = Path.Combine(Directory_, "webview");
        foreach (Process child in Process.GetProcessesByName("msedgewebview2"))
        {
            try
            {
                if (CommandLine(child.Id)?.Contains(profile, StringComparison.OrdinalIgnoreCase) == true)
                {
                    total += privateBytes ? child.PrivateMemorySize64 : child.WorkingSet64;
                }
            }
            catch (InvalidOperationException)
            {
                // Exited while we looked.
            }
        }

        return total / (1024.0 * 1024.0);
    }

    private static readonly Dictionary<int, string?> CommandLines = [];

    private static string? CommandLine(int pid)
    {
        if (CommandLines.TryGetValue(pid, out string? cached))
        {
            return cached;
        }

        var info = new ProcessStartInfo("powershell", $"-NoProfile -Command \"(Get-CimInstance Win32_Process -Filter 'ProcessId={pid}').CommandLine\"")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process query = Process.Start(info)!;
        string line = query.StandardOutput.ReadToEnd();
        query.WaitForExit();
        CommandLines[pid] = line;
        return line;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (Cdp page in _pages.Values)
        {
            page.Dispose();
        }

        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }

        _process.Dispose();
    }
}

/// <summary>Minimal Chrome DevTools Protocol client for one page.</summary>
internal sealed class Cdp : IDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _id;

    public static async Task<Cdp> ConnectAsync(string url)
    {
        var cdp = new Cdp();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await cdp._socket.ConnectAsync(new Uri(url), timeout.Token);
        return cdp;
    }

    public async Task<JsonElement> SendAsync(string method, object? parameters = null)
    {
        await _gate.WaitAsync();
        try
        {
            int id = ++_id;
            byte[] request = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters ?? new { } });
            await _socket.SendAsync(request, WebSocketMessageType.Text, true, CancellationToken.None);

            byte[] buffer = new byte[1 << 16];
            while (true)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer, CancellationToken.None);
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                using JsonDocument document = JsonDocument.Parse(message.ToArray());
                JsonElement root = document.RootElement;
                if (!root.TryGetProperty("id", out JsonElement responseId) || responseId.GetInt32() != id)
                {
                    continue; // an event
                }

                if (root.TryGetProperty("error", out JsonElement error))
                {
                    throw new InvalidOperationException($"{method}: {error}");
                }

                return root.GetProperty("result").Clone();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T?> EvalAsync<T>(string expression)
    {
        JsonElement result = await SendAsync("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise = true });
        if (result.TryGetProperty("exceptionDetails", out JsonElement exception))
        {
            throw new InvalidOperationException($"{expression}: {exception}");
        }

        JsonElement value = result.GetProperty("result");
        return value.TryGetProperty("value", out JsonElement v) ? v.Deserialize<T>() : default;
    }

    public async Task TypeAsync(string text)
    {
        _ = await EvalAsync<object>("window.sshFocus()");
        _ = await SendAsync("Input.insertText", new { text });
    }

    public async Task KeyAsync(string key, string code, int virtualKey, int modifiers = 0, string? text = null)
    {
        _ = await EvalAsync<object>("window.sshFocus()");
        _ = await SendAsync("Input.dispatchKeyEvent", new
        {
            type = text is null ? "rawKeyDown" : "keyDown",
            key,
            code,
            windowsVirtualKeyCode = virtualKey,
            modifiers,
            text = text ?? string.Empty,
        });
        _ = await SendAsync("Input.dispatchKeyEvent", new { type = "keyUp", key, code, windowsVirtualKeyCode = virtualKey, modifiers });
    }

    public Task EnterAsync() => KeyAsync("Enter", "Enter", 13, text: "\r");

    public Task EscapeAsync() => KeyAsync("Escape", "Escape", 27, text: "\u001b");

    public Task CtrlAsync(char letter, bool shift = false) =>
        KeyAsync(letter.ToString(), "Key" + char.ToUpperInvariant(letter), char.ToUpperInvariant(letter), shift ? 10 : 2);

    public async Task RunAsync(string command)
    {
        await TypeAsync(command);
        await EnterAsync();
    }

    public Task<bool> ContainsAsync(string marker) =>
        EvalAsync<bool>($"window.sshProbe().buffer.includes({JsonSerializer.Serialize(marker)})");

    public async Task WaitForAsync(string marker, TimeSpan? timeout = null)
    {
        var watch = Stopwatch.StartNew();
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(15);
        while (watch.Elapsed < limit)
        {
            if (await ContainsAsync(marker))
            {
                return;
            }

            await Task.Delay(50);
        }

        string buffer = await EvalAsync<JsonElement>("window.sshProbe()") is { ValueKind: JsonValueKind.Object } probe
            ? probe.GetProperty("buffer").GetString() ?? string.Empty
            : string.Empty;
        throw new TimeoutException($"'{marker}' not in the terminal after {limit.TotalSeconds:0} s. Tail:\n{Tail(buffer, 15)}");
    }

    private static string Tail(string text, int lines) =>
        string.Join('\n', text.TrimEnd().Split('\n').TakeLast(lines));

    /// <summary>Screenshot of the page and the cell grid geometry, for pixel checks.</summary>
    public async Task<TerminalPixels> CaptureAsync()
    {
        JsonElement geometry = await EvalAsync<JsonElement>("window.sshGeometry()");
        JsonElement shot = await SendAsync("Page.captureScreenshot", new { format = "png" });
        byte[] png = Convert.FromBase64String(shot.GetProperty("data").GetString()!);
        return new TerminalPixels(png, geometry);
    }

    public void Dispose()
    {
        _socket.Dispose();
        _gate.Dispose();
    }
}

internal sealed class TerminalPixels
{
    private readonly byte[] _pixels;
    private readonly int _stride;
    private readonly double _left;
    private readonly double _top;
    private readonly double _cellWidth;
    private readonly double _cellHeight;
    private readonly double _dpr;

    public TerminalPixels(byte[] png, JsonElement geometry)
    {
        using var stream = new MemoryStream(png);
        BitmapSource frame = new FormatConvertedBitmap(
            BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0],
            PixelFormats.Bgra32,
            null,
            0);
        Width = frame.PixelWidth;
        Height = frame.PixelHeight;
        _stride = Width * 4;
        _pixels = new byte[_stride * Height];
        frame.CopyPixels(_pixels, _stride, 0);

        _left = geometry.GetProperty("left").GetDouble();
        _top = geometry.GetProperty("top").GetDouble();
        Columns = geometry.GetProperty("cols").GetInt32();
        Rows = geometry.GetProperty("rows").GetInt32();
        _cellWidth = geometry.GetProperty("width").GetDouble() / Columns;
        _cellHeight = geometry.GetProperty("height").GetDouble() / Rows;
        _dpr = geometry.GetProperty("dpr").GetDouble();
    }

    public int Width { get; }

    public int Height { get; }

    public int Columns { get; }

    public int Rows { get; }

    /// <summary>The colour at the centre of a viewport cell, as #RRGGBB.</summary>
    public string Cell(int column, int row)
    {
        int x = (int)((_left + ((column + 0.5) * _cellWidth)) * _dpr);
        int y = (int)((_top + ((row + 0.5) * _cellHeight)) * _dpr);
        int i = (y * _stride) + (x * 4);
        return $"#{_pixels[i + 2]:X2}{_pixels[i + 1]:X2}{_pixels[i]:X2}";
    }
}
