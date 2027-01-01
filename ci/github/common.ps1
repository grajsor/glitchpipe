# common.ps1 - what setup.ps1, linux.ps1 and tests.ps1 share. Dot-sourced.
# Everything they leave behind is in artifacts\github, which the workflow keeps
# and everybody can read: no key, password or dump belongs there.
Set-StrictMode -Version 3
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$out = Join-Path $repo 'artifacts\github'
New-Item -ItemType Directory -Force $out | Out-Null

# A line for the console and for the log of the script that runs.
function Say([string]$Text) {
    Write-Host $Text
    Add-Content -LiteralPath (Join-Path $out $logName) -Value $Text -Encoding utf8
}

# A program that must succeed, with its time, and its output in a file.
function Invoke-Timed([string]$What, [scriptblock]$Work) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $global:LASTEXITCODE = 0
    & $Work 2>&1 | Tee-Object -FilePath (Join-Path $out "$What.txt") | Out-Host
    if ($LASTEXITCODE -ne 0) {
        Say ('{0}: FAILED after {1:0} s, exit code {2}' -f $What, $watch.Elapsed.TotalSeconds, $LASTEXITCODE)
        throw "$What ended with $LASTEXITCODE"
    }
    Say ('{0}: {1:0} s' -f $What, $watch.Elapsed.TotalSeconds)
}

# Only the logs: tests\sshd\out also holds keys and a password.
function Copy-ServerLogs {
    $logs = Join-Path $out 'server'
    New-Item -ItemType Directory -Force $logs | Out-Null
    Copy-Item (Join-Path $repo 'tests\sshd\out\*.log') $logs -ErrorAction SilentlyContinue
}

if (-not ('GitHubDesktop' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class GitHubDesktop
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel, Width, Height, Flags, Frequency;
        public uint IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string device, int mode, ref DevMode found);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsW(ref DevMode mode, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string name, string title);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);

    // The process whose window is in front. 0, which is Idle, for none.
    public static int InFront()
    {
        int process;
        GetWindowThreadProcessId(GetForegroundWindow(), out process);
        return process;
    }

    private static DevMode Current()
    {
        var mode = new DevMode();
        mode.Size = (ushort)Marshal.SizeOf(typeof(DevMode));
        if (!EnumDisplaySettingsW(null, -1, ref mode)) throw new InvalidOperationException("the desktop has no display mode");
        return mode;
    }

    public static string Size() { DevMode mode = Current(); return mode.Width + " x " + mode.Height; }

    // 0 is success; the other values are Windows' DISP_CHANGE_*.
    public static int Resize(uint width, uint height)
    {
        DevMode mode = Current();
        mode.Width = width;
        mode.Height = height;
        mode.Fields = 0x80000 | 0x100000; // DM_PELSWIDTH | DM_PELSHEIGHT
        return ChangeDisplaySettingsW(ref mode, 0);
    }

    // SW_SHOWMINNOACTIVE: no other window comes forward instead.
    public static void Minimize(IntPtr window) { ShowWindow(window, 7); }

    // As in ci/second-session/worker.ps1: an empty part of the taskbar.
    public static bool ParkPointer()
    {
        Rect bar;
        return GetWindowRect(FindWindowW("Shell_TrayWnd", null), out bar)
            && SetCursorPos(bar.Left + (int)((bar.Right - bar.Left) * 0.65), (bar.Top + bar.Bottom) / 2);
    }
}
'@
}
