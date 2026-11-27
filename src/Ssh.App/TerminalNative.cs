using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Terminal.Wpf;

namespace Ssh.App;

/// <summary>The four patched exports of our terminal control, and the handle reflection.</summary>
public static class TerminalNative
{
    public const int MaxHistory = 100_000;

    private const string Dll = "Microsoft.Terminal.Control.dll";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static readonly FieldInfo ContainerField = Member(
        typeof(TerminalControl), "termContainer", Private);
    private static readonly FieldInfo TerminalField = Member(
        ContainerField.FieldType, "terminal", Private);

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

    public static IDisposable UserScrolled(TerminalControl control, Action<int> handler)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(handler);
        object container = Container(control);
        EventInfo evt = ContainerField.FieldType.GetEvent("UserScrolled", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("TerminalContainer.UserScrolled is missing");
        var sink = new UserScrollSink(handler);
        Delegate callback = Delegate.CreateDelegate(
            evt.EventHandlerType!,
            sink,
            typeof(UserScrollSink).GetMethod(nameof(UserScrollSink.OnUserScrolled), BindingFlags.Instance | BindingFlags.Public)!);
        MethodInfo add = evt.GetAddMethod(nonPublic: true)
            ?? throw new InvalidOperationException("TerminalContainer.UserScrolled.add is missing");
        MethodInfo remove = evt.GetRemoveMethod(nonPublic: true)
            ?? throw new InvalidOperationException("TerminalContainer.UserScrolled.remove is missing");
        _ = add.Invoke(container, [callback]);
        return new Subscription(() => _ = remove.Invoke(container, [callback]));
    }

    public static void ScrollTo(TerminalControl control, int viewTop)
    {
        ArgumentNullException.ThrowIfNull(control);
        TerminalUserScroll(Handle(control), viewTop);
    }

    public static bool IsSelectionActive(TerminalControl control) => TerminalIsSelectionActive(Handle(control));

    public static IntPtr Hwnd(TerminalControl control)
    {
        object container = Container(control);
        return (IntPtr)(ContainerField.FieldType.GetField("hwnd", Private)?.GetValue(container)
            ?? throw new InvalidOperationException("TerminalContainer.hwnd is missing"));
    }

    internal static IntPtr Handle(TerminalControl control)
    {
        object container = Container(control);
        return (IntPtr)(TerminalField.GetValue(container)
            ?? throw new InvalidOperationException("TerminalContainer.terminal is null"));
    }

    private static object Container(TerminalControl control) =>
        ContainerField.GetValue(control) ?? throw new InvalidOperationException("TerminalControl.termContainer is null");

    private static FieldInfo Member(Type type, string name, BindingFlags flags) =>
        type.GetField(name, flags)
        ?? throw new InvalidOperationException($"{type.Name}.{name} is missing (not our terminal build?)");

    private sealed class ScrollSink(Action<int, int, int> handler)
    {
        public void OnScrolled(object? sender, (int viewTop, int viewHeight, int bufferSize) value) =>
            handler(value.viewTop, value.viewHeight, value.bufferSize);
    }

    private sealed class UserScrollSink(Action<int> handler)
    {
        public void OnUserScrolled(object? sender, int delta) => handler(delta);
    }

    private sealed class Subscription(Action unsubscribe) : IDisposable
    {
        private Action? _unsubscribe = unsubscribe;
        public void Dispose() => Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
    }

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    private static extern int FkshhSetHistorySize(int lines);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int FkshhSetWordDelimiters(IntPtr terminal, [MarshalAs(UnmanagedType.LPWStr)] string delimiters);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    private static extern int FkshhSetSnapOnInput(IntPtr terminal, [MarshalAs(UnmanagedType.U1)] bool snap);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    private static extern IntPtr FkshhGetSelection(IntPtr terminal);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void TerminalUserScroll(IntPtr terminal, int viewTop);

    [DllImport(Dll, CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
    private static extern bool TerminalIsSelectionActive(IntPtr terminal);
}
