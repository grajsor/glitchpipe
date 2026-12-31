using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ssh.Tests;

/// <summary>
/// Windows runs a process with no window in front on the processor's economy cores: five times slower on the build
/// laptop, where that is every app of the second session (TOOLING.md, "The nightly's two lanes"). This lifts it for one process.
/// </summary>
internal static class FullSpeed
{
    private const int ProcessPowerThrottling = 4;
    private const uint ExecutionSpeed = 1;

    /// <summary>Never in a benchmark: there Windows treats every program as it does on a user's desktop.</summary>
    public static void For(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (Environment.GetEnvironmentVariable("SSH_BENCH") == "1")
        {
            return;
        }

        try
        {
            var state = new PowerThrottling { Version = 1, ControlMask = ExecutionSpeed, StateMask = 0 };
            _ = SetProcessInformation(process.Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottling>());
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It has ended already.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottling
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr process, int information, ref PowerThrottling state, int size);
}
