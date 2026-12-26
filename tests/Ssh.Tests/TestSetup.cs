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

        // No test asks the user's own SSH agent for its keys: one that needs an agent names its own (TestAgent) and puts this back.
        Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", $@"\\.\pipe\fkshh-no-agent-{Guid.NewGuid():N}");
        Leftovers.Sweep();
    }

    /// <summary>
    /// An app that crashed fails its test, also after the last assertion or while it closed; the test's own failure is shown
    /// beside it. Here and not in each class: every test that starts an app passes here.
    /// </summary>
    [GlobalTestCleanup]
    public static void Cleanup(TestContext context) => AppDriver.FailOnCrash(context);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
}
