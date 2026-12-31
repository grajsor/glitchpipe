#Requires -Version 5.1
# worker.ps1 - runs the given dotnet arguments in the second Windows session.
# Started by lane.ps1 through a scheduled task; it writes started.txt and done.txt
# in its results folder and logs window checks only to N\lane.log.

param(
    [Parameter(Mandatory, Position = 0)][int]$Session,
    [Parameter(Mandatory)][string]$Arguments,
    [Parameter(Mandatory)][string]$Environment,
    [Parameter(Mandatory)][string]$Results
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$W = Join-Path $env:USERPROFILE 'second-session'
$LaneLog = Join-Path $W 'lane.log'
$WorkerStatePath = Join-Path $W 'worker.json'
$Repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$Utf8 = [System.Text.UTF8Encoding]::new($false)
$Inv = [System.Globalization.CultureInfo]::InvariantCulture

$AllowedEnvironment = @(
    'SSH_FIXTURE_REMOTE',
    'SSH_TEST_HOST',
    'SSH_FIXTURE_UP',
    'SSH_ACCEPTANCE',
    'SSH_ACCEPTANCE_EXE',
    'SSH_KEY_TRACE_DIR',
    'SSH_TEST_VERBOSE'
)

function Write-Lane([string]$Text) {
    try {
        if (-not (Test-Path -LiteralPath $W -PathType Container)) {
            $null = New-Item -ItemType Directory -Force -Path $W
        }
        $stamp = [DateTime]::Now.ToString('yyyy-MM-dd HH:mm:ss', $Inv)
        [System.IO.File]::AppendAllText($LaneLog, "$stamp $Text`n", $Utf8)
    }
    catch {
    }
}

function Write-Text([string]$Path, [string]$Text) {
    [System.IO.File]::WriteAllText($Path, $Text, $Utf8)
}

function Read-ArgumentsFile([string]$Path) {
    $encoding = [System.Text.UTF8Encoding]::new($false, $true)
    $reader = [System.IO.StreamReader]::new($Path, $encoding, $true)
    try {
        $list = New-Object 'System.Collections.Generic.List[string]'
        while ($true) {
            $line = $reader.ReadLine()
            if ($null -eq $line) {
                break
            }
            $list.Add($line)
        }
        return $list.ToArray()
    }
    finally {
        $reader.Dispose()
    }
}

function Read-EnvironmentFile([string]$Path) {
    $text = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
    if ([string]::IsNullOrWhiteSpace($text)) {
        return $null
    }
    return ($text | ConvertFrom-Json)
}

function Apply-Environment($Values) {
    # Start from no SSH_ variables at all: only the public, non-secret names in
    # the hand-over file are carried into the tests' process environment.
    $inherited = @([Environment]::GetEnvironmentVariables([System.EnvironmentVariableTarget]::Process).Keys | Where-Object {
        "$_".StartsWith('SSH_', [System.StringComparison]::OrdinalIgnoreCase)
    })
    foreach ($name in $inherited) {
        Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
    }
    if ($null -eq $Values) {
        return
    }
    foreach ($property in $Values.PSObject.Properties) {
        if ($property.Name -notin $AllowedEnvironment) {
            Write-Lane 'worker ignored an environment name that is not carried'
            continue
        }
        $value = [string]$property.Value
        if ($value.Length -gt 0) {
            [Environment]::SetEnvironmentVariable($property.Name, $value, 'Process')
        }
    }
    $traceDir = [Environment]::GetEnvironmentVariable('SSH_KEY_TRACE_DIR', 'Process')
    if (-not [string]::IsNullOrEmpty($traceDir)) {
        if (-not (Test-Path -LiteralPath $traceDir -PathType Container)) {
            $null = New-Item -ItemType Directory -Force -Path $traceDir -ErrorAction Stop
        }
    }
}

$nativeSource = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SecondSessionWorker
{
    public static class Native
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string className, string title);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetCursorPos(int x, int y);

        private const uint WmClose = 0x0010;

        // A new session's pointer is in the middle of the screen, over the app under test: every change below it is a
        // mouse move for the app, also between a test's press and release. An empty part of the taskbar is out of the way.
        public static bool ParkPointer()
        {
            Rect bar;
            return GetWindowRect(FindWindow("Shell_TrayWnd", null), out bar)
                && SetCursorPos(bar.Left + (int)((bar.Right - bar.Left) * 0.65), (bar.Top + bar.Bottom) / 2);
        }

        // explorer's, and sihost's: it starts a program at every login that may not run in a second session.
        private static bool IsOwnShellMessageBox(IntPtr hWnd, int ownSession)
        {
            if (!IsWindowVisible(hWnd))
            {
                return false;
            }

            StringBuilder className = new StringBuilder(256);
            if (GetClassName(hWnd, className, className.Capacity) <= 0 || className.ToString() != "#32770")
            {
                return false;
            }

            uint processId;
            GetWindowThreadProcessId(hWnd, out processId);
            if (processId == 0)
            {
                return false;
            }

            try
            {
                using (Process process = Process.GetProcessById((int)processId))
                {
                    return process.SessionId == ownSession
                        && (string.Equals(process.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(process.ProcessName, "sihost", StringComparison.OrdinalIgnoreCase));
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static int CloseShellMessageBoxes(int ownSession)
        {
            HashSet<IntPtr> counted = new HashSet<IntPtr>();
            int closed = 0;
            for (int round = 0; round < 5; round++)
            {
                List<IntPtr> boxes = new List<IntPtr>();
                EnumWindows(
                    delegate(IntPtr hWnd, IntPtr lParam)
                    {
                        if (IsOwnShellMessageBox(hWnd, ownSession))
                        {
                            boxes.Add(hWnd);
                        }
                        return true;
                    },
                    IntPtr.Zero);
                if (boxes.Count == 0)
                {
                    break;
                }

                foreach (IntPtr hWnd in boxes)
                {
                    if (PostMessage(hWnd, WmClose, IntPtr.Zero, IntPtr.Zero) && counted.Add(hWnd))
                    {
                        closed++;
                    }
                }

                if (round < 4)
                {
                    Thread.Sleep(2000);
                }
            }
            return closed;
        }

        public static IntPtr ForegroundWindow()
        {
            return GetForegroundWindow();
        }

        public static string WindowClass(IntPtr hWnd)
        {
            StringBuilder builder = new StringBuilder(256);
            if (hWnd == IntPtr.Zero || GetClassName(hWnd, builder, builder.Capacity) <= 0)
            {
                return string.Empty;
            }
            return builder.ToString();
        }

        public static string WindowProgram(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero)
            {
                return "?";
            }
            uint processId;
            GetWindowThreadProcessId(hWnd, out processId);
            if (processId == 0)
            {
                return "?";
            }
            try
            {
                using (Process process = Process.GetProcessById((int)processId))
                {
                    return process.ProcessName;
                }
            }
            catch (Exception)
            {
                return "?";
            }
        }
    }
}
'@

function Set-WorkerIdentity {
    $process = Get-Process -Id $PID -ErrorAction Stop
    try {
        $start = $process.StartTime.ToUniversalTime().ToString('o', $Inv)
    }
    finally {
        $process.Dispose()
    }
    $state = @{
        pid = $PID
        start = $start
        session = [int]$Session
        results = $ResultsFull
    } | ConvertTo-Json -Compress
    $tmp = "$WorkerStatePath.tmp"
    Write-Text $tmp $state
    Move-Item -LiteralPath $tmp -Destination $WorkerStatePath -Force
}

function Invoke-PreTestChecks {
    $ownSession = [int][System.Diagnostics.Process]::GetCurrentProcess().SessionId
    $closed = 0
    try {
        $closed = [SecondSessionWorker.Native]::CloseShellMessageBoxes($ownSession)
    }
    catch {
        Write-Lane "closing message boxes failed: $($_.Exception.Message)"
    }
    Write-Lane "message boxes closed: $closed"
    try {
        Write-Lane "pointer parked: $([SecondSessionWorker.Native]::ParkPointer())"
    }
    catch {
        Write-Lane "parking the pointer failed: $($_.Exception.Message)"
    }

    try {
        $hwnd = [SecondSessionWorker.Native]::ForegroundWindow()
        if ($hwnd -ne [IntPtr]::Zero) {
            $class = [SecondSessionWorker.Native]::WindowClass($hwnd)
            $program = [SecondSessionWorker.Native]::WindowProgram($hwnd)
            $allowed = @('Progman', 'WorkerW', 'Shell_TrayWnd', 'Shell_SecondaryTrayWnd')
            if ($class -notin $allowed) {
                Write-Lane "foreground before tests: class=$class program=$program"
            }
        }
    }
    catch {
        Write-Lane "foreground check failed: $($_.Exception.Message)"
    }
}

function Invoke-TestRun {
    param([string[]]$DotnetArgs)
    $consoleLog = Join-Path $ResultsFull 'console.log'
    # Under 'Stop', Windows PowerShell 5.1 ends the run at the first line dotnet writes to stderr.
    $ErrorActionPreference = 'Continue'
    Push-Location -LiteralPath $Repo
    try {
        & dotnet @DotnetArgs *> $consoleLog
        return $LASTEXITCODE
    }
    finally {
        Pop-Location
    }
}

$ResultsFull = $null
$startedWritten = $false
$startedAt = [DateTimeOffset]::Now
$exitCode = 1

try {
    if ($Session -le 0) {
        [Console]::Error.WriteLine('worker: no second session id; nothing run')
        exit 1
    }
    $ownSession = [int][System.Diagnostics.Process]::GetCurrentProcess().SessionId
    if ($ownSession -ne $Session) {
        [Console]::Error.WriteLine('worker: this process is in the wrong session; nothing run')
        exit 1
    }
    if ([string]::IsNullOrWhiteSpace($Results) -or [string]::IsNullOrWhiteSpace($Arguments) -or [string]::IsNullOrWhiteSpace($Environment)) {
        [Console]::Error.WriteLine('worker: missing paths; nothing run')
        exit 1
    }
    $ResultsFull = [System.IO.Path]::GetFullPath($Results)
    $argumentsFull = [System.IO.Path]::GetFullPath($Arguments)
    $environmentFull = [System.IO.Path]::GetFullPath($Environment)
    if (-not (Test-Path -LiteralPath $ResultsFull -PathType Container)) {
        $null = New-Item -ItemType Directory -Force -Path $ResultsFull -ErrorAction Stop
    }
    if (-not (Test-Path -LiteralPath $W -PathType Container)) {
        $null = New-Item -ItemType Directory -Force -Path $W -ErrorAction Stop
    }

    Set-WorkerIdentity
    $startedAt = [DateTimeOffset]::Now
    Write-Text (Join-Path $ResultsFull 'started.txt') ($startedAt.ToString('o') + "`n")
    $startedWritten = $true
    Write-Lane "worker started in session $ownSession"

    $dotnetArgs = @(Read-ArgumentsFile $argumentsFull)
    $environmentValues = Read-EnvironmentFile $environmentFull
    Apply-Environment $environmentValues

    $null = Add-Type -TypeDefinition $nativeSource
    Invoke-PreTestChecks

    $exitCode = [int](Invoke-TestRun -DotnetArgs $dotnetArgs)
}
catch {
    Write-Lane ("worker failed: " + ($_ | Out-String))
    [Console]::Error.WriteLine('worker: the run could not be completed')
    $exitCode = 1
}
finally {
    if ($startedWritten -and $null -ne $ResultsFull) {
        $endedAt = [DateTimeOffset]::Now
        $seconds = ($endedAt - $startedAt).TotalSeconds
        $done = @(
            "time=$($endedAt.ToString('o'))"
            "exit=$exitCode"
            "seconds=$($seconds.ToString('0.0', $Inv))"
        ) -join "`n"
        try {
            Write-Text (Join-Path $ResultsFull 'done.txt') ($done + "`n")
        }
        catch {
            Write-Lane "done.txt could not be written: $($_.Exception.Message)"
        }
    }
}
exit $exitCode
