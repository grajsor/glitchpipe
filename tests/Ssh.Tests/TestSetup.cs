using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

[TestClass]
public static class TestSetup
{
    /// <summary>
    /// UI Automation reports physical pixels; a DPI-unaware test process would
    /// get scaled window coordinates instead, and pixel or mouse positions
    /// computed from the two would not line up at 125 % or 150 %.
    /// </summary>
    [AssemblyInitialize]
    public static void Initialize(TestContext context)
    {
        _ = SetProcessDpiAwarenessContext(new IntPtr(-4)); // PER_MONITOR_AWARE_V2
        Leftovers.Sweep();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
}
