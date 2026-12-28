using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace Ssh.App;

/// <summary>A local program could not be started (PLAN.md 3.15).</summary>
public sealed class LocalShellException(string message) : Exception(message);

/// <summary>
/// One local program running under a Windows pseudo console (PLAN.md 3.15):
/// output bytes in order, <see cref="Write"/>, <see cref="Resize"/>, and an end.
/// The bundled <c>conpty.dll</c> runs it first; kernel32's own is the fallback.
/// </summary>
public sealed class LocalShell : IShellInput, IAsyncDisposable
{
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int StartfUseStdHandles = 0x100;
    private const uint Infinite = 0xFFFFFFFF;
    private static readonly nint PseudoConsoleAttribute = 0x00020016;

    private static readonly Lock BundleGate = new();
    private static readonly ConPty WindowsConPty = new(CreatePseudoConsoleWindows, ResizePseudoConsoleWindows, ClosePseudoConsoleWindows);
    private static bool _bundleTried;
    private static ConPty? _bundle;

    /// <summary>Windows' environment as the app started: what the app's own has beyond it was set for the app only.</summary>
    private static readonly Lazy<Dictionary<string, string>?> WindowsAtStart = new(WindowsEnvironment);

    private readonly ConPty _conpty;
    private readonly nint _pseudoConsole;
    private readonly SafeProcessHandle _process;
    private readonly Channel<byte[]> _incoming =
        Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    /// <summary>Input waiting for the program; its Full says what was dropped, as an SSH tab's does (review F108).</summary>
    public InputBacklog Backlog { get; } = new(8 * 1024 * 1024);

    /// <summary>Held while the console is resized or closed, so a resize never uses a freed console.</summary>
    private readonly Lock _consoleGate = new();

    /// <summary>The program's input pipe; only <see cref="DisposeAsync"/> closes it.</summary>
    private readonly SafeFileHandle _input;

    /// <summary>The program's output pipe; only <see cref="DisposeAsync"/> closes it.</summary>
    private readonly SafeFileHandle _output;

    /// <summary>Read and set only under <see cref="_consoleGate"/>.</summary>
    private bool _pseudoClosed;
    private int _disposed;
    private int _exitedRaised;
    private volatile bool _ended;
    private Task? _reader;

    private LocalShell(
        ConPty conpty,
        bool bundled,
        nint pseudoConsole,
        SafeProcessHandle process,
        nint inputWrite,
        nint outputRead,
        string commandLine,
        string folder,
        string programName)
    {
        _conpty = conpty;
        Bundled = bundled;
        _pseudoConsole = pseudoConsole;
        _process = process;
        _input = new SafeFileHandle(inputWrite, ownsHandle: true);
        _output = new SafeFileHandle(outputRead, ownsHandle: true);
        CommandLine = commandLine;
        Folder = folder;
        ProgramName = programName;
        _ = Task.Run(WriteLoopAsync);
    }

    /// <summary>Raised on the reader thread, in order, with the bytes as ConPTY wrote them.</summary>
    public event SessionDataHandler? DataReceived;

    /// <summary>Raised once with the exit code, after the reader delivered the last output.</summary>
    public event Action<int>? Exited;

    public string CommandLine { get; }

    public string Folder { get; }

    /// <summary>The program's file name without its extension: <c>pwsh</c>, <c>wsl</c>.</summary>
    public string ProgramName { get; }

    /// <summary>True when the bundled <c>conpty.dll</c> runs this shell; false on kernel32's.</summary>
    public bool Bundled { get; }

    /// <summary>Test seam; the app never sets it. True skips the bundled copy.</summary>
    internal static bool ForceWindowsConPty { get; set; }

    /// <summary>Reads Windows' environment for the tabs to compare with: at the app's start, off the window's thread.</summary>
    public static void NoteEnvironment() => _ = WindowsAtStart.Value;

    /// <summary>
    /// Starts a program in <paramref name="startIn"/>. The arguments are already
    /// expanded and defaulted by the caller, as Windows Terminal does.
    /// </summary>
    public static LocalShell Open(
        string commandLine,
        string startIn,
        IReadOnlyList<KeyValuePair<string, string>> environment,
        uint columns,
        uint rows)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        ArgumentNullException.ThrowIfNull(startIn);
        string programName = ProgramNameOf(commandLine);

        if (!Directory.Exists(startIn))
        {
            throw new LocalShellException($"start folder not found: {startIn}");
        }

        ConPty? bundle = ForceWindowsConPty ? null : BundledCopies();
        ConPty conpty = bundle ?? WindowsConPty;
        bool bundled = bundle is not null;

        nint inputRead = 0;
        nint inputWrite = 0;
        nint outputRead = 0;
        nint outputWrite = 0;
        nint pseudoConsole = 0;
        nint attributes = 0;
        ProcessInformation process = default;
        try
        {
            if (!CreatePipe(out inputRead, out inputWrite, 0, 0) ||
                !CreatePipe(out outputRead, out outputWrite, 0, 0))
            {
                throw Failed(programName, "a pipe");
            }

            Coord size = Size(columns, rows);
            int result = conpty.Create(size, inputRead, outputWrite, 0, out pseudoConsole);
            if (result < 0 && bundled)
            {
                // The bundled copy loaded but refused: Windows' own gets the same pipes.
                conpty = WindowsConPty;
                bundled = false;
                result = conpty.Create(size, inputRead, outputWrite, 0, out pseudoConsole);
            }

            if (result < 0)
            {
                throw new LocalShellException($"cannot start {programName}: pseudo console failed (0x{(uint)result:X8})");
            }

            Close(inputRead);
            inputRead = 0;
            Close(outputWrite);
            outputWrite = 0;

            attributes = AttributeList(pseudoConsole, programName);
            var startup = new StartupInfoExW
            {
                StartupInfo = new StartupInfoW
                {
                    cb = Marshal.SizeOf<StartupInfoExW>(),
                    dwFlags = StartfUseStdHandles,
                },
                lpAttributeList = attributes,
            };

            SortedDictionary<string, string>? variables = TabEnvironment(environment);
            char[]? block = EnvironmentBlock(variables);
            GCHandle pinned = default;
            nint command = Marshal.StringToHGlobalUni(commandLine);
            try
            {
                nint environmentPointer = 0;
                if (block is not null)
                {
                    pinned = GCHandle.Alloc(block, GCHandleType.Pinned);
                    environmentPointer = pinned.AddrOfPinnedObject();
                }

                if (!CreateProcessW(
                        Resolved(commandLine, variables?.GetValueOrDefault("PATH")),
                        command,
                        0,
                        0,
                        false,
                        ExtendedStartupInfoPresent | CreateUnicodeEnvironment,
                        environmentPointer,
                        startIn,
                        ref startup,
                        out process))
                {
                    throw Failed(programName, new Win32Exception(Marshal.GetLastWin32Error()).Message);
                }
            }
            finally
            {
                if (pinned.IsAllocated)
                {
                    pinned.Free();
                }

                Marshal.FreeHGlobal(command);
            }

            Close(process.hThread);
            var handle = new SafeProcessHandle(process.hProcess, ownsHandle: true);
            process.hThread = 0;
            process.hProcess = 0;
            var shell = new LocalShell(conpty, bundled, pseudoConsole, handle, inputWrite, outputRead, commandLine, startIn, programName);
            inputWrite = 0;
            outputRead = 0;
            pseudoConsole = 0;
            return shell;
        }
        catch (Exception ex) when (ex is not LocalShellException)
        {
            throw Failed(programName, ex.Message);
        }
        finally
        {
            Close(inputRead);
            Close(inputWrite);
            Close(outputRead);
            Close(outputWrite);
            if (pseudoConsole != 0)
            {
                SafeClosePseudoConsole(conpty, pseudoConsole);
            }

            if (attributes != 0)
            {
                DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }

            if (process.hProcess != 0)
            {
                Close(process.hProcess);
            }
        }
    }

    /// <summary>Starts the reader and the exit wait. Call once, after subscribing.</summary>
    public void StartReading()
    {
        if (_reader is not null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _reader = Task.Factory.StartNew(ReadLoop, this, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        // A thread of its own too: it waits as long as the program runs.
        _ = Task.Factory.StartNew(WaitForExit, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>
    /// Resizes the pseudo console; a no-op once the shell is closed. It never
    /// waits: while a close is running it skips, since the bundled close can
    /// take seconds and this runs on the UI thread.
    /// </summary>
    public void Resize(uint columns, uint rows)
    {
        if (!_consoleGate.TryEnter())
        {
            return;
        }

        try
        {
            if (_pseudoClosed || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _ = _conpty.Resize(_pseudoConsole, Size(columns, rows));
        }
        finally
        {
            _consoleGate.Exit();
        }
    }

    /// <inheritdoc/>
    public bool Write(byte[] data, bool takeOwnership = false)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0 || _ended || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        if (!Backlog.TryReserve(data.Length))
        {
            return false;
        }

        byte[] queued = takeOwnership ? data : data.ToArray();
        if (!_incoming.Writer.TryWrite(queued))
        {
            Backlog.Release(queued.Length);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Ends the pseudo console and releases everything; idempotent. It never
    /// kills the program: closing the console is what ends it, as Windows
    /// Terminal does. The bundled copy's close waits for OpenConsole.exe, so it
    /// never runs on the caller's thread's time.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ended = true;
        _ = _incoming.Writer.TryComplete();

        Task close = Task.Run(ClosePseudoConsoleOnce);
        try
        {
            await close.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A program that ignores the close gives up the wait, not the tab.
        }

        // SafeHandle defers the real close until a read or write in progress
        // returns, so Windows cannot hand the number to something else meanwhile.
        _input.Dispose();
        _output.Dispose();
        _process.Dispose();
    }

    /// <summary>
    /// The settings' program with <c>%VAR%</c> expanded. A program whose path
    /// gets a blank that way is put in quotes: without them its name would end
    /// at the blank, and Windows would try what stands before it first. Told from
    /// the text alone: the window's thread asks, and the path may be on a share
    /// that does not answer. A variable that holds a whole command line stays.
    /// </summary>
    public static string Expand(string program)
    {
        ArgumentNullException.ThrowIfNull(program);
        string typed = program.Trim();
        int end = typed.IndexOfAny([' ', '\t']);
        string word = end < 0 ? typed : typed[..end];
        string path = Environment.ExpandEnvironmentVariables(word);

        // A path when the variable is one of its folders, or when its only .exe ends it.
        bool isPath = word.Contains(@"%\", StringComparison.Ordinal)
            || path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) == path.Length - 4;
        return isPath && path.Contains(' ', StringComparison.Ordinal) && !path.Contains('"', StringComparison.Ordinal) && Path.IsPathFullyQualified(path)
            ? $"\"{path}\"{(end < 0 ? string.Empty : Environment.ExpandEnvironmentVariables(typed[end..]))}"
            : Environment.ExpandEnvironmentVariables(typed).Trim();
    }

    /// <summary>The first token of a command line, its file name without extension.</summary>
    public static string ProgramNameOf(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        ReadOnlySpan<char> text = commandLine.AsSpan().TrimStart();
        if (text.IsEmpty)
        {
            return "";
        }

        ReadOnlySpan<char> token = text;
        if (text[0] == '"')
        {
            ReadOnlySpan<char> rest = text[1..];
            int end = rest.IndexOf('"');
            token = end < 0 ? rest : rest[..end];
        }
        else
        {
            int end = text.IndexOfAny(' ', '\t');
            if (end >= 0)
            {
                token = text[..end];
            }
        }

        if (token.IsEmpty)
        {
            return "";
        }

        return Path.GetFileNameWithoutExtension(Path.GetFileName(token.ToString()));
    }

    /// <summary>Decimal for 0…65535; an NTSTATUS such as Ctrl+Break's as <c>0x</c> and eight hex digits.</summary>
    public static string ExitCodeText(int code) =>
        code is >= 0 and <= 65535
            ? code.ToString(CultureInfo.InvariantCulture)
            : "0x" + ((uint)code).ToString("X8", CultureInfo.InvariantCulture);

    /// <summary>PowerShell 7 when it is on the path, else Windows PowerShell when it is, else cmd.</summary>
    public static string DefaultProgram(Func<string, bool> onPath)
    {
        ArgumentNullException.ThrowIfNull(onPath);
        return onPath("pwsh.exe") ? "pwsh.exe" : onPath("powershell.exe") ? "powershell.exe" : "cmd.exe";
    }

    /// <summary>Whether <paramref name="fileName"/> is found where <see cref="Resolve"/> looks.</summary>
    public static bool IsOnPath(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        return Resolve(fileName) is not null;
    }

    /// <summary>
    /// A bare program name as a full path from System32, the Windows folder or
    /// an absolute PATH entry, never the app's or the current folder, which
    /// Windows' own search tries first (PLAN.md 3.15 "on the path", review F057).
    /// Null when not found there, or for a name with a folder. Without a
    /// <paramref name="path"/> the app's own PATH is searched, and
    /// <paramref name="extensions"/> are those tried for a name without one.
    /// </summary>
    internal static string? Resolve(string fileName, string? path = null, IEnumerable<string>? extensions = null)
    {
        if (fileName.Length == 0 || fileName.IndexOfAny(['\\', '/', ':']) >= 0)
        {
            return null;
        }

        string[] names = Path.HasExtension(fileName) ? [fileName] : [.. (extensions ?? [".exe", string.Empty]).Select(extension => fileName + extension)];
        IEnumerable<string> folders = new[] { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) }
            .Concat((path ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(folder => folder.Trim('"'))
                .Where(Path.IsPathFullyQualified));
        foreach (string folder in folders)
        {
            foreach (string name in names)
            {
                string candidate = Path.Combine(folder, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>The program CreateProcessW starts: a bare .exe name resolved; else as Windows finds it.</summary>
    private static string? Resolved(string commandLine, string? searched)
    {
        ReadOnlySpan<char> text = commandLine.AsSpan().TrimStart();
        ReadOnlySpan<char> token = text.Length > 0 && text[0] == '"'
            ? text[1..] is var rest && rest.IndexOf('"') is int end and >= 0 ? rest[..end] : text[1..]
            : text.IndexOfAny(' ', '\t') is int blank and >= 0 ? text[..blank] : text;
        return Resolve(token.ToString(), searched) is { } path && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private static Coord Size(uint columns, uint rows) => new()
    {
        X = (short)Math.Clamp(columns, 1u, 32767u),
        Y = (short)Math.Clamp(rows, 1u, 32767u),
    };

    private static LocalShellException Failed(string programName, string message) =>
        new($"cannot start {programName}: {message}");

    private static void ReadLoop(object? state)
    {
        var shell = (LocalShell)state!;

        // No stream over the pipe: the handle has one owner, DisposeAsync.
        // A pipe has no position, so the offset is ignored.
        byte[] buffer = new byte[Session.ShellBufferSize];
        while (true)
        {
            int read;
            try
            {
                read = RandomAccess.Read(shell._output, buffer, 0);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return;
            }

            if (read <= 0)
            {
                return;
            }

            shell.DataReceived?.Invoke(buffer.AsSpan(0, read));
        }
    }

    private async Task WriteLoopAsync()
    {
        // Like the reader: no stream, so DisposeAsync alone closes the handle.
        await foreach (byte[] chunk in _incoming.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                RandomAccess.Write(_input, chunk, 0);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _ended = true;
            }
            finally
            {
                Backlog.Release(chunk.Length);
            }
        }
    }

    private void WaitForExit()
    {
        try
        {
            _ = WaitForSingleObject(_process, Infinite);
            if (!GetExitCodeProcess(_process, out uint code))
            {
                code = 0;
            }

            _ended = true;

            // Closing the console lets conhost flush and ends the output pipe.
            ClosePseudoConsoleOnce();
            try
            {
                _reader?.Wait(TimeSpan.FromSeconds(10));
            }
            catch (AggregateException)
            {
                // An output handler threw and ended the reader: the program
                // has still exited, and the tab must still hear of it.
            }

            if (Volatile.Read(ref _disposed) == 0 && Interlocked.Exchange(ref _exitedRaised, 1) == 0)
            {
                Exited?.Invoke((int)code);
            }
        }
        catch (ObjectDisposedException)
        {
            // Disposed while the program was still running: nothing to raise.
        }
    }

    /// <summary>Closes the console exactly once, holding the gate so no resize runs meanwhile.</summary>
    private void ClosePseudoConsoleOnce()
    {
        lock (_consoleGate)
        {
            if (_pseudoClosed)
            {
                return;
            }

            _pseudoClosed = true;
            SafeClosePseudoConsole(_conpty, _pseudoConsole);
        }
    }

    private static void SafeClosePseudoConsole(ConPty conpty, nint pseudoConsole)
    {
        try
        {
            conpty.Close(pseudoConsole);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or DllNotFoundException)
        {
            // The console is gone either way.
        }
    }

    private static void Close(nint handle)
    {
        if (handle != 0)
        {
            _ = CloseHandle(handle);
        }
    }

    /// <summary>
    /// Windows' environment as it is now, so that a program installed since the
    /// app started is found, then what was set only for the app, then
    /// <paramref name="environment"/> (PLAN.md 3.15). When Windows does not give
    /// it, the app's own; null inherits that.
    /// </summary>
    internal static SortedDictionary<string, string>? TabEnvironment(IReadOnlyList<KeyValuePair<string, string>> environment)
    {
        Dictionary<string, string>? atStart = WindowsAtStart.Value;
        Dictionary<string, string>? now = atStart is null ? null : WindowsEnvironment();
        if (now is null && environment.Count == 0)
        {
            return null;
        }

        SortedDictionary<string, string> merged = new(now ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string name || entry.Value is not string value)
            {
                continue;
            }

            if (now is null || atStart is null)
            {
                merged[name] = value;
                continue;
            }

            string? before = atStart.GetValueOrDefault(name);
            if (value != before)
            {
                merged[name] = string.Equals(name, "PATH", StringComparison.OrdinalIgnoreCase)
                    ? PathWithOwn(value, before ?? string.Empty, now.GetValueOrDefault(name) ?? string.Empty)
                    : value;
            }
        }

        foreach (KeyValuePair<string, string> pair in environment)
        {
            merged[pair.Key] = pair.Value;
        }

        return merged;
    }

    /// <summary>
    /// Windows' PATH as it is now with the folders that only the app's own has,
    /// those in front of Windows' in front. One taken out of Windows' since the
    /// app started is not the app's.
    /// </summary>
    private static string PathWithOwn(string own, string atStart, string now)
    {
        HashSet<string> windows = new(Folders(atStart).Concat(Folders(now)).Select(Plain), StringComparer.OrdinalIgnoreCase);
        List<string> front = [];
        List<string> behind = [];
        bool passed = false;
        foreach (string folder in Folders(own))
        {
            if (windows.Contains(Plain(folder)))
            {
                passed = true;
            }
            else
            {
                (passed ? behind : front).Add(folder);
            }
        }

        return string.Join(';', [.. front, .. Folders(now), .. behind]);

        static string[] Folders(string path) => path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        static string Plain(string folder) => folder.Trim('"').TrimEnd('\\');
    }

    /// <summary>The machine's and the user's variables as Windows gives them to a new program now; null when it does not.</summary>
    private static Dictionary<string, string>? WindowsEnvironment()
    {
        nint block = 0;
        try
        {
            using WindowsIdentity user = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
            if (!CreateEnvironmentBlock(out block, user.AccessToken, false))
            {
                return null;
            }

            Dictionary<string, string> variables = new(StringComparer.OrdinalIgnoreCase);
            nint at = block;
            while (Marshal.PtrToStringUni(at) is { Length: > 0 } entry)
            {
                int equals = entry.IndexOf('=', StringComparison.Ordinal);
                if (equals > 0)
                {
                    variables[entry[..equals]] = entry[(equals + 1)..];
                }

                at += (entry.Length + 1) * sizeof(char);
            }

            return variables.Count > 0 ? variables : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
        finally
        {
            if (block != 0)
            {
                _ = DestroyEnvironmentBlock(block);
            }
        }
    }

    private static char[]? EnvironmentBlock(SortedDictionary<string, string>? variables)
    {
        if (variables is null)
        {
            return null;
        }

        var block = new StringBuilder();
        foreach (KeyValuePair<string, string> pair in variables)
        {
            _ = block.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }

        _ = block.Append('\0');
        return block.ToString().ToCharArray();
    }

    private static nint AttributeList(nint pseudoConsole, string programName)
    {
        nint size = 0;
        _ = InitializeProcThreadAttributeList(0, 1, 0, ref size);
        nint list = Marshal.AllocHGlobal(size);
        if (!InitializeProcThreadAttributeList(list, 1, 0, ref size))
        {
            Marshal.FreeHGlobal(list);
            throw Failed(programName, new Win32Exception(Marshal.GetLastWin32Error()).Message);
        }

        if (!UpdateProcThreadAttribute(list, 0, PseudoConsoleAttribute, pseudoConsole, IntPtr.Size, 0, 0))
        {
            int error = Marshal.GetLastWin32Error();
            DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
            throw Failed(programName, new Win32Exception(error).Message);
        }

        return list;
    }

    private static ConPty? BundledCopies()
    {
        lock (BundleGate)
        {
            if (_bundleTried)
            {
                return _bundle;
            }

            _bundleTried = true;
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "conpty.dll");
                if (NativeLibrary.TryLoad(path, out nint module) &&
                    NativeLibrary.TryGetExport(module, "CreatePseudoConsole", out nint create) &&
                    NativeLibrary.TryGetExport(module, "ResizePseudoConsole", out nint resize) &&
                    NativeLibrary.TryGetExport(module, "ClosePseudoConsole", out nint close))
                {
                    _bundle = new ConPty(
                        Marshal.GetDelegateForFunctionPointer<CreatePseudoConsoleFn>(create),
                        Marshal.GetDelegateForFunctionPointer<ResizePseudoConsoleFn>(resize),
                        Marshal.GetDelegateForFunctionPointer<ClosePseudoConsoleFn>(close));
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                _bundle = null;
            }

            return _bundle;
        }
    }

    private static int CreatePseudoConsoleWindows(Coord size, nint input, nint output, uint flags, out nint pseudoConsole) =>
        CreatePseudoConsole(size, input, output, flags, out pseudoConsole);

    private static int ResizePseudoConsoleWindows(nint pseudoConsole, Coord size) => ResizePseudoConsole(pseudoConsole, size);

    private static void ClosePseudoConsoleWindows(nint pseudoConsole) => ClosePseudoConsole(pseudoConsole);

    /// <summary>The three ConPTY calls, from the bundled copy or kernel32's.</summary>
    private sealed class ConPty(
        CreatePseudoConsoleFn create,
        ResizePseudoConsoleFn resize,
        ClosePseudoConsoleFn close)
    {
        public CreatePseudoConsoleFn Create { get; } = create;

        public ResizePseudoConsoleFn Resize { get; } = resize;

        public ClosePseudoConsoleFn Close { get; } = close;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CreatePseudoConsoleFn(Coord size, nint input, nint output, uint flags, out nint pseudoConsole);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int ResizePseudoConsoleFn(nint pseudoConsole, Coord size);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ClosePseudoConsoleFn(nint pseudoConsole);

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoW
    {
        public int cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoExW
    {
        public StartupInfoW StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint hProcess;
        public nint hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out nint readPipe, out nint writePipe, nint pipeAttributes, uint size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(Coord size, nint input, nint output, uint flags, out nint pseudoConsole);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(nint pseudoConsole, Coord size);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(nint pseudoConsole);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nint size, nint previous, nint returned);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? applicationName,
        nint commandLine,
        nint processAttributes,
        nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        nint environment,
        string? currentDirectory,
        ref StartupInfoExW startupInfo,
        out ProcessInformation processInformation);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out nint environment, SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(nint environment);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}
