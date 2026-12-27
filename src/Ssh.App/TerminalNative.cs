using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using Microsoft.Terminal.Wpf;

namespace Ssh.App;

/// <summary>
/// The patched exports of our terminal control (history, delimiters, snap,
/// selection, find, select all, mark mode, links), upstream's read-and-clear selection
/// export, and the handle reflection.
/// </summary>
/// <remarks>
/// The control is ours, not Windows', so the assembly's System32-only rule
/// (AssemblyInfo.cs) is not for it: it lies beside this assembly, in the folder
/// the exe unpacks itself to, not beside the exe. Only there is looked. The
/// attribute does not go on a class, so every import here carries it.
/// </remarks>
public static class TerminalNative
{
    /// <summary>
    /// The control keeps at most 32,767 rows including the visible ones
    /// (Terminal::Create's ClampToShortMax); 32,000 leaves 767 for the window.
    /// </summary>
    public const int MaxHistory = 32_000;

    private const int TimedOut = unchecked((int)0x800705B4); // HRESULT_FROM_WIN32(ERROR_TIMEOUT)

    private const string Dll = "Microsoft.Terminal.Control.dll";
    private const DllImportSearchPath OurFolder = DllImportSearchPath.AssemblyDirectory;
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static readonly FieldInfo ContainerField = Member(
        typeof(TerminalControl), "termContainer", Private);
    private static readonly FieldInfo TerminalField = Member(
        ContainerField.FieldType, "terminal", Private);
    private static readonly FieldInfo ScrollBarField = Member(
        typeof(TerminalControl), "scrollbar", Private);

    private static readonly EventInfo ScrolledEvent =
        ContainerField.FieldType.GetEvent("TerminalScrolled", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("TerminalContainer.TerminalScrolled is missing");

    public static bool SetHistorySize(int lines) => FkshhSetHistorySize(lines) == 0;

    public static bool SetWordDelimiters(TerminalControl control, string delimiters)
    {
        ArgumentNullException.ThrowIfNull(control);
        return FkshhSetWordDelimiters(Handle(control), delimiters) == 0;
    }

    public static bool SetSnapOnInput(TerminalControl control, bool snap)
    {
        ArgumentNullException.ThrowIfNull(control);
        return FkshhSetSnapOnInput(Handle(control), snap) == 0;
    }

    public static string? GetSelection(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        IntPtr pointer = FkshhGetSelection(Handle(control));
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    /// <summary>
    /// Finds <paramref name="text"/> in the buffer and scrolls the current match
    /// into view (Windows Terminal's ControlCore::Search). A changed text or
    /// case starts over; <paramref name="step"/> moves to the next match in
    /// <paramref name="forward"/>'s direction. Without <paramref name="scroll"/>
    /// the matches are only brought up to date: the view stays where it is and
    /// the current match stays the current one. With <paramref name="pattern"/>
    /// the text is a regular expression (ICU's; ^ and $ at line ends). Returns the
    /// matches and the current one, zero-based from the oldest; (0, 0) when
    /// nothing matches or the pattern gave no answer.
    /// </summary>
    public static (int Total, int Current, FindAnswer Answer) Find(TerminalControl control, string text, bool forward, bool caseSensitive, bool pattern, bool step, bool scroll = true)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(text);
        int hr = FkshhSearch(Handle(control), text, forward, caseSensitive, pattern, step, out int total, out int current, scroll);
        if (hr == TimedOut)
        {
            return (0, 0, FindAnswer.TooSlow);
        }

        Marshal.ThrowExceptionForHR(hr);
        return (total, current, hr == 0 ? FindAnswer.Found : FindAnswer.Invalid); // S_FALSE: no pattern
    }

    /// <summary>The rows the matches begin in, each once, the oldest first: 0 is the scroll bar's 0.</summary>
    public static int[] FindRows(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        IntPtr terminal = Handle(control);
        Marshal.ThrowExceptionForHR(FkshhGetSearchRows(terminal, null, 0, out int count));
        int[] rows = new int[count];
        Marshal.ThrowExceptionForHR(FkshhGetSearchRows(terminal, rows, rows.Length, out count));
        return rows[..Math.Min(count, rows.Length)]; // output in between can have taken some away
    }

    /// <summary>Ends a find: no highlight is left and nothing is selected.</summary>
    public static void ClearFind(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        Marshal.ThrowExceptionForHR(FkshhClearSearch(Handle(control)));
    }

    /// <summary>Selects the whole buffer, history included.</summary>
    public static void SelectAll(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        Marshal.ThrowExceptionForHR(FkshhSelectAll(Handle(control)));
    }

    /// <summary>
    /// Marking with the keyboard, Windows Terminal's mark mode, on or off (nothing is marked then). It starts at
    /// the marked text, find's current match, the top of a view that is scrolled back, or the cursor. While it is
    /// on, the control sends no key. A press, a resize, the other screen and text that leaves the history end it.
    /// </summary>
    public static void MarkText(TerminalControl control, bool on)
    {
        ArgumentNullException.ThrowIfNull(control);
        Marshal.ThrowExceptionForHR(FkshhMarkText(Handle(control), on));
    }

    /// <summary>
    /// Gives a key pressed now, with the modifiers held, to the marking (0 only asks): whether it is still on, and
    /// whether the key was one of its own. Copying and ending are not the control's.
    /// </summary>
    public static (bool Marking, bool Taken) MarkKey(TerminalControl control, int virtualKey = 0)
    {
        ArgumentNullException.ThrowIfNull(control);
        int answer = FkshhMarkKey(Handle(control), (ushort)virtualKey);
        return (answer > 0, answer == 2);
    }

    /// <summary>Turns detection of plain-text URLs on or off (OSC 8 links are always known).</summary>
    public static void SetUrlDetection(TerminalControl control, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(control);
        Marshal.ThrowExceptionForHR(FkshhSetUrlDetection(Handle(control), enabled));
    }

    /// <summary>
    /// Colours keywords in the output while it is drawn, the text unchanged.
    /// <paramref name="spec"/> holds entries split by '\n': "RRGGBB\tw\ttext"
    /// (a whole word, case ignored) or "RRGGBB\tr\tpattern" (an ICU regex, case
    /// ignored; one ICU refuses is left out, and one that needs more than some 64 ms
    /// for the screen, until the next call). Empty turns highlighting off.
    /// </summary>
    public static void SetKeywords(TerminalControl control, string spec)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(spec);
        Marshal.ThrowExceptionForHR(FkshhSetKeywords(Handle(control), spec));
    }

    /// <summary>
    /// The test seam: the keyword spans the next frame paints, as
    /// "row,x1,x2,RRGGBB;" each (row from the view's top, x2 exclusive), in row
    /// then column order; "" when none.
    /// </summary>
    internal static string KeywordSpans(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        IntPtr pointer = FkshhGetKeywordSpans(Handle(control));
        if (pointer == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            return Marshal.PtrToStringUni(pointer) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    /// <summary>The test seam: how many plain-word or regex keyword scans the terminal has made.</summary>
    internal static int KeywordScans(TerminalControl control, bool regex)
    {
        ArgumentNullException.ThrowIfNull(control);
        return FkshhGetKeywordScans(Handle(control), regex ? 1 : 0);
    }

    /// <summary>
    /// Underlines the link under the pointer, as Windows Terminal does on hover:
    /// the renderer draws it until the hovered cell changes. Says what the
    /// visible cell (zero-based) holds. <see cref="ClearHoveredCell"/> takes
    /// the underline away.
    /// </summary>
    public static HoveredLink SetHoveredCell(TerminalControl control, int column, int row)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        return FkshhSetHoveredCell(Handle(control), column, row) switch
        {
            1 => HoveredLink.Detected,
            2 => HoveredLink.Osc8,
            _ => HoveredLink.None,
        };
    }

    /// <summary>No hovered link: the pointer left, a key was typed or the view scrolled.</summary>
    public static void ClearHoveredCell(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        _ = FkshhSetHoveredCell(Handle(control), -1, -1);
    }

    /// <summary>The link at a visible cell (zero-based), or null: an OSC 8 link or a detected URL.</summary>
    public static string? HyperlinkAt(TerminalControl control, int column, int row)
    {
        ArgumentNullException.ThrowIfNull(control);
        IntPtr pointer = FkshhGetHyperlinkAt(Handle(control), column, row);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    /// <summary>
    /// How many times the detected-URL patterns have been rebuilt for this
    /// terminal. The test seam for V24: hovering over a still screen rescans
    /// nothing; new output, a scroll or the other screen rescans once.
    /// </summary>
    public static int PatternScans(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return FkshhGetPatternScans(Handle(control));
    }

    /// <summary>
    /// Reads the selection and clears it in the same touch: upstream's
    /// TerminalGetSelection returns the buffer's text and calls ClearSelection
    /// (<see cref="GetSelection"/> is the patch's read that leaves the marker).
    /// </summary>
    public static string? TakeSelection(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        IntPtr pointer = TerminalGetSelection(Handle(control));
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    /// <summary>The three scroll numbers the control reports, without a UI hop.</summary>
    public static IDisposable Scrolled(TerminalControl control, Action<int, int, int> handler)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(handler);
        object container = Container(control);
        var sink = new ScrollSink(handler);
        Delegate callback = Delegate.CreateDelegate(
            ScrolledEvent.EventHandlerType!,
            sink,
            typeof(ScrollSink).GetMethod(nameof(ScrollSink.OnScrolled), BindingFlags.Instance | BindingFlags.Public)!);
        MethodInfo add = ScrolledEvent.GetAddMethod(nonPublic: true)
            ?? throw new InvalidOperationException("TerminalContainer.TerminalScrolled.add is missing");
        MethodInfo remove = ScrolledEvent.GetRemoveMethod(nonPublic: true)
            ?? throw new InvalidOperationException("TerminalContainer.TerminalScrolled.remove is missing");
        _ = add.Invoke(container, [callback]);
        return new Subscription(() => _ = remove.Invoke(container, [callback]));
    }

    /// <summary>Lines between the view and the bottom, read from the wrapper's scrollbar.</summary>
    public static int ScrolledBack(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        ScrollBar bar = Scrollbar(control);
        return Math.Max(0, (int)(bar.Maximum - bar.Value));
    }

    /// <summary>The rows the whole scroll bar stands for: history and screen. It is told none before the first line has scrolled away.</summary>
    public static int ScrollRows(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        ScrollBar bar = Scrollbar(control);
        return Math.Max((int)(bar.Maximum + bar.ViewportSize), control.Rows);
    }

    public static void ScrollToBottom(TerminalControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        TerminalUserScroll(Handle(control), int.MaxValue);
        ScrollBar bar = Scrollbar(control);
        bar.Value = bar.Maximum;
    }

    /// <summary>Moves the view its own height up or down the history, as far as that goes; the wrapper's wheel does it this way.</summary>
    public static void ScrollPage(TerminalControl control, bool up)
    {
        ArgumentNullException.ThrowIfNull(control);
        ScrollBar bar = Scrollbar(control);
        bar.Value += up ? -bar.ViewportSize : bar.ViewportSize;
        TerminalUserScroll(Handle(control), (int)bar.Value);
    }

    public static IDisposable ScrollChanged(TerminalControl control, Action handler)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(handler);
        ScrollBar bar = Scrollbar(control);
        void OnChanged(object? sender, RoutedPropertyChangedEventArgs<double> e) => handler();
        bar.ValueChanged += OnChanged;
        return new Subscription(() => bar.ValueChanged -= OnChanged);
    }

    public static bool IsSelectionActive(TerminalControl control) => TerminalIsSelectionActive(Handle(control));

    /// <summary>
    /// The renderer's cell in pixels (PLAN.md, Links), from the control's own
    /// pixels-to-cells division (<c>TerminalCalculateResize</c>): the smallest
    /// size that holds three cells is exactly three cells (the control never
    /// answers fewer than two). Null when the control cannot say.
    /// </summary>
    public static (int Width, int Height)? CellSize(TerminalControl control)
    {
        IntPtr terminal = Handle(control);
        int? width = SmallestHolding(size => TerminalCalculateResize(terminal, size, 4096, out CellCount count) == 0 ? count.Width : -1);
        int? height = SmallestHolding(size => TerminalCalculateResize(terminal, 4096, size, out CellCount count) == 0 ? count.Height : -1);
        return width is { } w && height is { } h ? (w / 3, h / 3) : null;
    }

    /// <summary>The smallest pixel size in 3..3072 whose cell count is at least three; null on a failed call.</summary>
    private static int? SmallestHolding(Func<int, int> cells)
    {
        int low = 3;
        int high = 3072;
        if (cells(high) < 3)
        {
            return null;
        }

        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            int count = cells(middle);
            if (count < 0)
            {
                return null;
            }

            if (count >= 3)
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        return low;
    }

    public static IntPtr Hwnd(TerminalControl control)
    {
        object container = Container(control);
        return (IntPtr)(ContainerField.FieldType.GetField("hwnd", Private)?.GetValue(container)
            ?? throw new InvalidOperationException("TerminalContainer.hwnd is missing"));
    }

    public static IntPtr Handle(TerminalControl control)
    {
        object container = Container(control);
        return (IntPtr)(TerminalField.GetValue(container)
            ?? throw new InvalidOperationException("TerminalContainer.terminal is null"));
    }

    private static object Container(TerminalControl control) =>
        ContainerField.GetValue(control) ?? throw new InvalidOperationException("TerminalControl.termContainer is null");

    private static System.Windows.Controls.Primitives.ScrollBar Scrollbar(TerminalControl control) =>
        ScrollBarField.GetValue(control) as System.Windows.Controls.Primitives.ScrollBar
        ?? throw new InvalidOperationException("TerminalControl.scrollbar is missing");

    private static FieldInfo Member(Type type, string name, BindingFlags flags) =>
        type.GetField(name, flags)
        ?? throw new InvalidOperationException($"{type.Name}.{name} is missing (not our terminal build?)");

    private sealed class ScrollSink(Action<int, int, int> handler)
    {
        public void OnScrolled(object? sender, (int viewTop, int viewHeight, int bufferSize) value) =>
            handler(value.viewTop, value.viewHeight, value.bufferSize);
    }

    private sealed class Subscription(Action unsubscribe) : IDisposable
    {
        private Action? _unsubscribe = unsubscribe;
        public void Dispose() => Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CellCount
    {
        public int Width;
        public int Height;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int TerminalCalculateResize(IntPtr terminal, int width, int height, out CellCount dimensions);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhSetHistorySize(int lines);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhSetWordDelimiters(IntPtr terminal, [MarshalAs(UnmanagedType.LPWStr)] string delimiters);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhSetSnapOnInput(IntPtr terminal, [MarshalAs(UnmanagedType.U1)] bool snap);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern IntPtr FkshhGetSelection(IntPtr terminal);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhSearch(
        IntPtr terminal,
        [MarshalAs(UnmanagedType.LPWStr)] string text,
        [MarshalAs(UnmanagedType.U1)] bool forward,
        [MarshalAs(UnmanagedType.U1)] bool caseSensitive,
        [MarshalAs(UnmanagedType.U1)] bool regex,
        [MarshalAs(UnmanagedType.U1)] bool execute,
        out int total,
        out int current,
        [MarshalAs(UnmanagedType.U1)] bool scroll);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhGetSearchRows(IntPtr terminal, [Out] int[]? rows, int capacity, out int count);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhClearSearch(IntPtr terminal);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhSelectAll(IntPtr terminal);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhMarkText(IntPtr terminal, [MarshalAs(UnmanagedType.U1)] bool on);

    // 0 not marking, 1 marking, 2 marking and the key was the mode's.
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhMarkKey(IntPtr terminal, ushort virtualKey);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhSetUrlDetection(IntPtr terminal, [MarshalAs(UnmanagedType.U1)] bool enabled);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern IntPtr FkshhGetHyperlinkAt(IntPtr terminal, int column, int row);

    // 0 no link, 1 a detected URL, 2 an OSC 8 link.
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhSetHoveredCell(IntPtr terminal, int column, int row);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhGetPatternScans(IntPtr terminal);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhSetKeywords(IntPtr terminal, [MarshalAs(UnmanagedType.LPWStr)] string spec);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern IntPtr FkshhGetKeywordSpans(IntPtr terminal);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern int FkshhGetKeywordScans(IntPtr terminal, int which);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern IntPtr TerminalGetSelection(IntPtr terminal);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    private static extern void TerminalUserScroll(IntPtr terminal, int viewTop);

    // The export returns a C++ bool (one byte); unmarked, .NET reads a four-byte
    // BOOL and the three bytes left in the register can make "no selection" true.
    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(OurFolder)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool TerminalIsSelectionActive(IntPtr terminal);
}

/// <summary>What a find says of its text: looked for, no pattern, or a pattern given up after half a second.</summary>
public enum FindAnswer
{
    Found,
    Invalid,
    TooSlow,
}

/// <summary>What the hovered cell holds (<see cref="TerminalNative.SetHoveredCell"/>).</summary>
public enum HoveredLink
{
    /// <summary>No link.</summary>
    None,

    /// <summary>A plain-text URL found by detection: its text is the link.</summary>
    Detected,

    /// <summary>An OSC 8 link: its text may differ from where it goes.</summary>
    Osc8,
}
